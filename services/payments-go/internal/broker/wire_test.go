package broker

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"strings"
	"testing"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	amqp "github.com/rabbitmq/amqp091-go"
)

const (
	messageID = "6464debc-8240-4863-ab70-b2c6818e4831"
	corrID    = "e1d93787-1557-4e99-aef5-1aaa1aa506f9"
	paymentID = "40baac5b-bfd4-4f2b-adc1-94f2018da679"
	orderID   = "aca8d6b1-2560-4894-b5ad-e2fdcfa89143"
)

func exampleDelivery(t *testing.T) amqp.Delivery {
	t.Helper()
	now := time.Now().UTC()
	wire := envelope[commandBody]{
		MessageID: messageID, CorrelationID: corrID, MessageType: []string{urnPrefix + "RequestPaymentV1"},
		SentTime: now, Message: commandBody{PaymentID: paymentID, OrderID: orderID,
			AmountMinor: 9007199254740993, Currency: "USD", Scenario: payment.ScenarioNormal, OccurredAt: now},
	}
	body, err := json.Marshal(wire)
	if err != nil {
		t.Fatal(err)
	}
	return amqp.Delivery{MessageId: messageID, CorrelationId: corrID, Exchange: RequestExchange, ContentType: ContentType, Body: body}
}

func TestWirePreservesInt64AndCorrelation(t *testing.T) {
	d := exampleDelivery(t)
	c, err := decode(d)
	if err != nil || c.AmountMinor != 9007199254740993 || c.CorrelationID != corrID || c.PaymentID != paymentID {
		t.Fatalf("decoded %+v: %v", c, err)
	}
	exchange, result, err := encode(payment.Event{Kind: payment.PaymentSucceeded, MessageID: messageID,
		CorrelationID: corrID, CausationID: messageID, AmountMinor: c.AmountMinor, OccurredAt: c.OccurredAt})
	if err != nil || exchange != SuccessExchange || result.ContentType != ContentType ||
		result.CorrelationId != corrID || !strings.Contains(string(result.Body), "9007199254740993") {
		t.Fatalf("encoded %+v: %v", result, err)
	}
	d.CorrelationId = orderID
	if _, err := decode(d); err == nil {
		t.Fatal("accepted conflicting AMQP correlation")
	}
}

type storeStub struct {
	payment.Store
	apply func() error
}

func (s storeStub) Apply(context.Context, payment.Command) error {
	return s.apply()
}

type acknowledgement struct {
	onAck    func()
	rejected bool
}

func (a *acknowledgement) Ack(uint64, bool) error {
	a.onAck()
	return nil
}

func (a *acknowledgement) Nack(uint64, bool, bool) error { panic("unexpected nack") }

func (a *acknowledgement) Reject(_ uint64, requeue bool) error {
	a.rejected = !requeue
	return nil
}

func TestAcknowledgesOnlyCommittedCommands(t *testing.T) {
	committed, acked := false, false
	d := exampleDelivery(t)
	ack := &acknowledgement{onAck: func() {
		if !committed {
			t.Fatal("ack before completed transaction")
		}
		acked = true
	}}
	d.Acknowledger = ack
	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	stub := storeStub{apply: func() error { committed = true; return nil }}
	if err := New("", stub, logger).handle(t.Context(), d); err != nil || !acked {
		t.Fatalf("commit not acknowledged: %v", err)
	}

	stub.apply = func() error { return errors.New("database unavailable") }
	acked = false
	if err := New("", stub, logger).handle(t.Context(), d); err == nil || acked || ack.rejected {
		t.Fatal("database error should leave delivery pending")
	}
	d.Body = []byte("{")
	if err := New("", stub, logger).handle(t.Context(), d); err != nil || !ack.rejected || acked {
		t.Fatal("invalid command should be rejected without requeue")
	}
}
