package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"log"
	"os"
	"os/signal"
	"strings"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

const (
	requestExchange = "orderflow-spike-request-v1"
	resultExchange  = "orderflow-spike-result-v1"
	commandQueue    = "orderflow-spike-go"
	quarantineQueue = "orderflow-spike-invalid"
)

func main() {
	injectInvalid := flag.Bool("inject-invalid", false, "Send invalid JSON to the isolated command queue")
	probeReturn := flag.Bool("probe-return", false, "Assert mandatory return for a missing queue")
	flag.Parse()
	url := os.Getenv("OF_SPIKE_AMQP_URL")
	uri, err := amqp.ParseURI(url)
	if url == "" || err != nil || uri.Scheme != "amqp" ||
		(uri.Host != "127.0.0.1" && uri.Host != "localhost") || uri.Vhost != "orderflow_spike" {
		log.Fatal("OF_SPIKE_AMQP_URL must use loopback and the orderflow_spike vhost")
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	if *probeReturn {
		if err := probeUnroutable(ctx, url); err != nil {
			log.Fatal(err)
		}
		return
	}
	if *injectInvalid {
		if err := inject(ctx, url); err != nil {
			log.Fatal(err)
		}
		return
	}

	state := &payments{byPayment: make(map[string]receipt), byMessage: make(map[string]string)}
	for {
		err := consume(ctx, url, state)
		if ctx.Err() != nil {
			return
		}
		log.Printf("broker unavailable or disconnected: %T; retrying", err)
		select {
		case <-ctx.Done():
			return
		case <-time.After(time.Second):
		}
	}
}

func dial(url string) (*amqp.Connection, error) {
	return amqp.DialConfig(url, amqp.Config{
		Dial: amqp.DefaultDial(3 * time.Second), Heartbeat: 5 * time.Second,
	})
}

func consume(ctx context.Context, url string, state *payments) error {
	conn, err := dial(url)
	if err != nil {
		return err
	}
	defer conn.Close()
	input, err := conn.Channel()
	if err != nil {
		return err
	}
	defer input.Close()
	pub, err := newPublisher(conn)
	if err != nil {
		return err
	}
	defer pub.channel.Close()

	for _, exchange := range []string{requestExchange, resultExchange} {
		if err := input.ExchangeDeclare(exchange, "fanout", true, false, false, false, nil); err != nil {
			return err
		}
	}
	for _, q := range []string{commandQueue, quarantineQueue} {
		if _, err := input.QueueDeclare(q, true, false, false, false, nil); err != nil {
			return err
		}
	}
	if err := input.QueueBind(commandQueue, "", requestExchange, false, nil); err != nil {
		return err
	}
	if err := input.Qos(1, 0, false); err != nil {
		return err
	}
	deliveries, err := input.Consume(commandQueue, "", false, false, false, false, nil)
	if err != nil {
		return err
	}
	log.Println("ready: command consumer and confirms enabled")
	for {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case delivery, ok := <-deliveries:
			if !ok {
				return errors.New("delivery channel closed")
			}
			if err := handle(ctx, delivery, pub, state); err != nil {
				return err
			}
		}
	}
}

func handle(ctx context.Context, d amqp.Delivery, pub *publisher, state *payments) error {
	incoming, err := parseRequest(d.Body)
	if err != nil || d.ContentType != contentType || d.Headers[headerKey] != headerValue ||
		d.MessageId != incoming.MessageID || d.CorrelationId != incoming.CorrelationID ||
		d.Exchange != requestExchange || d.RoutingKey != "" {
		log.Printf("invalid command: content_type=%q envelope_valid=%t transport_header=%t", d.ContentType, err == nil, d.Headers[headerKey] == headerValue)
		return quarantine(ctx, d, pub)
	}
	log.Printf("received request=%s correlation=%s payment=%s order=%s amount_minor=%d utc=%s envelope=%s transport_message_id=%q transport_correlation_id=%q header=%s exchange=%s routing=%q redelivered=%t",
		incoming.MessageID, incoming.CorrelationID, incoming.Message.PaymentID, incoming.Message.OrderID,
		incoming.Message.Amount, incoming.Message.Timestamp.Format(time.RFC3339Nano), requestURN, d.MessageId,
		d.CorrelationId, headerValue, d.Exchange, d.RoutingKey, d.Redelivered)
	if incoming.Message.Scenario == "redelivery" && !d.Redelivered {
		log.Printf("nack requeue=true: %s", incoming.MessageID)
		return d.Nack(false, true)
	}
	response, duplicate, err := state.apply(incoming)
	if err != nil {
		log.Printf("conflicting duplicate: %s", incoming.MessageID)
		return quarantine(ctx, d, pub)
	}
	body, err := json.Marshal(response)
	if err != nil {
		return err
	}
	err = pub.send(ctx, resultExchange, "", amqp.Publishing{
		ContentType: contentType, DeliveryMode: amqp.Persistent,
		MessageId: response.MessageID, CorrelationId: response.CorrelationID,
		Headers: amqp.Table{headerKey: headerValue}, Body: body,
	})
	if err != nil {
		return fmt.Errorf("result publish: %w", err)
	}
	if err := d.Ack(false); err != nil {
		return err
	}
	log.Printf("confirm=ack request_ack=true duplicate=%t result=%s correlation=%s",
		duplicate, response.MessageID, response.CorrelationID)
	return nil
}

func quarantine(ctx context.Context, d amqp.Delivery, pub *publisher) error {
	if err := pub.send(ctx, "", quarantineQueue, amqp.Publishing{
		ContentType: d.ContentType, DeliveryMode: amqp.Persistent, Body: d.Body,
	}); err != nil {
		return err
	}
	log.Println("quarantine confirm=ack; nack requeue=false")
	return d.Nack(false, false)
}

func inject(ctx context.Context, url string) error {
	conn, err := dial(url)
	if err != nil {
		return err
	}
	defer conn.Close()
	pub, err := newPublisher(conn)
	if err != nil {
		return err
	}
	defer pub.channel.Close()
	return pub.send(ctx, requestExchange, "", amqp.Publishing{
		ContentType: contentType, Headers: amqp.Table{headerKey: headerValue},
		DeliveryMode: amqp.Persistent, Body: []byte("{invalid"),
	})
}

func probeUnroutable(ctx context.Context, url string) error {
	conn, err := dial(url)
	if err != nil {
		return err
	}
	defer conn.Close()
	pub, err := newPublisher(conn)
	if err != nil {
		return err
	}
	defer pub.channel.Close()
	err = pub.send(ctx, "", "missing-"+newUUID(), amqp.Publishing{Body: []byte("probe")})
	if err == nil || !strings.Contains(err.Error(), "mandatory return: 312") {
		return fmt.Errorf("expected NO_ROUTE mandatory return, got %v", err)
	}
	log.Println("mandatory return: 312 NO_ROUTE observed")
	return nil
}
