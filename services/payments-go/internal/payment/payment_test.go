package payment

import (
	"testing"
	"time"
)

func TestPaymentScenarios(t *testing.T) {
	tests := []struct {
		scenario string
		state    State
		steps    int
		events   []EventKind
	}{
		{ScenarioNormal, Succeeded, 1, []EventKind{PaymentSucceeded}},
		{ScenarioTransientFailure, Succeeded, 2, []EventKind{AttemptFailed, PaymentSucceeded}},
		{ScenarioTerminalFailure, Declined, 1, []EventKind{PaymentFailed}},
		{ScenarioRetryExhausted, RetryExhausted, 3, []EventKind{AttemptFailed, AttemptFailed, PaymentFailed}},
	}
	for _, tt := range tests {
		t.Run(tt.scenario, func(t *testing.T) {
			now := time.Now().UTC()
			s, _, changed := New(Command{Kind: KindRequest, Scenario: tt.scenario}, now)
			if changed || s.State != Pending || s.Version != 0 {
				t.Fatalf("new request %+v", s)
			}
			for i, kind := range tt.events {
				now = s.NextAttemptAt
				if _, _, early := Attempt(s, now.Add(-time.Millisecond)); early {
					t.Fatal("attempt started before it was due")
				}
				next, e, changed := Attempt(s, now)
				if !changed || e.Kind != kind || e.Version != i+1 || e.Attempts != i+1 {
					t.Fatalf("attempt %d event %+v", i+1, e)
				}
				s = next
			}
			if s.State != tt.state || s.Attempts != tt.steps {
				t.Fatalf("unexpected final state %+v", s)
			}
			if _, _, changed := Attempt(s, now.Add(time.Hour)); changed {
				t.Fatal("terminal payment accepted a late attempt")
			}
		})
	}
}

func TestCompensationIsOnlyAppliedOnce(t *testing.T) {
	tests := []struct {
		initial State
		final   State
		outcome string
	}{
		{Pending, Voided, OutcomeVoided}, {RetryScheduled, Voided, OutcomeVoided},
		{Succeeded, Reversed, OutcomeReversed}, {Declined, Declined, OutcomeAlreadyTerminal},
	}
	for _, tt := range tests {
		t.Run(string(tt.initial), func(t *testing.T) {
			now := time.Now().UTC()
			cmd := Command{Kind: KindCancel, MessageID: "cancel-first", Reason: "order_cancelled"}
			s, e, changed := Cancel(Snapshot{State: tt.initial}, cmd, now)
			if !changed || s.State != tt.final || s.Compensation != tt.outcome ||
				e.Kind != CompensationResolved || e.CausationID != cmd.MessageID || e.Outcome != tt.outcome || e.Reason != cmd.Reason {
				t.Fatalf("unexpected compensation: %+v %+v", s, e)
			}
			cmd.MessageID = "cancel-duplicate"
			if next, _, duplicateChanged := Cancel(s, cmd, now.Add(time.Second)); duplicateChanged || next.Version != s.Version {
				t.Fatal("duplicate cancelled again")
			}
			if _, _, late := Attempt(s, now.Add(time.Hour)); late {
				t.Fatal("compensated payment allowed a late attempt")
			}
		})
	}
}

func TestCancelAsFirstCommandCreatesTombstone(t *testing.T) {
	s, e, changed := New(Command{Kind: KindCancel, Reason: "order_cancelled"}, time.Now().UTC())
	if !changed || s.State != Voided || s.Attempts != 0 || !s.NextAttemptAt.IsZero() || e.Outcome != OutcomeVoided {
		t.Fatalf("unexpected tombstone %+v %+v", s, e)
	}
}

func TestExpiredPaymentDoesNotSimulateCharge(t *testing.T) {
	now := time.Now().UTC()
	s, _, _ := New(Command{Kind: KindRequest, Scenario: ScenarioNormal, Deadline: now}, now)
	next, e, changed := Attempt(s, now)
	if !changed || next.State != Declined || e.Reason != "deadline_exceeded" || next.Attempts != 0 {
		t.Fatalf("unexpected deadline result %+v %+v", next, e)
	}
}
