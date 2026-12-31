package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net"
	"net/http"
	"os"
	"os/signal"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/broker"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/config"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/rpc"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/rpc/paymentspb"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/store"
	"google.golang.org/grpc"
)

func main() {
	log := slog.New(slog.NewJSONHandler(os.Stdout, nil))
	cfg, err := config.Read()
	if err != nil {
		log.Error("invalid configuration", "reason", err.Error())
		os.Exit(1)
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	if err := run(ctx, cfg, log); err != nil {
		log.Error("payment service failed", "reason", err.Error())
		os.Exit(1)
	}
}

func run(ctx context.Context, cfg config.Config, log *slog.Logger) error {
	db, err := store.Open(ctx, cfg.DatabaseURL)
	if err != nil {
		return errors.New("could not initialize PostgreSQL pool")
	}
	defer db.Close()

	httpListener, err := net.Listen("tcp", cfg.HTTPAddr)
	if err != nil {
		return fmt.Errorf("HTTP listener: %w", err)
	}
	defer httpListener.Close()
	rpcListener, err := net.Listen("tcp", cfg.GRPCAddr)
	if err != nil {
		return fmt.Errorf("gRPC listener: %w", err)
	}
	defer rpcListener.Close()

	queue := broker.New(cfg.AMQPURL, db, log)
	var draining atomic.Bool
	var attempts atomic.Uint64
	httpServer := &http.Server{
		Handler: health(db, queue, &draining, &attempts), ReadHeaderTimeout: 3 * time.Second,
		WriteTimeout: 5 * time.Second, IdleTimeout: 30 * time.Second,
	}
	rpcServer := grpc.NewServer(grpc.MaxRecvMsgSize(4096))
	paymentspb.RegisterPaymentServiceServer(rpcServer, rpc.New(db))

	background, cancel := context.WithCancel(ctx)
	defer cancel()
	var workers sync.WaitGroup
	workers.Go(func() { queue.RunConsumer(background) })
	workers.Go(func() { queue.RunPublisher(background) })
	workers.Go(func() { dueWorker(background, db, log, &attempts) })
	serverErrors := make(chan error, 2)
	workers.Go(func() { serverErrors <- httpServer.Serve(httpListener) })
	workers.Go(func() { serverErrors <- rpcServer.Serve(rpcListener) })
	log.Info("payment service started", "http", httpListener.Addr(), "grpc", rpcListener.Addr())

	var serverErr error
	select {
	case <-ctx.Done():
	case serverErr = <-serverErrors:
	}
	draining.Store(true)
	cancel()
	shutdown, stop := context.WithTimeout(context.Background(), 6*time.Second)
	defer stop()
	rpcStopped := make(chan struct{})
	go func() {
		rpcServer.GracefulStop()
		close(rpcStopped)
	}()
	if err := httpServer.Shutdown(shutdown); err != nil {
		httpServer.Close()
	}
	select {
	case <-rpcStopped:
	case <-shutdown.Done():
		rpcServer.Stop()
	}
	workers.Wait()
	log.Info("payment service stopped")
	if errors.Is(serverErr, http.ErrServerClosed) || errors.Is(serverErr, grpc.ErrServerStopped) {
		return nil
	}
	return serverErr
}

func dueWorker(ctx context.Context, db payment.Store, log *slog.Logger, attempts *atomic.Uint64) {
	ticker := time.NewTicker(250 * time.Millisecond)
	defer ticker.Stop()
	for ctx.Err() == nil {
		op, cancel := context.WithTimeout(ctx, 3*time.Second)
		advanced, err := db.AdvanceDue(op)
		cancel()
		if err != nil && ctx.Err() == nil {
			log.Warn("payment attempt unavailable", "error_type", fmt.Sprintf("%T", err))
			timer := time.NewTimer(time.Second)
			select {
			case <-ctx.Done():
				timer.Stop()
				return
			case <-timer.C:
			}
		}
		if advanced {
			attempts.Add(1)
			continue
		}
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

func health(db payment.Store, queue *broker.Broker, draining *atomic.Bool, attempts *atomic.Uint64) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /health/live", func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusOK)
	})
	mux.HandleFunc("GET /health/ready", func(w http.ResponseWriter, r *http.Request) {
		ctx, cancel := context.WithTimeout(r.Context(), time.Second)
		defer cancel()
		if draining.Load() || !queue.Ready() || db.Ping(ctx) != nil {
			http.Error(w, "not ready", http.StatusServiceUnavailable)
			return
		}
		w.WriteHeader(http.StatusOK)
	})
	mux.HandleFunc("GET /metrics", func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "text/plain; version=0.0.4; charset=utf-8")
		m := queue.Stats()
		fmt.Fprintf(w, "orderflow_payment_commands_acked_total %d\n"+
			"orderflow_payment_commands_rejected_total %d\n"+
			"orderflow_payment_outbox_dispatched_total %d\n"+
			"orderflow_payment_broker_interruptions_total %d\n"+
			"orderflow_payment_steps_total %d\n",
			m.Accepted, m.Rejected, m.Published, m.Restarts, attempts.Load())
	})
	return mux
}
