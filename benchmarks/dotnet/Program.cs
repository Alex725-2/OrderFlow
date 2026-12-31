using System.Diagnostics;
using System.Text.Json;

var fixture = File.ReadAllBytes(args[0]);
var workers = int.Parse(args[1]);
var repeats = int.Parse(args[2]);
var warmup = int.Parse(args[3]);
var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var expected = JsonSerializer.Deserialize<Envelope>(fixture, options)!;

void RoundTrip()
{
    var input = JsonSerializer.Deserialize<Envelope>(fixture, options)!;
    var serialized = JsonSerializer.SerializeToUtf8Bytes(input, options);
    var result = JsonSerializer.Deserialize<Envelope>(serialized, options)!;
    if (result.MessageId != expected.MessageId || result.CorrelationId != expected.CorrelationId ||
        result.SentTime != expected.SentTime || !result.MessageType.SequenceEqual(expected.MessageType) ||
        result.Message != expected.Message)
        throw new InvalidOperationException("Envelope changed during round trip.");
}

var samples = new long[workers * repeats];
using var warmed = new CountdownEvent(workers);
using var start = new ManualResetEventSlim();
var threads = Enumerable.Range(0, workers).Select(worker => new Thread(() =>
{
    for (var i = 0; i < warmup; i++) RoundTrip();
    warmed.Signal();
    start.Wait();
    for (var i = 0; i < repeats; i++)
    {
        var before = Stopwatch.GetTimestamp();
        RoundTrip();
        samples[worker * repeats + i] = Stopwatch.GetTimestamp() - before;
    }
})).ToArray();

foreach (var thread in threads) thread.Start();
warmed.Wait();
var began = Stopwatch.GetTimestamp();
start.Set();
foreach (var thread in threads) thread.Join();
var elapsed = Stopwatch.GetElapsedTime(began).TotalSeconds;
Array.Sort(samples);
double Percentile(double rank) => samples[(int)Math.Ceiling(samples.Length * rank) - 1] *
    (1_000_000d / Stopwatch.Frequency);
Console.WriteLine(JsonSerializer.Serialize(new {
    runtime = Environment.Version.ToString(),
    throughput = samples.Length / elapsed,
    p50Us = Percentile(.50),
    p95Us = Percentile(.95),
    p99Us = Percentile(.99)
}));

sealed record Envelope(string MessageId, string CorrelationId, string[] MessageType, string SentTime, Payment Message);
sealed record Payment(string PaymentId, string OrderId, long AmountMinor, string Currency, string Scenario,
    string OccurredAtUtc, string DeadlineAtUtc);
