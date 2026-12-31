// Package payment содержит переходы платёжного агрегата и его порты.
package payment

import (
	"context"
	"errors"
	"regexp"
	"time"
)

var (
	ErrNotFound = errors.New("payment not found")
	ErrConflict = errors.New("payment command conflicts with stored state")
	uuidPattern = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
)

func ValidID(id string) bool {
	return id != "00000000-0000-0000-0000-000000000000" && uuidPattern.MatchString(id)
}

type Store interface {
	Apply(context.Context, Command) error
	AdvanceDue(context.Context) (bool, error)
	Dispatch(context.Context, func(context.Context, Event) error) (bool, error)
	Get(context.Context, string) (Snapshot, error)
	Ping(context.Context) error
}

type Kind string
type State string
type EventKind string

const (
	KindRequest Kind = "request"
	KindCancel  Kind = "cancel"

	Pending        State = "pending"
	RetryScheduled State = "retry_scheduled"
	Succeeded      State = "succeeded"
	Declined       State = "declined"
	RetryExhausted State = "retry_exhausted"
	Voided         State = "voided"
	Reversed       State = "reversed"

	AttemptFailed        EventKind = "attempt_failed"
	PaymentSucceeded     EventKind = "succeeded"
	PaymentFailed        EventKind = "failed"
	CompensationResolved EventKind = "compensation_resolved"

	ScenarioNormal           = "normal"
	ScenarioTransientFailure = "transient_failure"
	ScenarioTerminalFailure  = "terminal_failure"
	ScenarioRetryExhausted   = "retry_exhausted"

	OutcomeVoided          = "Voided"
	OutcomeReversed        = "Reversed"
	OutcomeAlreadyTerminal = "AlreadyTerminal"
)

func ValidScenario(s string) bool {
	switch s {
	case ScenarioNormal, ScenarioTransientFailure, ScenarioTerminalFailure, ScenarioRetryExhausted:
		return true
	default:
		return false
	}
}

type Command struct {
	MessageID     string
	CorrelationID string
	PaymentID     string
	OrderID       string
	Kind          Kind
	AmountMinor   int64
	Currency      string
	Scenario      string
	Reason        string
	OccurredAt    time.Time
	Deadline      time.Time
}

type Snapshot struct {
	PaymentID     string
	OrderID       string
	CorrelationID string
	AmountMinor   int64
	Currency      string
	Scenario      string
	State         State
	Version       int
	Attempts      int
	Reason        string
	Compensation  string
	UpdatedAt     time.Time
	NextAttemptAt time.Time
	Deadline      time.Time
	Events        []Event
}

type Event struct {
	MessageID     string
	CorrelationID string
	CausationID   string
	PaymentID     string
	OrderID       string
	Kind          EventKind
	AmountMinor   int64
	Currency      string
	OccurredAt    time.Time
	Version       int
	Attempts      int
	Reason        string
	Outcome       string
}

func New(c Command, now time.Time) (Snapshot, Event, bool) {
	s := Snapshot{
		PaymentID: c.PaymentID, OrderID: c.OrderID, CorrelationID: c.CorrelationID,
		AmountMinor: c.AmountMinor, Currency: c.Currency, Scenario: c.Scenario,
		State: Pending, UpdatedAt: now, NextAttemptAt: now, Deadline: c.Deadline,
	}
	if c.Kind == KindCancel {
		return Cancel(s, c, now)
	}
	return s, Event{}, false
}

// Attempt выполняет очередную имитацию под блокировкой агрегата.
func Attempt(s Snapshot, now time.Time) (Snapshot, Event, bool) {
	if (s.State != Pending && s.State != RetryScheduled) || s.NextAttemptAt.After(now) {
		return s, Event{}, false
	}
	s.Version++
	s.UpdatedAt = now
	s.NextAttemptAt = time.Time{}
	if !s.Deadline.IsZero() && !now.Before(s.Deadline) {
		s.State, s.Reason = Declined, "deadline_exceeded"
		return s, event(s, PaymentFailed, ""), true
	}

	s.Attempts++
	switch {
	case s.Scenario == ScenarioTerminalFailure:
		s.State, s.Reason = Declined, "payment_declined"
		return s, event(s, PaymentFailed, ""), true
	case s.Scenario == ScenarioRetryExhausted && s.Attempts >= 3:
		s.State, s.Reason = RetryExhausted, "retry_exhausted"
		return s, event(s, PaymentFailed, ""), true
	case s.Scenario == ScenarioRetryExhausted || (s.Scenario == ScenarioTransientFailure && s.Attempts == 1):
		s.State, s.Reason = RetryScheduled, "simulated_unavailable"
		s.NextAttemptAt = now.Add(time.Duration(s.Attempts) * time.Second)
		return s, event(s, AttemptFailed, ""), true
	default:
		s.State, s.Reason = Succeeded, ""
		return s, event(s, PaymentSucceeded, ""), true
	}
}

func Cancel(s Snapshot, c Command, now time.Time) (Snapshot, Event, bool) {
	if s.Compensation != "" {
		return s, Event{}, false
	}
	switch s.State {
	case Pending, RetryScheduled:
		s.State, s.Compensation = Voided, OutcomeVoided
	case Succeeded:
		s.State, s.Compensation = Reversed, OutcomeReversed
	default:
		s.Compensation = OutcomeAlreadyTerminal
	}
	s.Version++
	s.UpdatedAt = now
	if s.State == Voided || s.State == Reversed {
		s.Reason = c.Reason
	}
	s.NextAttemptAt = time.Time{}
	e := event(s, CompensationResolved, c.MessageID)
	e.Reason = c.Reason
	return s, e, true
}

func event(s Snapshot, kind EventKind, causationID string) Event {
	return Event{
		CorrelationID: s.CorrelationID, CausationID: causationID, PaymentID: s.PaymentID,
		OrderID: s.OrderID, Kind: kind, AmountMinor: s.AmountMinor, Currency: s.Currency,
		OccurredAt: s.UpdatedAt, Version: s.Version, Attempts: s.Attempts, Reason: s.Reason,
		Outcome: s.Compensation,
	}
}
