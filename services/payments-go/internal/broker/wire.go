package broker

import (
	"encoding/json"
	"errors"
	"regexp"
	"slices"
	"strings"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	amqp "github.com/rabbitmq/amqp091-go"
)

const (
	ContentType          = "application/vnd.masstransit+json"
	RequestExchange      = "orderflow-payments-request-v1"
	CancelExchange       = "orderflow-payments-cancel-v1"
	AttemptExchange      = "orderflow-payments-attempt-failed-v1"
	SuccessExchange      = "orderflow-payments-succeeded-v1"
	FailureExchange      = "orderflow-payments-failed-v1"
	CancelResultExchange = "orderflow-payments-compensation-resolved-v1"
	CommandQueue         = "orderflow-go-payment-commands-v1"
	QuarantineQueue      = "orderflow-go-payment-quarantine-v1"
	quarantineExchange   = "orderflow-payments-quarantine-v1"
	urnPrefix            = "urn:message:OrderFlow.Contracts.Payments.V1:"
)

var reasonPattern = regexp.MustCompile(`^[a-z][a-z0-9_]{0,63}$`)

type envelope[T any] struct {
	MessageID     string         `json:"messageId"`
	CorrelationID string         `json:"correlationId"`
	MessageType   []string       `json:"messageType"`
	Message       T              `json:"message"`
	SentTime      time.Time      `json:"sentTime"`
	Headers       map[string]any `json:"headers,omitempty"`
}

type commandBody struct {
	PaymentID   string    `json:"paymentId"`
	OrderID     string    `json:"orderId"`
	AmountMinor int64     `json:"amountMinor"`
	Currency    string    `json:"currency"`
	Scenario    string    `json:"scenario"`
	Reason      string    `json:"reason"`
	OccurredAt  time.Time `json:"occurredAtUtc"`
	Deadline    time.Time `json:"deadlineAtUtc"`
}

func decode(d amqp.Delivery) (payment.Command, error) {
	var c payment.Command
	if d.ContentType != ContentType || d.RoutingKey != "" || len(d.Body) > 65536 {
		return c, errors.New("invalid transport metadata or command size")
	}
	var urn string
	switch d.Exchange {
	case RequestExchange:
		c.Kind, urn = payment.KindRequest, urnPrefix+"RequestPaymentV1"
	case CancelExchange:
		c.Kind, urn = payment.KindCancel, urnPrefix+"CancelPaymentV1"
	default:
		return c, errors.New("unsupported command exchange")
	}
	var m envelope[commandBody]
	if err := json.Unmarshal(d.Body, &m); err != nil {
		return c, errors.New("invalid MassTransit JSON envelope")
	}
	if !slices.Contains(m.MessageType, urn) || !utc(m.SentTime) || !utc(m.Message.OccurredAt) {
		return c, errors.New("invalid message type or UTC timestamp")
	}
	c.MessageID, c.CorrelationID = strings.ToLower(m.MessageID), strings.ToLower(m.CorrelationID)
	c.PaymentID, c.OrderID = strings.ToLower(m.Message.PaymentID), strings.ToLower(m.Message.OrderID)
	for _, id := range []string{c.MessageID, c.CorrelationID, c.PaymentID, c.OrderID} {
		if !payment.ValidID(id) {
			return c, errors.New("invalid message identifier")
		}
	}
	if !strings.EqualFold(d.MessageId, c.MessageID) || !strings.EqualFold(d.CorrelationId, c.CorrelationID) {
		return c, errors.New("AMQP properties and envelope identifiers differ")
	}
	c.OccurredAt = m.Message.OccurredAt.UTC()
	if c.Kind == payment.KindCancel {
		if !reasonPattern.MatchString(m.Message.Reason) {
			return c, errors.New("invalid cancellation reason")
		}
		c.Reason = m.Message.Reason
		return c, nil
	}
	c.AmountMinor, c.Currency, c.Scenario = m.Message.AmountMinor, m.Message.Currency, m.Message.Scenario
	if c.AmountMinor <= 0 || c.Currency != "USD" || !payment.ValidScenario(c.Scenario) {
		return c, errors.New("invalid payment amount, currency or scenario")
	}
	if !m.Message.Deadline.IsZero() {
		if !utc(m.Message.Deadline) {
			return c, errors.New("invalid payment deadline")
		}
		c.Deadline = m.Message.Deadline.UTC()
	}
	return c, nil
}

type resultBody struct {
	PaymentID   string    `json:"paymentId"`
	OrderID     string    `json:"orderId"`
	AmountMinor int64     `json:"amountMinor"`
	Currency    string    `json:"currency"`
	OccurredAt  time.Time `json:"occurredAtUtc"`
	Version     int       `json:"version"`
	Attempts    int       `json:"attempts"`
	Reason      string    `json:"reason,omitempty"`
	Outcome     string    `json:"outcome,omitempty"`
}

func encode(e payment.Event) (string, amqp.Publishing, error) {
	var exchange, name string
	switch e.Kind {
	case payment.AttemptFailed:
		exchange, name = AttemptExchange, "PaymentAttemptFailedV1"
	case payment.PaymentSucceeded:
		exchange, name = SuccessExchange, "PaymentSucceededV1"
	case payment.PaymentFailed:
		exchange, name = FailureExchange, "PaymentFailedV1"
	case payment.CompensationResolved:
		exchange, name = CancelResultExchange, "PaymentCompensationResolvedV1"
	default:
		return "", amqp.Publishing{}, errors.New("unsupported outbox event type")
	}

	headers := amqp.Table{"x-orderflow-causation-id": e.CausationID}
	body, err := json.Marshal(envelope[resultBody]{
		MessageID: e.MessageID, CorrelationID: e.CorrelationID,
		MessageType: []string{urnPrefix + name}, SentTime: time.Now().UTC(),
		Headers: map[string]any(headers),
		Message: resultBody{PaymentID: e.PaymentID, OrderID: e.OrderID, AmountMinor: e.AmountMinor,
			Currency: e.Currency, OccurredAt: e.OccurredAt.UTC(), Version: e.Version,
			Attempts: e.Attempts, Reason: e.Reason, Outcome: e.Outcome},
	})
	return exchange, amqp.Publishing{
		Headers: headers, ContentType: ContentType, DeliveryMode: amqp.Persistent,
		MessageId: e.MessageID, CorrelationId: e.CorrelationID, Body: body,
	}, err
}

func utc(t time.Time) bool {
	_, offset := t.Zone()
	return !t.IsZero() && offset == 0
}
