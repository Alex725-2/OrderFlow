package main

import (
	"encoding/json"
	"math"
	"os"
	"runtime"
	"slices"
	"strconv"
	"sync"
)

type payment struct {
	PaymentID     string `json:"paymentId"`
	OrderID       string `json:"orderId"`
	AmountMinor   int64  `json:"amountMinor"`
	Currency      string `json:"currency"`
	Scenario      string `json:"scenario"`
	OccurredAtUTC string `json:"occurredAtUtc"`
	DeadlineAtUTC string `json:"deadlineAtUtc"`
}

type envelope struct {
	MessageID     string   `json:"messageId"`
	CorrelationID string   `json:"correlationId"`
	MessageType   []string `json:"messageType"`
	SentTime      string   `json:"sentTime"`
	Message       payment  `json:"message"`
}

func decode(data []byte) envelope {
	var result envelope
	if err := json.Unmarshal(data, &result); err != nil {
		panic(err)
	}
	return result
}

func number(argument string) int {
	value, err := strconv.Atoi(argument)
	if err != nil {
		panic(err)
	}
	return value
}

func main() {
	fixture, err := os.ReadFile(os.Args[1])
	if err != nil {
		panic(err)
	}
	workers, repeats, warmup := number(os.Args[2]), number(os.Args[3]), number(os.Args[4])
	expected := decode(fixture)
	roundTrip := func() {
		input := decode(fixture)
		serialized, err := json.Marshal(input)
		if err != nil {
			panic(err)
		}
		result := decode(serialized)
		if result.MessageID != expected.MessageID || result.CorrelationID != expected.CorrelationID ||
			result.SentTime != expected.SentTime || !slices.Equal(result.MessageType, expected.MessageType) ||
			result.Message != expected.Message {
			panic("envelope changed during round trip")
		}
	}

	samples := make([]int64, workers*repeats)
	start := make(chan struct{})
	var warmed, finished sync.WaitGroup
	warmed.Add(workers)
	finished.Add(workers)
	for worker := 0; worker < workers; worker++ {
		go func(worker int) {
			defer finished.Done()
			for i := 0; i < warmup; i++ {
				roundTrip()
			}
			warmed.Done()
			<-start
			for i := 0; i < repeats; i++ {
				before := ticks()
				roundTrip()
				samples[worker*repeats+i] = ticks() - before
			}
		}(worker)
	}
	warmed.Wait()
	began := ticks()
	close(start)
	finished.Wait()
	elapsed := microseconds(ticks()-began) / 1_000_000
	slices.Sort(samples)
	percentile := func(rank float64) float64 {
		return microseconds(samples[int(math.Ceil(float64(len(samples))*rank))-1])
	}
	if err := json.NewEncoder(os.Stdout).Encode(map[string]any{
		"runtime": runtime.Version(), "throughput": float64(len(samples)) / elapsed,
		"p50Us": percentile(.50), "p95Us": percentile(.95), "p99Us": percentile(.99),
	}); err != nil {
		panic(err)
	}
}
