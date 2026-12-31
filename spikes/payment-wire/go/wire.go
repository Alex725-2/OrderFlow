package main

import (
	"crypto/rand"
	"encoding/json"
	"errors"
	"fmt"
	"regexp"
	"slices"
	"strings"
	"time"
)

const (
	contentType = "application/vnd.masstransit+json"
	requestURN  = "urn:message:OrderFlow.Contracts.Payments.V1:RequestPaymentV1"
	resultURN   = "urn:message:OrderFlow.Contracts.Payments.V1:PaymentSucceededV1"
	headerKey   = "x-orderflow-spike"
	headerValue = "payment-wire-v1"
)

var uuidPattern = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)

type envelope[T any] struct {
	MessageID     string         `json:"messageId"`
	CorrelationID string         `json:"correlationId"`
	MessageType   []string       `json:"messageType"`
	Message       T              `json:"message"`
	SentTime      time.Time      `json:"sentTime"`
	Headers       map[string]any `json:"headers,omitempty"`
}

type request struct {
	PaymentID string    `json:"paymentId"`
	OrderID   string    `json:"orderId"`
	Amount    int64     `json:"amountMinor"`
	Currency  string    `json:"currency"`
	Timestamp time.Time `json:"occurredAtUtc"`
	Scenario  string    `json:"scenario"`
}

type result struct {
	PaymentID string    `json:"paymentId"`
	OrderID   string    `json:"orderId"`
	Amount    int64     `json:"amountMinor"`
	Currency  string    `json:"currency"`
	Timestamp time.Time `json:"occurredAtUtc"`
	Version   int       `json:"version"`
}

func parseRequest(body []byte) (envelope[request], error) {
	var incoming envelope[request]
	if err := json.Unmarshal(body, &incoming); err != nil {
		return incoming, fmt.Errorf("decode JSON: %w", err)
	}
	m := incoming.Message
	for _, id := range []string{incoming.MessageID, incoming.CorrelationID, m.PaymentID, m.OrderID} {
		if !uuidPattern.MatchString(id) || id == "00000000-0000-0000-0000-000000000000" {
			return incoming, errors.New("invalid or absent UUID")
		}
	}
	_, offset := m.Timestamp.Zone()
	if !slices.Contains(incoming.MessageType, requestURN) || incoming.SentTime.IsZero() ||
		m.Timestamp.IsZero() || offset != 0 || m.Amount <= 0 || m.Currency != "USD" ||
		(m.Scenario != "normal" && m.Scenario != "redelivery") {
		return incoming, errors.New("invalid message type, timestamps, monetary amount, currency or scenario")
	}
	incoming.MessageID = strings.ToLower(incoming.MessageID)
	incoming.CorrelationID = strings.ToLower(incoming.CorrelationID)
	incoming.Message.PaymentID = strings.ToLower(m.PaymentID)
	incoming.Message.OrderID = strings.ToLower(m.OrderID)
	incoming.Message.Timestamp = m.Timestamp.UTC()
	return incoming, nil
}

type receipt struct {
	original request
	response envelope[result]
}

// Состояние spike живёт только до завершения процесса.
type payments struct {
	byPayment map[string]receipt
	byMessage map[string]string
}

func (p *payments) apply(in envelope[request]) (envelope[result], bool, error) {
	m := in.Message
	if previousID, ok := p.byMessage[in.MessageID]; ok && previousID != m.PaymentID {
		return envelope[result]{}, false, errors.New("message ID reused for a different payment")
	}
	if previous, ok := p.byPayment[m.PaymentID]; ok {
		if previous.original != m || previous.response.CorrelationID != in.CorrelationID {
			return envelope[result]{}, false, errors.New("payment key reused with conflicting data")
		}
		p.byMessage[in.MessageID] = m.PaymentID
		return previous.response, true, nil
	}
	now := time.Now().UTC()
	out := envelope[result]{
		MessageID: newUUID(), CorrelationID: in.CorrelationID, MessageType: []string{resultURN},
		SentTime: now, Headers: map[string]any{headerKey: headerValue, "x-orderflow-causation-id": in.MessageID},
		Message: result{PaymentID: m.PaymentID, OrderID: m.OrderID, Amount: m.Amount,
			Currency: m.Currency, Timestamp: now, Version: 1},
	}
	p.byPayment[m.PaymentID] = receipt{original: m, response: out}
	p.byMessage[in.MessageID] = m.PaymentID
	return out, false, nil
}

func newUUID() string {
	var id [16]byte
	_, _ = rand.Read(id[:])
	id[6] = id[6]&0x0f | 0x40
	id[8] = id[8]&0x3f | 0x80
	return fmt.Sprintf("%x-%x-%x-%x-%x", id[:4], id[4:6], id[6:8], id[8:10], id[10:])
}
