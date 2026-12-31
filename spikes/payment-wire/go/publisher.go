package main

import (
	"context"
	"errors"
	"fmt"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

type publisher struct {
	channel *amqp.Channel
	returns <-chan amqp.Return
}

func newPublisher(conn *amqp.Connection) (*publisher, error) {
	ch, err := conn.Channel()
	if err != nil {
		return nil, err
	}
	if err := ch.Confirm(false); err != nil {
		ch.Close()
		return nil, err
	}
	return &publisher{channel: ch, returns: ch.NotifyReturn(make(chan amqp.Return, 1))}, nil
}

// На этом канале одновременно публикуется максимум одно сообщение.
func (p *publisher) send(ctx context.Context, exchange, routing string, msg amqp.Publishing) error {
	ctx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	confirm, err := p.channel.PublishWithDeferredConfirmWithContext(ctx, exchange, routing, true, false, msg)
	if err != nil {
		return err
	}
	acked, err := confirm.WaitContext(ctx)
	if err != nil {
		return err
	}
	if !acked {
		return errors.New("broker negatively confirmed publish")
	}
	// RabbitMQ отправляет mandatory return перед confirm, если не нашёл маршрут.
	select {
	case returned, ok := <-p.returns:
		if !ok {
			return errors.New("publish channel closed")
		}
		return fmt.Errorf("mandatory return: %d %s", returned.ReplyCode, returned.ReplyText)
	default:
		return nil
	}
}
