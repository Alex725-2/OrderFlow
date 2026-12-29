package store

import (
	"context"
	"errors"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/jackc/pgx/v5"
)

// Dispatch reserves one unpublished event. A crashed dispatcher rolls back its lock,
// so the next dispatcher retries publication with the original MessageID.
func (s *Store) Dispatch(ctx context.Context, publish func(context.Context, payment.Event) error) (bool, error) {
	var publishErr error
	dispatched := false
	err := pgx.BeginFunc(ctx, s.db, func(tx pgx.Tx) error {
		var event payment.Event
		var failures int
		err := tx.QueryRow(ctx, `SELECT e.payload,o.send_attempts FROM payments.outbox o
			JOIN payments.event e USING(message_id)
			WHERE o.sent_at IS NULL AND o.next_send_at <= statement_timestamp()
			AND NOT EXISTS (
				SELECT 1 FROM payments.event earlier JOIN payments.outbox pending USING(message_id)
				WHERE earlier.payment_id=e.payment_id AND earlier.version<e.version AND pending.sent_at IS NULL)
			ORDER BY o.next_send_at,o.message_id LIMIT 1 FOR UPDATE OF o SKIP LOCKED`).Scan(&event, &failures)
		if errors.Is(err, pgx.ErrNoRows) {
			return nil
		}
		if err != nil {
			return err
		}
		sendCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
		publishErr = publish(sendCtx, event)
		cancel()
		if publishErr != nil {
			delay := 1 << min(failures, 5)
			_, err = tx.Exec(ctx, `UPDATE payments.outbox SET send_attempts=send_attempts+1,
				next_send_at=clock_timestamp()+$2::integer * interval '1 second' WHERE message_id=$1`,
				event.MessageID, delay)
			return err
		}
		dispatched = true
		_, err = tx.Exec(ctx, "UPDATE payments.outbox SET sent_at=clock_timestamp() WHERE message_id=$1", event.MessageID)
		return err
	})
	return dispatched && err == nil, errors.Join(err, publishErr)
}
