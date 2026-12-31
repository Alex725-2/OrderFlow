package main

import (
	"encoding/json"
	"testing"
	"time"
)

func sample() envelope[request] {
	at := time.Date(2026, 12, 29, 12, 13, 14, 123456700, time.UTC)
	return envelope[request]{
		MessageID: "ab25ddfd-cc5a-45fa-8a01-d34dd415d011", CorrelationID: "3a099d71-e8b6-481d-a39a-d1f3136ace14",
		MessageType: []string{requestURN}, SentTime: at,
		Message: request{PaymentID: "6542b807-c6b3-4f16-bcd2-b60399847c56",
			OrderID: "8a5579e4-7e64-47cb-bcfc-82b2598fd5a9",
			Amount:  9007199254740993, Currency: "USD", Timestamp: at, Scenario: "normal"},
	}
}

func TestEnvelopePreservesMinorUnitsAndTime(t *testing.T) {
	want := sample()
	body, err := json.Marshal(want)
	if err != nil {
		t.Fatal(err)
	}
	got, err := parseRequest(body)
	if err != nil {
		t.Fatal(err)
	}
	if got.Message.Amount != want.Message.Amount || !got.Message.Timestamp.Equal(want.Message.Timestamp) {
		t.Fatalf("changed message fields: got %+v, want %+v", got.Message, want.Message)
	}
}

func TestRejectsMalformedAndUnsupportedMessages(t *testing.T) {
	wrong := sample()
	wrong.MessageType = []string{"urn:message:Other:Request"}
	body, err := json.Marshal(wrong)
	if err != nil {
		t.Fatal(err)
	}
	for _, invalid := range [][]byte{[]byte("{"), body} {
		if _, err := parseRequest(invalid); err == nil {
			t.Fatal("invalid input was accepted")
		}
	}
}

func TestSameResultForTransportAndBusinessDuplicates(t *testing.T) {
	p := payments{byPayment: make(map[string]receipt), byMessage: make(map[string]string)}
	first := sample()
	want, duplicate, err := p.apply(first)
	if err != nil || duplicate {
		t.Fatalf("first: duplicate=%t err=%v", duplicate, err)
	}
	for _, id := range []string{first.MessageID, "a2087294-3c88-4fc7-9861-dc91a45bfe4a"} {
		in := first
		in.MessageID = id
		got, duplicate, err := p.apply(in)
		if err != nil || !duplicate || got.MessageID != want.MessageID || got.Message != want.Message {
			t.Fatalf("duplicate did not reuse result: duplicate=%t err=%v", duplicate, err)
		}
	}
	first.Message.Amount++
	if _, _, err := p.apply(first); err == nil {
		t.Fatal("conflicting duplicate was accepted")
	}
}
