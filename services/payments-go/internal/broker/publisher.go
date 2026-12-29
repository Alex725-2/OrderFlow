package broker

import (
	"context"
	"errors"
	"fmt"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	amqp "github.com/rabbitmq/amqp091-go"
)

// Publisher последовательно подтверждает публикации на одном AMQP-канале.
type Publisher struct {
	conn    *amqp.Connection
	channel *amqp.Channel
	returns <-chan amqp.Return
}

func dial(ctx context.Context, url string) (*amqp.Connection, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	return amqp.DialConfig(url, amqp.Config{Dial: amqp.DefaultDial(3 * time.Second), Heartbeat: 5 * time.Second})
}

func closeConnection(conn *amqp.Connection) error {
	return conn.CloseDeadline(time.Now().Add(time.Second))
}

func OpenPublisher(ctx context.Context, url string) (*Publisher, error) {
	conn, err := dial(ctx, url)
	if err != nil {
		return nil, err
	}
	ch, err := conn.Channel()
	if err != nil {
		closeConnection(conn)
		return nil, err
	}
	for _, exchange := range []string{AttemptExchange, SuccessExchange, FailureExchange, CancelResultExchange} {
		if err := ch.ExchangeDeclare(exchange, "fanout", true, false, false, false, nil); err != nil {
			closeConnection(conn)
			return nil, err
		}
	}
	if err := ch.Confirm(false); err != nil {
		closeConnection(conn)
		return nil, err
	}
	return &Publisher{conn: conn, channel: ch, returns: ch.NotifyReturn(make(chan amqp.Return, 1))}, nil
}

func (p *Publisher) Close() error {
	return closeConnection(p.conn)
}

func (p *Publisher) Publish(ctx context.Context, event payment.Event) error {
	exchange, message, err := encode(event)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(ctx, 4*time.Second)
	defer cancel()
	confirm, err := p.channel.PublishWithDeferredConfirmWithContext(ctx, exchange, "", true, false, message)
	if err != nil {
		return err
	}
	acked, err := confirm.WaitContext(ctx)
	if err != nil {
		return err
	}
	if !acked {
		return errors.New("RabbitMQ negatively confirmed publication")
	}
	// RabbitMQ отправляет mandatory return перед confirm, если не нашёл маршрут.
	select {
	case result, ok := <-p.returns:
		if !ok {
			return errors.New("RabbitMQ publisher channel closed")
		}
		return fmt.Errorf("RabbitMQ mandatory return: %d %s", result.ReplyCode, result.ReplyText)
	default:
		return nil
	}
}
