using System.Text.Json;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;
using Automatos.Poc.Verifier;
using Grpc.Core;

namespace Automatos.Poc.Harness;

// Continuous run submissions. Each acknowledged submission is appended to a
// journal (fsync) that the verifier uses for INV-2 and INV-3. Failed
// submissions are retried with the SAME idempotency key, and a few keys are
// deliberately submitted twice.
public sealed class Workload(Cluster cluster, Random rng, int maxOutstanding = 12)
{
    private readonly List<string> _keys = new();
    private readonly object _gate = new();
    private long _outstanding;
    private long _nextOutstandingCheck;

    public long Submitted { get; private set; }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Clock.NowMs() >= _nextOutstandingCheck)
                {
                    _outstanding = cluster.Count($"status IN ('{RunStatus.Queued}', '{RunStatus.Running}')");
                    _nextOutstandingCheck = Clock.NowMs() + 1000;
                }
                if (_outstanding >= maxOutstanding)
                {
                    await Task.Delay(250, ct);
                    continue;
                }
                string key;
                int priority, flowIndex;
                lock (_gate)
                {
                    var duplicate = _keys.Count > 0 && rng.NextDouble() < 0.05;
                    key = duplicate ? _keys[rng.Next(_keys.Count)] : $"req-{Guid.NewGuid():N}";
                    var p = rng.NextDouble();
                    priority = p < 0.2 ? Priority.High : p < 0.8 ? Priority.Normal : Priority.Low;
                    flowIndex = rng.Next(TestFlows.Names.Count);
                }
                await SubmitAsync(key, TestFlows.Names[flowIndex], priority, ct);
                _outstanding++;
                await Task.Delay(rng.Next(150, 450), ct);
            }
            catch (OperationCanceledException) { return; }
            // gRPC reports a call cancelled through ct as RpcException(Cancelled).
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && ct.IsCancellationRequested) { return; }
        }
    }

    public async Task<string> SubmitAsync(string key, string flow, int priority, CancellationToken ct, long maxWaitMs = 0)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = await cluster.Admin().SubmitRunAsync(
                    new SubmitRunRequest { IdempotencyKey = key, Flow = flow, Priority = priority, MaxWaitMs = maxWaitMs },
                    deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
                Journal(new Submission(key, reply.RunId, reply.Created, Clock.NowMs()));
                lock (_gate) if (reply.Created) _keys.Add(key);
                Submitted++;
                return reply.RunId;
            }
            catch (RpcException ex) when (ex.StatusCode != StatusCode.InvalidArgument && ex.StatusCode != StatusCode.Cancelled)
            {
                // Core down or database unavailable: retry with the same key.
                await Task.Delay(300, ct);
            }
        }
    }

    private void Journal(Submission s)
    {
        lock (_gate)
        {
            using var fs = new FileStream(cluster.JournalPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(s) + "\n"));
            fs.Flush(flushToDisk: true);
        }
    }
}
