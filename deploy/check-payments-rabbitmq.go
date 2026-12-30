// This command exercises the isolated CI broker using the same AMQP library as payments-go.
package main

import (
	"context"
	"errors"
	"fmt"
	"log"
	"os"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

const probe = "orderflow-ci-forbidden"

func main() {
	if err := check(); err != nil {
		log.Fatal(err)
	}
}

func check() error {
	admin, err := amqp.Dial(os.Getenv("ORDERFLOW_CI_ADMIN_AMQP"))
	if err != nil {
		return fmt.Errorf("connect as CI broker administrator: %w", err)
	}
	defer admin.Close()
	setup, err := admin.Channel()
	if err != nil {
		return err
	}
	defer setup.Close()
	if err := setup.ExchangeDeclare(probe, "fanout", false, false, false, false, nil); err != nil {
		return err
	}
	if _, err := setup.QueueDeclare(probe, false, false, false, false, nil); err != nil {
		return err
	}
	if err := setup.QueueBind(probe, "", probe, false, nil); err != nil {
		return err
	}

	restricted, err := amqp.Dial(os.Getenv("ORDERFLOW_CI_RESTRICTED_AMQP"))
	if err != nil {
		return fmt.Errorf("connect as payments service: %w", err)
	}
	defer restricted.Close()

	checks := []struct {
		permission string
		operation  func(*amqp.Channel) error
	}{
		{"configure", func(ch *amqp.Channel) error {
			return ch.ExchangeDeclare(probe, "fanout", false, false, false, false, nil)
		}},
		{"read", func(ch *amqp.Channel) error {
			_, _, err := ch.Get(probe, true)
			return err
		}},
		{"write", publish},
	}
	for _, check := range checks {
		ch, err := restricted.Channel()
		if err != nil {
			return err
		}
		err = check.operation(ch)
		_ = ch.Close()
		var channelError *amqp.Error
		if !errors.As(err, &channelError) || channelError.Code != amqp.AccessRefused {
			return fmt.Errorf("%s on unrelated broker resource: expected ACCESS_REFUSED, got %v", check.permission, err)
		}
		fmt.Printf("%s on unrelated broker resource: ACCESS_REFUSED\n", check.permission)
	}
	return nil
}

func publish(ch *amqp.Channel) error {
	closed := ch.NotifyClose(make(chan *amqp.Error, 1))
	if err := ch.Confirm(false); err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	confirm, err := ch.PublishWithDeferredConfirmWithContext(ctx, probe, "", false, false, amqp.Publishing{Body: []byte("ci")})
	if err != nil {
		return err
	}
	ack, err := confirm.WaitContext(ctx)
	if err != nil || ack {
		return err
	}
	select {
	case channelError, ok := <-closed:
		if !ok {
			return errors.New("channel closed without AMQP error")
		}
		return channelError
	case <-ctx.Done():
		return ctx.Err()
	}
}
