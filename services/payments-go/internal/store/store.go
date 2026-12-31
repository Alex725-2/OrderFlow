package store

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"slices"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

type Store struct{ db *pgxpool.Pool }

var _ payment.Store = (*Store)(nil)

func Open(ctx context.Context, databaseURL string) (*Store, error) {
	cfg, err := pgxpool.ParseConfig(databaseURL)
	if err != nil {
		return nil, errors.New("invalid payments database URL")
	}
	cfg.MaxConns = 6
	cfg.MinConns = 0
	cfg.ConnConfig.ConnectTimeout = 3 * time.Second
	db, err := pgxpool.NewWithConfig(ctx, cfg)
	if err != nil {
		return nil, err
	}
	return &Store{db: db}, nil
}

func (s *Store) Close() { s.db.Close() }

func (s *Store) Ping(ctx context.Context) error {
	var ok bool
	if err := s.db.QueryRow(ctx, "SELECT to_regclass('payments.outbox') IS NOT NULL").Scan(&ok); err != nil {
		return err
	}
	if !ok {
		return errors.New("payments schema not ready")
	}
	return nil
}

const columns = `payment_id::text, order_id::text, correlation_id::text,
	COALESCE(amount_minor,0), COALESCE(currency,''), COALESCE(scenario,''),
	state, version, attempts, reason, compensation, updated_at, next_attempt_at, deadline,
	COALESCE(request_message_id::text,'')`

func readSnapshot(row pgx.Row) (p payment.Snapshot, requestID string, err error) {
	var due, deadline *time.Time
	err = row.Scan(&p.PaymentID, &p.OrderID, &p.CorrelationID, &p.AmountMinor, &p.Currency,
		&p.Scenario, &p.State, &p.Version, &p.Attempts, &p.Reason, &p.Compensation, &p.UpdatedAt,
		&due, &deadline, &requestID)
	if due != nil {
		p.NextAttemptAt = due.UTC()
	}
	if deadline != nil {
		p.Deadline = deadline.UTC()
	}
	p.UpdatedAt = p.UpdatedAt.UTC()
	return
}

func nullableTime(t time.Time) any {
	if t.IsZero() {
		return nil
	}
	return t.UTC().Truncate(time.Microsecond)
}

func (s *Store) Apply(ctx context.Context, command payment.Command) error {
	return pgx.BeginFunc(ctx, s.db, func(tx pgx.Tx) error {
		encoded, err := json.Marshal(command)
		if err != nil {
			return err
		}
		hash := sha256.Sum256(encoded)
		inserted, err := tx.Exec(ctx, `INSERT INTO payments.inbox(message_id,fingerprint)
			VALUES($1,$2) ON CONFLICT DO NOTHING`, command.MessageID, hash[:])
		if err != nil {
			return err
		}
		if inserted.RowsAffected() == 0 {
			var previous []byte
			if err := tx.QueryRow(ctx, "SELECT fingerprint FROM payments.inbox WHERE message_id=$1", command.MessageID).Scan(&previous); err != nil {
				return err
			}
			if !bytes.Equal(previous, hash[:]) {
				return payment.ErrConflict
			}
			return nil
		}
		var now time.Time
		if err := tx.QueryRow(ctx, "SELECT clock_timestamp()").Scan(&now); err != nil {
			return err
		}
		now = now.UTC()
		p, event, emit := payment.New(command, now)
		var requestID, amount, currency, scenario any
		if command.Kind == payment.KindRequest {
			requestID, amount, currency, scenario = command.MessageID, p.AmountMinor, p.Currency, p.Scenario
		}
		result, err := tx.Exec(ctx, `INSERT INTO payments.payment
			(payment_id,order_id,correlation_id,request_message_id,amount_minor,currency,scenario,state,
			version,attempts,reason,compensation,updated_at,next_attempt_at,deadline)
			VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15) ON CONFLICT DO NOTHING`,
			p.PaymentID, p.OrderID, p.CorrelationID, requestID, amount, currency, scenario,
			p.State, p.Version, p.Attempts, p.Reason, p.Compensation, p.UpdatedAt, nullableTime(p.NextAttemptAt), nullableTime(p.Deadline))
		if err != nil {
			return err
		}
		if result.RowsAffected() == 1 {
			if emit {
				return persistEvent(ctx, tx, event, command.MessageID)
			}
			return nil
		}
		existing, request, err := readSnapshot(tx.QueryRow(ctx,
			"SELECT "+columns+" FROM payments.payment WHERE payment_id=$1 FOR UPDATE", command.PaymentID))
		if errors.Is(err, pgx.ErrNoRows) {
			// A different payment already owns this order.
			return payment.ErrConflict
		}
		if err != nil {
			return err
		}
		if existing.OrderID != command.OrderID || existing.CorrelationID != command.CorrelationID {
			return payment.ErrConflict
		}
		if command.Kind == payment.KindRequest {
			if request == "" {
				// Pin the first late request without reopening a voided payment.
				_, err := tx.Exec(ctx, `UPDATE payments.payment SET request_message_id=$2,
					amount_minor=$3,currency=$4,scenario=$5,deadline=$6 WHERE payment_id=$1`,
					existing.PaymentID, command.MessageID, command.AmountMinor, command.Currency,
					command.Scenario, nullableTime(command.Deadline))
				return err
			}
			if existing.AmountMinor != command.AmountMinor ||
				existing.Currency != command.Currency || existing.Scenario != command.Scenario ||
				!existing.Deadline.Equal(command.Deadline.UTC().Truncate(time.Microsecond)) {
				return payment.ErrConflict
			}
			return nil
		}
		if err := tx.QueryRow(ctx, "SELECT clock_timestamp()").Scan(&now); err != nil {
			return err
		}
		p, event, emit = payment.Cancel(existing, command, now.UTC())
		if !emit {
			return nil
		}
		if err := update(ctx, tx, p); err != nil {
			return err
		}
		return persistEvent(ctx, tx, event, command.MessageID)
	})
}

func update(ctx context.Context, tx pgx.Tx, p payment.Snapshot) error {
	_, err := tx.Exec(ctx, `UPDATE payments.payment SET state=$2,version=$3,attempts=$4,
		reason=$5,compensation=$6,updated_at=$7,next_attempt_at=$8 WHERE payment_id=$1`,
		p.PaymentID, p.State, p.Version, p.Attempts, p.Reason, p.Compensation, p.UpdatedAt, nullableTime(p.NextAttemptAt))
	return err
}

func persistEvent(ctx context.Context, tx pgx.Tx, event payment.Event, causeID string) error {
	event.CausationID = causeID
	if err := tx.QueryRow(ctx, "SELECT gen_random_uuid()::text").Scan(&event.MessageID); err != nil {
		return err
	}
	payload, err := json.Marshal(event)
	if err != nil {
		return err
	}
	if _, err := tx.Exec(ctx, `INSERT INTO payments.event(message_id,payment_id,version,payload)
		VALUES($1,$2,$3,$4)`, event.MessageID, event.PaymentID, event.Version, payload); err != nil {
		return err
	}
	if event.Outcome != "" {
		if _, err := tx.Exec(ctx, `INSERT INTO payments.compensation(payment_id,command_id,occurred_at,outcome)
			VALUES($1,$2,$3,$4)`, event.PaymentID, causeID, event.OccurredAt, event.Outcome); err != nil {
			return err
		}
	}
	_, err = tx.Exec(ctx, "INSERT INTO payments.outbox(message_id) VALUES($1)", event.MessageID)
	return err
}

func (s *Store) AdvanceDue(ctx context.Context) (bool, error) {
	processed := false
	err := pgx.BeginFunc(ctx, s.db, func(tx pgx.Tx) error {
		p, requestID, err := readSnapshot(tx.QueryRow(ctx, "SELECT "+columns+`
			FROM payments.payment WHERE next_attempt_at <= statement_timestamp()
			ORDER BY next_attempt_at,payment_id LIMIT 1 FOR UPDATE SKIP LOCKED`))
		if errors.Is(err, pgx.ErrNoRows) {
			return nil
		}
		if err != nil {
			return err
		}
		var now time.Time
		if err := tx.QueryRow(ctx, "SELECT clock_timestamp()").Scan(&now); err != nil {
			return err
		}
		updated, event, emit := payment.Attempt(p, now.UTC())
		if !emit {
			return fmt.Errorf("due payment %s has no applicable transition", p.PaymentID)
		}
		if err := update(ctx, tx, updated); err != nil {
			return err
		}
		if updated.Attempts > p.Attempts {
			if _, err := tx.Exec(ctx, `INSERT INTO payments.attempt(payment_id,attempt_no,occurred_at,outcome,reason)
				VALUES($1,$2,$3,$4,$5)`, p.PaymentID, updated.Attempts, event.OccurredAt, event.Kind, event.Reason); err != nil {
				return err
			}
		}
		processed = true
		return persistEvent(ctx, tx, event, requestID)
	})
	return processed && err == nil, err
}

func (s *Store) Get(ctx context.Context, id string) (p payment.Snapshot, err error) {
	err = pgx.BeginTxFunc(ctx, s.db, pgx.TxOptions{IsoLevel: pgx.RepeatableRead, AccessMode: pgx.ReadOnly}, func(tx pgx.Tx) error {
		var err error
		p, _, err = readSnapshot(tx.QueryRow(ctx, "SELECT "+columns+" FROM payments.payment WHERE payment_id=$1", id))
		if errors.Is(err, pgx.ErrNoRows) {
			return payment.ErrNotFound
		}
		if err != nil {
			return err
		}
		rows, err := tx.Query(ctx, "SELECT payload FROM payments.event WHERE payment_id=$1 ORDER BY version DESC LIMIT 20", id)
		if err != nil {
			return err
		}
		defer rows.Close()
		for rows.Next() {
			var event payment.Event
			if err := rows.Scan(&event); err != nil {
				return err
			}
			p.Events = append(p.Events, event)
		}
		slices.Reverse(p.Events)
		return rows.Err()
	})
	return
}
