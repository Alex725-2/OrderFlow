package store

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"sync"
	"testing"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/broker"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	amqp "github.com/rabbitmq/amqp091-go"
)

func testID(i int) string { return fmt.Sprintf("00000000-0000-4000-8000-%012x", i) }

func command(id int, scenario string) payment.Command {
	return payment.Command{Kind: payment.KindRequest, MessageID: testID(id + 100),
		PaymentID: testID(id), OrderID: testID(id + 1), CorrelationID: testID(id + 2),
		AmountMinor: 9007199254740993, Currency: "USD", Scenario: scenario,
		OccurredAt: time.Now().UTC().Truncate(time.Microsecond)}
}

func must(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

func wait(t *testing.T, predicate func() bool) {
	t.Helper()
	until := time.Now().Add(20 * time.Second)
	for time.Now().Before(until) {
		if predicate() {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
	t.Fatal("condition timed out")
}

func TestDurability(t *testing.T) {
	dbURL, amqpURL := os.Getenv("ORDERFLOW_TEST_DB"), os.Getenv("ORDERFLOW_TEST_AMQP")
	if dbURL == "" || amqpURL == "" {
		t.Skip("run test-local.py for isolated PostgreSQL and RabbitMQ")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 100*time.Second)
	defer cancel()
	s, err := Open(ctx, dbURL)
	must(t, err)
	defer s.Close()
	conn, err := amqp.Dial(amqpURL)
	must(t, err)
	defer conn.Close()
	ch, err := conn.Channel()
	must(t, err)
	defer ch.Close()
	input, err := ch.QueueDeclare("payments-test-commit-ack", true, false, false, false, nil)
	must(t, err)
	observation, err := ch.QueueDeclare("payments-test-confirm", true, false, false, false, nil)
	must(t, err)
	publish := func(queue string, body []byte) error {
		return ch.PublishWithContext(ctx, "", queue, true, false, amqp.Publishing{Body: body})
	}
	get := func(q string) (d amqp.Delivery) {
		t.Helper()
		t.Logf("waiting for broker delivery on %s", q)
		wait(t, func() bool {
			var ok bool
			var err error
			d, ok, err = ch.Get(q, false)
			must(t, err)
			return ok
		})
		return d
	}
	child := func(stage, queue string, code int) {
		t.Helper()
		cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestBoundaryChild$")
		cmd.Env = append(os.Environ(), "ORDERFLOW_TEST_CHILD="+stage, "ORDERFLOW_TEST_QUEUE="+queue)
		output, err := cmd.CombinedOutput()
		var exit *exec.ExitError
		if !errors.As(err, &exit) || exit.ExitCode() != code {
			t.Fatalf("child %s: %v %s", stage, err, output)
		}
	}

	c := command(1000, "normal")
	body, err := json.Marshal(c)
	must(t, err)
	must(t, publish(input.Name, body))
	child("commit", input.Name, 91)
	t.Log("child exited after commit")
	d := get(input.Name)
	if !d.Redelivered {
		t.Fatal("broker did not redeliver the unacked committed command")
	}
	var retry payment.Command
	must(t, json.Unmarshal(d.Body, &retry))
	must(t, s.Apply(ctx, retry))
	must(t, d.Ack(false))
	reopened, err := Open(ctx, dbURL)
	must(t, err)
	defer reopened.Close()
	done, err := reopened.AdvanceDue(ctx)
	must(t, err)
	if !done {
		t.Fatal("reopened store did not process durable payment")
	}
	child("confirm", observation.Name, 92)
	t.Log("child exited after publisher confirm")
	first := get(observation.Name)
	must(t, first.Ack(false))
	wait(t, func() bool {
		done, err = reopened.Dispatch(ctx, func(ctx context.Context, e payment.Event) error {
			return confirmed(ctx, ch, observation.Name, e.MessageID)
		})
		must(t, err)
		return done
	})
	second := get(observation.Name)
	must(t, second.Ack(false))
	if !done || len(first.Body) == 0 || string(first.Body) != string(second.Body) {
		t.Fatal("retry after publisher confirm did not preserve event identity")
	}
	noMore, err := reopened.Dispatch(ctx, func(context.Context, payment.Event) error {
		return errors.New("already sent event was selected")
	})
	must(t, err)
	if noMore {
		t.Fatal("confirmed and committed event was dispatched again")
	}
	t.Log("real process exit after COMMIT/before ACK and after confirm/before sent_at verified")

	concurrent := command(1600, "normal")
	var wg sync.WaitGroup
	failures := make(chan error, 6)
	for i := 0; i < cap(failures); i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			duplicate := concurrent
			duplicate.MessageID = testID(1200 + i)
			failures <- reopened.Apply(ctx, duplicate)
		}(i)
	}
	wg.Wait()
	close(failures)
	for fail := range failures {
		must(t, fail)
	}
	done, err = reopened.AdvanceDue(ctx)
	must(t, err)
	if !done {
		t.Fatal("concurrently inserted payment was not scheduled")
	}
	concurrentState, err := reopened.Get(ctx, concurrent.PaymentID)
	must(t, err)
	if concurrentState.Attempts != 1 || len(concurrentState.Events) != 1 {
		t.Fatal("concurrent first deliveries created multiple effects")
	}
	p, err := reopened.Get(ctx, c.PaymentID)
	must(t, err)
	if p.Attempts != 1 || len(p.Events) != 1 || p.AmountMinor != c.AmountMinor {
		t.Fatalf("business duplicates changed outcome: %+v", p)
	}
	compensation := c
	compensation.Kind, compensation.Reason, compensation.MessageID = payment.KindCancel, "test_cancel", testID(1300)
	must(t, reopened.Apply(ctx, compensation))
	compensation.MessageID = testID(1301)
	must(t, reopened.Apply(ctx, compensation))
	p, err = reopened.Get(ctx, c.PaymentID)
	must(t, err)
	if p.Compensation != "Reversed" || len(p.Events) != 2 || p.Attempts != 1 {
		t.Fatalf("unexpected compensation: %+v", p)
	}

	before := command(1400, "normal")
	void := before
	void.Kind, void.Reason, void.MessageID = payment.KindCancel, "test_cancel", testID(1550)
	void.AmountMinor, void.Currency, void.Scenario = 0, "", ""
	must(t, reopened.Apply(ctx, void))
	must(t, reopened.Apply(ctx, before))
	conflict := before
	conflict.MessageID, conflict.AmountMinor = testID(1551), before.AmountMinor+1
	if !errors.Is(reopened.Apply(ctx, conflict), payment.ErrConflict) {
		t.Fatal("late request changed the frozen payment amount")
	}
	p, err = reopened.Get(ctx, before.PaymentID)
	must(t, err)
	if p.Compensation != "Voided" || len(p.Events) != 1 || p.Attempts != 0 {
		t.Fatalf("late request escaped void: %+v", p)
	}
	t.Log("concurrent business duplicates, repeated reversal and cancel-before-request verified")

	pgctl, data := os.Getenv("ORDERFLOW_TEST_PG_CTL"), os.Getenv("ORDERFLOW_TEST_PG_DATA")
	controlLog, err := os.Create(filepath.Join(filepath.Dir(data), "controls.log"))
	must(t, err)
	defer controlLog.Close()
	control := func(program string, args ...string) {
		t.Helper()
		// pg_ctl can leave its Windows server child with inherited stdout handles.
		// A file avoids waiting for the server to close an exec output pipe.
		cmd := exec.CommandContext(ctx, program, args...)
		cmd.Stdout, cmd.Stderr = controlLog, controlLog
		if err := cmd.Run(); err != nil {
			t.Fatalf("control %v: %v; see controls.log", args, err)
		}
	}
	for _, exchange := range []string{broker.AttemptExchange, broker.SuccessExchange, broker.FailureExchange, broker.CancelResultExchange} {
		must(t, ch.ExchangeDeclare(exchange, "fanout", true, false, false, false, nil))
		must(t, ch.QueueBind(observation.Name, "", exchange, false, nil))
	}
	log := slog.New(slog.NewTextHandler(io.Discard, nil))
	b := broker.New(amqpURL, reopened, log)
	lifetime, shutdown := context.WithCancel(ctx)
	defer shutdown()
	go b.RunConsumer(lifetime)
	go b.RunPublisher(lifetime)
	wait(t, b.Ready)
	control(pgctl, "-D", data, "-w", "-m", "fast", "stop")
	timeout, stop := context.WithTimeout(ctx, time.Second)
	if reopened.Ping(timeout) == nil {
		t.Fatal("database outage was not observed")
	}
	stop()
	duringDBOutage := command(1700, "normal")
	sendRequest(t, ctx, ch, duringDBOutage)
	wait(t, func() bool { return b.Stats().Restarts > 0 })
	control(pgctl, "-D", data, "-l", filepath.Join(filepath.Dir(data), "postgres.log"), "-w", "start")
	wait(t, func() bool { return reopened.Ping(ctx) == nil })
	wait(t, func() bool {
		outcome, err := reopened.Get(ctx, duringDBOutage.PaymentID)
		return err == nil && outcome.AmountMinor == duringDBOutage.AmountMinor
	})
	p, err = reopened.Get(ctx, c.PaymentID)
	must(t, err)
	if p.Compensation != "Reversed" {
		t.Fatal("persistent result was lost during PostgreSQL outage")
	}

	wait(t, b.Ready)
	rabbitctl := os.Getenv("ORDERFLOW_TEST_RABBIT_CTL")
	control(rabbitctl, "stop_app")
	wait(t, func() bool { return !b.Ready() })
	control(rabbitctl, "start_app")
	wait(t, b.Ready)
	restored, err := amqp.Dial(amqpURL)
	must(t, err)
	defer restored.Close()
	recoveredChannel, err := restored.Channel()
	must(t, err)
	afterRabbitOutage := command(1800, "normal")
	sendRequest(t, ctx, recoveredChannel, afterRabbitOutage)
	wait(t, func() bool {
		outcome, err := reopened.Get(ctx, afterRabbitOutage.PaymentID)
		return err == nil && outcome.AmountMinor == afterRabbitOutage.AmountMinor
	})
	t.Log("commands delivered during PostgreSQL outage and after RabbitMQ recovery were committed")
}

func confirmed(ctx context.Context, ch *amqp.Channel, queue, id string) error {
	if err := ch.Confirm(false); err != nil {
		return err
	}
	returns := ch.NotifyReturn(make(chan amqp.Return, 1))
	pub, err := ch.PublishWithDeferredConfirmWithContext(ctx, "", queue, true, false,
		amqp.Publishing{Body: []byte(id), DeliveryMode: amqp.Persistent})
	if err != nil {
		return err
	}
	ok, err := pub.WaitContext(ctx)
	if err == nil && !ok {
		return errors.New("broker did not confirm")
	}
	if err != nil {
		return err
	}
	select {
	case returned := <-returns:
		return fmt.Errorf("broker returned publish: %d", returned.ReplyCode)
	default:
		return nil
	}
}

func TestBoundaryChild(t *testing.T) {
	stage := os.Getenv("ORDERFLOW_TEST_CHILD")
	if stage == "" {
		t.Skip("subprocess only")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	s, err := Open(ctx, os.Getenv("ORDERFLOW_TEST_DB"))
	must(t, err)
	conn, err := amqp.Dial(os.Getenv("ORDERFLOW_TEST_AMQP"))
	must(t, err)
	ch, err := conn.Channel()
	must(t, err)
	queue := os.Getenv("ORDERFLOW_TEST_QUEUE")
	switch stage {
	case "commit":
		d, ok, err := ch.Get(queue, false)
		must(t, err)
		if !ok {
			t.Fatal("expected command")
		}
		var c payment.Command
		must(t, json.Unmarshal(d.Body, &c))
		must(t, s.Apply(ctx, c))
		os.Exit(91)
	case "confirm":
		_, err := s.Dispatch(ctx, func(ctx context.Context, e payment.Event) error {
			must(t, confirmed(ctx, ch, queue, e.MessageID))
			os.Exit(92)
			return nil
		})
		must(t, err)
	default:
		t.Fatal("unknown child stage " + strconv.Quote(stage))
	}
	t.Fatal("child did not reach requested boundary")
}
