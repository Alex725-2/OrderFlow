package store

import (
	"context"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/broker"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/rpc/paymentspb"
	amqp "github.com/rabbitmq/amqp091-go"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
)

func TestServiceProcess(t *testing.T) {
	binary := os.Getenv("ORDERFLOW_TEST_SERVICE_EXE")
	if binary == "" {
		t.Skip("run test-local.py for the real service process")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 55*time.Second)
	defer cancel()
	httpAddr, rpcAddr := freeAddress(t), freeAddress(t)
	httpClient := &http.Client{Timeout: time.Second}
	ready := func() bool {
		response, err := httpClient.Get("http://" + httpAddr + "/health/ready")
		if err != nil {
			return false
		}
		defer response.Body.Close()
		return response.StatusCode == http.StatusOK
	}
	start := func(name string) func() {
		t.Helper()
		path := filepath.Join(filepath.Dir(binary), name+".log")
		log, err := os.Create(path)
		must(t, err)
		cmd := exec.CommandContext(ctx, binary)
		cmd.Env = append(os.Environ(),
			"PAYMENTS_DATABASE_URL="+os.Getenv("ORDERFLOW_TEST_DB"),
			"PAYMENTS_AMQP_URL="+os.Getenv("ORDERFLOW_TEST_AMQP"),
			"PAYMENTS_HTTP_ADDR="+httpAddr, "PAYMENTS_GRPC_ADDR="+rpcAddr)
		cmd.Stdout, cmd.Stderr = log, log
		must(t, cmd.Start())
		must(t, log.Close())
		return func() {
			_ = cmd.Process.Kill()
			_ = cmd.Wait()
		}
	}
	stop := start("service-first")
	defer stop()
	wait(t, ready)
	conn, err := amqp.Dial(os.Getenv("ORDERFLOW_TEST_AMQP"))
	must(t, err)
	defer conn.Close()
	channel, err := conn.Channel()
	must(t, err)
	defer channel.Close()
	observer, err := channel.QueueDeclare("", false, true, true, false, nil)
	must(t, err)
	for _, exchange := range []string{broker.SuccessExchange, broker.AttemptExchange} {
		must(t, channel.QueueBind(observer.Name, "", exchange, false, nil))
	}
	input := command(2000, "transient_failure")
	sendRequest(t, ctx, channel, input)
	must(t, channel.PublishWithContext(ctx, broker.RequestExchange, "", true, false, amqp.Publishing{
		Body: []byte("{invalid"), ContentType: broker.ContentType,
	}))
	wait(t, func() bool {
		d, ok, err := channel.Get(broker.QuarantineQueue, true)
		must(t, err)
		return ok && string(d.Body) == "{invalid"
	})
	var types []string
	wait(t, func() bool {
		message, ok, err := channel.Get(observer.Name, true)
		must(t, err)
		if !ok {
			return false
		}
		var event struct {
			Message struct {
				PaymentID   string `json:"paymentId"`
				AmountMinor int64  `json:"amountMinor"`
			} `json:"message"`
			MessageType []string `json:"messageType"`
		}
		must(t, json.Unmarshal(message.Body, &event))
		if event.Message.PaymentID == input.PaymentID {
			if event.Message.AmountMinor != input.AmountMinor {
				t.Fatal("wire amount lost precision")
			}
			types = append(types, event.MessageType...)
		}
		return len(types) >= 2
	})
	if !strings.HasSuffix(types[0], ":PaymentAttemptFailedV1") || !strings.HasSuffix(types[1], ":PaymentSucceededV1") {
		t.Fatalf("unexpected result sequence: %v", types)
	}
	stop()
	stopSecond := start("service-restarted")
	defer stopSecond()
	wait(t, ready)
	response, err := httpClient.Get("http://" + httpAddr + "/metrics")
	must(t, err)
	metrics, err := io.ReadAll(response.Body)
	response.Body.Close()
	must(t, err)
	if response.StatusCode != 200 || len(metrics) == 0 {
		t.Fatal("metrics not available")
	}
	rpcConn, err := grpc.NewClient(rpcAddr, grpc.WithTransportCredentials(insecure.NewCredentials()))
	must(t, err)
	defer rpcConn.Close()
	api := paymentspb.NewPaymentServiceClient(rpcConn)
	rpcCtx, done := context.WithTimeout(ctx, time.Second)
	defer done()
	reply, err := api.GetPaymentStatus(rpcCtx, &paymentspb.GetPaymentStatusRequest{PaymentId: input.PaymentID})
	must(t, err)
	if reply.GetVersion() != 2 || reply.GetAttempts() != 2 || len(reply.GetHistory()) != 2 ||
		reply.GetState() != paymentspb.PaymentState_PAYMENT_STATE_SUCCEEDED {
		t.Fatalf("unexpected persisted gRPC result: %v", reply)
	}
	_, err = api.GetPaymentStatus(rpcCtx, &paymentspb.GetPaymentStatusRequest{PaymentId: "invalid"})
	if status.Code(err) != codes.InvalidArgument {
		t.Fatalf("invalid ID returned %v", err)
	}
	_, err = api.GetPaymentStatus(rpcCtx, &paymentspb.GetPaymentStatusRequest{PaymentId: testID(9999)})
	if status.Code(err) != codes.NotFound {
		t.Fatalf("unknown ID returned %v", err)
	}
	aborted, abort := context.WithCancel(ctx)
	abort()
	_, err = api.GetPaymentStatus(aborted, &paymentspb.GetPaymentStatusRequest{PaymentId: input.PaymentID})
	if status.Code(err) != codes.Canceled {
		t.Fatalf("cancelled RPC returned %v", err)
	}
	t.Log("real service, retry, MassTransit wire, restart, readiness, metrics and gRPC verified")
}

func freeAddress(t *testing.T) string {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	must(t, err)
	addr := l.Addr().String()
	must(t, l.Close())
	return addr
}

func sendRequest(t *testing.T, ctx context.Context, ch *amqp.Channel, input payment.Command) {
	t.Helper()
	body, err := json.Marshal(map[string]any{
		"messageId": input.MessageID, "correlationId": input.CorrelationID,
		"messageType": []string{"urn:message:OrderFlow.Contracts.Payments.V1:RequestPaymentV1"},
		"sentTime":    input.OccurredAt,
		"message": map[string]any{"paymentId": input.PaymentID, "orderId": input.OrderID,
			"amountMinor": input.AmountMinor, "currency": input.Currency, "scenario": input.Scenario,
			"occurredAtUtc": input.OccurredAt},
	})
	must(t, err)
	must(t, ch.PublishWithContext(ctx, broker.RequestExchange, "", true, false, amqp.Publishing{
		Body: body, ContentType: broker.ContentType, MessageId: input.MessageID, CorrelationId: input.CorrelationID,
	}))
}
