// Package broker связывает MassTransit envelope с транзакционным портом платежей.
package broker

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"sync/atomic"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	amqp "github.com/rabbitmq/amqp091-go"
)

type Broker struct {
	url            string
	store          payment.Store
	log            *slog.Logger
	consumerReady  atomic.Bool
	publisherReady atomic.Bool
	accepted       atomic.Uint64
	rejected       atomic.Uint64
	published      atomic.Uint64
	restarts       atomic.Uint64
}

type Stats struct {
	Accepted, Rejected, Published, Restarts uint64
}

func New(url string, store payment.Store, logger *slog.Logger) *Broker {
	return &Broker{url: url, store: store, log: logger}
}

func (b *Broker) Ready() bool {
	return b.consumerReady.Load() && b.publisherReady.Load()
}

func (b *Broker) Stats() Stats {
	return Stats{b.accepted.Load(), b.rejected.Load(), b.published.Load(), b.restarts.Load()}
}

func (b *Broker) RunConsumer(ctx context.Context) {
	b.run(ctx, "consumer", b.consume)
}

func (b *Broker) RunPublisher(ctx context.Context) {
	b.run(ctx, "publisher", b.dispatch)
}

func (b *Broker) run(ctx context.Context, component string, operation func(context.Context) error) {
	for delay := time.Second; ctx.Err() == nil; delay = min(delay*2, 5*time.Second) {
		start := time.Now()
		err := operation(ctx)
		if ctx.Err() != nil {
			return
		}
		b.restarts.Add(1)
		b.log.Warn("RabbitMQ operation interrupted", "component", component, "error_type", fmt.Sprintf("%T", err))
		if time.Since(start) >= 10*time.Second {
			delay = time.Second
		}
		if !wait(ctx, delay) {
			return
		}
	}
}

func (b *Broker) consume(ctx context.Context) error {
	conn, err := dial(ctx, b.url)
	if err != nil {
		return err
	}
	defer closeConnection(conn)
	ch, err := conn.Channel()
	if err != nil {
		return err
	}
	if err := declareConsumer(ch); err != nil {
		return err
	}
	if err := ch.Qos(1, 0, false); err != nil {
		return err
	}
	deliveries, err := ch.Consume(CommandQueue, "", false, false, false, false, nil)
	if err != nil {
		return err
	}
	b.consumerReady.Store(true)
	defer b.consumerReady.Store(false)
	b.log.Info("RabbitMQ consumer ready", "queue", CommandQueue)
	for ctx.Err() == nil {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case d, ok := <-deliveries:
			if !ok {
				return errors.New("RabbitMQ delivery channel closed")
			}
			if ctx.Err() != nil {
				return ctx.Err()
			}
			if err := b.handle(ctx, d); err != nil {
				return err
			}
		}
	}
	return ctx.Err()
}

func (b *Broker) handle(ctx context.Context, d amqp.Delivery) error {
	c, err := decode(d)
	if err != nil {
		b.rejected.Add(1)
		b.log.Warn("invalid payment command", "reason", err.Error())
		return d.Reject(false)
	}
	// После остановки приёма только уже принятой транзакции даётся срок завершиться.
	op, cancel := context.WithTimeout(context.WithoutCancel(ctx), 5*time.Second)
	defer cancel()
	if err := b.store.Apply(op, c); err != nil {
		if errors.Is(err, payment.ErrConflict) {
			b.rejected.Add(1)
			b.log.Warn("conflicting payment command", "payment_id", c.PaymentID, "message_id", c.MessageID)
			return d.Reject(false)
		}
		// Закрытие соединения возвращает неподтверждённое сообщение в очередь.
		return err
	}
	if err := d.Ack(false); err != nil {
		return err
	}
	b.accepted.Add(1)
	b.log.Info("payment command committed", "payment_id", c.PaymentID,
		"message_id", c.MessageID, "correlation_id", c.CorrelationID, "redelivered", d.Redelivered)
	return nil
}

func (b *Broker) dispatch(ctx context.Context) error {
	pub, err := OpenPublisher(ctx, b.url)
	if err != nil {
		return err
	}
	defer pub.Close()
	b.publisherReady.Store(true)
	defer b.publisherReady.Store(false)
	for ctx.Err() == nil {
		if pub.conn.IsClosed() {
			return errors.New("RabbitMQ publisher connection closed")
		}
		op, cancel := context.WithTimeout(ctx, 10*time.Second)
		dispatched, err := b.store.Dispatch(op, pub.Publish)
		cancel()
		if err != nil {
			return err
		}
		if dispatched {
			b.published.Add(1)
		} else if !wait(ctx, 250*time.Millisecond) {
			return ctx.Err()
		}
	}
	return ctx.Err()
}

func declareConsumer(ch *amqp.Channel) error {
	for _, name := range []string{RequestExchange, CancelExchange} {
		if err := ch.ExchangeDeclare(name, "fanout", true, false, false, false, nil); err != nil {
			return err
		}
	}
	if err := ch.ExchangeDeclare(quarantineExchange, "direct", true, false, false, false, nil); err != nil {
		return err
	}
	if _, err := ch.QueueDeclare(QuarantineQueue, true, false, false, false, nil); err != nil {
		return err
	}
	if err := ch.QueueBind(QuarantineQueue, QuarantineQueue, quarantineExchange, false, nil); err != nil {
		return err
	}
	args := amqp.Table{"x-dead-letter-exchange": quarantineExchange, "x-dead-letter-routing-key": QuarantineQueue}
	if _, err := ch.QueueDeclare(CommandQueue, true, false, false, false, args); err != nil {
		return err
	}
	for _, name := range []string{RequestExchange, CancelExchange} {
		if err := ch.QueueBind(CommandQueue, "", name, false, nil); err != nil {
			return err
		}
	}
	return nil
}

func wait(ctx context.Context, duration time.Duration) bool {
	timer := time.NewTimer(duration)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}
