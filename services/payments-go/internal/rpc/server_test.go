package rpc

import (
	"context"
	"errors"
	"net"
	"testing"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/rpc/paymentspb"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
	"google.golang.org/grpc/test/bufconn"
)

const id = "40baac5b-bfd4-4f2b-adc1-94f2018da679"

type lookup func(context.Context, string) (payment.Snapshot, error)

func (l lookup) Get(ctx context.Context, id string) (payment.Snapshot, error) {
	return l(ctx, id)
}

func newClient(t *testing.T, store lookup) paymentspb.PaymentServiceClient {
	t.Helper()
	listener := bufconn.Listen(1 << 20)
	server := grpc.NewServer()
	paymentspb.RegisterPaymentServiceServer(server, New(store))
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	conn, err := grpc.NewClient("passthrough:///loopback",
		grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) {
			return listener.DialContext(ctx)
		}), grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { conn.Close() })
	return paymentspb.NewPaymentServiceClient(conn)
}

func TestGetPaymentStatusRoundTrip(t *testing.T) {
	now := time.Now().UTC()
	client := newClient(t, func(_ context.Context, key string) (payment.Snapshot, error) {
		return payment.Snapshot{PaymentID: key, State: payment.Reversed, Version: 2, Attempts: 1,
			UpdatedAt: now, Compensation: payment.OutcomeReversed,
			Events: []payment.Event{{Version: 2, OccurredAt: now, Kind: payment.CompensationResolved}}}, nil
	})
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	res, err := client.GetPaymentStatus(ctx, &paymentspb.GetPaymentStatusRequest{PaymentId: id})
	if err != nil || res.GetPaymentId() != id || res.GetState() != paymentspb.PaymentState_PAYMENT_STATE_REVERSED ||
		res.GetCompensation() != payment.OutcomeReversed || !res.GetUpdatedAt().AsTime().Equal(now) ||
		len(res.GetHistory()) != 1 || res.GetHistory()[0].GetVersion() != 2 {
		t.Fatalf("unexpected wire response: %v, %v", res, err)
	}
}

func TestGetPaymentStatusErrorCodes(t *testing.T) {
	for _, tt := range []struct {
		id   string
		err  error
		code codes.Code
	}{
		{"bad", nil, codes.InvalidArgument}, {id, payment.ErrNotFound, codes.NotFound},
		{id, errors.New("private database error"), codes.Unavailable},
	} {
		t.Run(tt.code.String(), func(t *testing.T) {
			client := newClient(t, func(context.Context, string) (payment.Snapshot, error) {
				return payment.Snapshot{}, tt.err
			})
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			_, err := client.GetPaymentStatus(ctx, &paymentspb.GetPaymentStatusRequest{PaymentId: tt.id})
			if status.Code(err) != tt.code {
				t.Fatalf("got %v, want %s", err, tt.code)
			}
		})
	}
}

func TestGetPaymentStatusPropagatesCancellationAndDeadline(t *testing.T) {
	for _, expire := range []bool{false, true} {
		started, completed := make(chan struct{}), make(chan error, 1)
		client := newClient(t, func(ctx context.Context, _ string) (payment.Snapshot, error) {
			close(started)
			<-ctx.Done()
			completed <- ctx.Err()
			return payment.Snapshot{}, ctx.Err()
		})
		timeout := 5 * time.Second
		expected := codes.Canceled
		if expire {
			timeout, expected = 500*time.Millisecond, codes.DeadlineExceeded
		}
		ctx, cancel := context.WithTimeout(t.Context(), timeout)
		result := make(chan error, 1)
		go func() {
			_, err := client.GetPaymentStatus(ctx, &paymentspb.GetPaymentStatusRequest{PaymentId: id})
			result <- err
		}()
		select {
		case <-started:
		case <-time.After(5 * time.Second):
			cancel()
			t.Fatal("request did not reach the server")
		}
		if !expire {
			cancel()
		}
		if err := <-result; status.Code(err) != expected {
			cancel()
			t.Fatalf("got %v, want %s", err, expected)
		}
		cancel()
		select {
		case <-completed:
		case <-time.After(5 * time.Second):
			t.Fatal("store did not observe context cancellation")
		}
	}
}
