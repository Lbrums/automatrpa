using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Security.Authentication;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace Automatos.Poc.Agent;

public sealed record AgentOptions
{
    public required string AgentId { get; init; }
    public required string CoreUrl { get; init; }
    public required string CertDir { get; init; }
    public required string WorkDir { get; init; }
    public required string LedgerDir { get; init; }
    public required string StepScript { get; init; }
    public string Python { get; init; } = OperatingSystem.IsWindows() ? "python" : "python3";
    public int Slots { get; init; } = 4;
    public uint ProtocolVersion { get; init; } = ProtocolVersions.AgentCore;

    public static AgentOptions FromArgs(Args a)
    {
        var id = a.Required("id");
        return new AgentOptions
        {
            AgentId = id,
            CoreUrl = a.Get("core", "https://localhost:7443"),
            CertDir = a.Required("certs"),
            WorkDir = Path.Combine(a.Required("work"), id),
            LedgerDir = a.Required("ledger"),
            StepScript = a.Required("step-script"),
            Python = a.Get("python") ?? (OperatingSystem.IsWindows() ? "python" : "python3"),
            Slots = a.Int("slots", 4),
            ProtocolVersion = (uint)a.Int("protocol-version", (int)ProtocolVersions.AgentCore),
        };
    }
}

public sealed class Agent
{
    private readonly AgentOptions _o;
    private readonly string _incarnation = Guid.NewGuid().ToString("N")[..12];
    private readonly Outbox _outbox;
    private readonly ConcurrentDictionary<(string, string, uint), StepProcess> _running = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly bool[] _slotsInUse;
    private readonly WindowsJob? _job;
    private IClientStreamWriter<AgentMessage>? _stream;
    // Lease anchor: agent monotonic time (Environment.TickCount64) at which the
    // newest heartbeat acknowledged by the core was SENT.
    private long _leaseAnchor;
    private int _leaseMs = 7000;

    private long LeaseAge => Environment.TickCount64 - Interlocked.Read(ref _leaseAnchor);

    public Agent(AgentOptions o)
    {
        _o = o;
        Directory.CreateDirectory(o.WorkDir);
        Directory.CreateDirectory(Path.Combine(o.WorkDir, "pids"));
        Directory.CreateDirectory(Path.Combine(o.WorkDir, "attempts"));
        Directory.CreateDirectory(o.LedgerDir);
        _slotsInUse = new bool[o.Slots];
        if (OperatingSystem.IsWindows()) _job = new WindowsJob();
        KillLeftovers();
        _outbox = new Outbox(Path.Combine(o.WorkDir, "outbox.jsonl"));
    }

    private static (string, string, uint) Key(AttemptRef a) => (a.RunId, a.StepKey, a.Attempt);

    // Step processes of a previous agent process that survived a forced kill
    // are stopped before anything else (RF-009: avoid duplicate execution).
    private void KillLeftovers()
    {
        foreach (var f in Directory.GetFiles(Path.Combine(_o.WorkDir, "pids")))
        {
            try
            {
                var pid = int.Parse(Path.GetFileName(f));
                var ticks = long.Parse(File.ReadAllText(f));
                using var p = Process.GetProcessById(pid);
                if (p.StartTime.ToUniversalTime().Ticks == ticks)
                {
                    p.Kill(entireProcessTree: true);
                    Log.Warn("killed_leftover_step", new { pid });
                }
            }
            catch { /* process already gone or pid reused */ }
            File.Delete(f);
        }
        foreach (var d in Directory.GetDirectories(Path.Combine(_o.WorkDir, "attempts")))
            try { Directory.Delete(d, true); } catch { /* best effort */ }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Log.Info("agent_starting", new { agent = _o.AgentId, incarnation = _incarnation, pid = Environment.ProcessId, pendingResults = _outbox.Count });
        var ca = TestCertificates.Load(_o.CertDir, TestCertificates.CaFile);
        var cert = TestCertificates.Load(_o.CertDir, TestCertificates.ClientFile(_o.AgentId));
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [cert],
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, c, _, _) =>
                    c is not null && TestCertificates.ValidatesAgainst(new System.Security.Cryptography.X509Certificates.X509Certificate2(c), ca),
            },
            KeepAlivePingDelay = TimeSpan.FromSeconds(2),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(3),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        using var channel = GrpcChannel.ForAddress(_o.CoreUrl, new GrpcChannelOptions { HttpHandler = handler });
        var client = new AgentChannel.AgentChannelClient(channel);

        _ = Task.Run(() => LeaseWatchdog(ct), ct);
        _ = Task.Run(() => ResendLoop(ct), ct);

        while (!ct.IsCancellationRequested)
        {
            try { await SessionAsync(client, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warn("session_ended", new { agent = _o.AgentId, error = ex.GetType().Name + ": " + ex.Message });
            }
            _stream = null;
            await Task.Delay(500, ct).ContinueWith(_ => { });
        }
    }

    private List<AttemptRef> InFlight() =>
        _running.Values.Select(p => p.Attempt).Concat(_outbox.Attempts())
            .DistinctBy(Key).ToList();

    private async Task SessionAsync(AgentChannel.AgentChannelClient client, CancellationToken ct)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var call = client.Connect(cancellationToken: sessionCts.Token);
        var hello = new Hello
        {
            ProtocolVersion = _o.ProtocolVersion,
            AgentId = _o.AgentId,
            Slots = (uint)_o.Slots,
            AgentVersion = "poc-01",
            IncarnationId = _incarnation,
        };
        hello.Capabilities.Add("python");
        hello.InFlight.AddRange(InFlight());
        var helloSentAt = Environment.TickCount64;
        await call.RequestStream.WriteAsync(hello.Wrap(), sessionCts.Token);

        if (!await call.ResponseStream.MoveNext(sessionCts.Token)) throw new IOException("core closed the stream");
        var first = call.ResponseStream.Current;
        if (first.BodyCase == CoreMessage.BodyOneofCase.Reject)
        {
            Log.Warn("rejected_by_core", new { agent = _o.AgentId, reason = first.Reject.Reason });
            await Task.Delay(1000, ct);
            return;
        }
        if (first.BodyCase != CoreMessage.BodyOneofCase.Welcome) throw new IOException("expected Welcome");
        _leaseMs = (int)first.Welcome.LeaseMs;
        Interlocked.Exchange(ref _leaseAnchor, helloSentAt);
        _stream = call.RequestStream;
        Log.Info("connected", new { agent = _o.AgentId, session = first.Welcome.SessionId, inFlight = hello.InFlight.Count });

        var hbInterval = (int)first.Welcome.HeartbeatIntervalMs;
        var heartbeat = Task.Run(async () =>
        {
            while (!sessionCts.IsCancellationRequested)
            {
                await Task.Delay(hbInterval, sessionCts.Token);
                var hb = new Heartbeat { SentAtAgentMs = Environment.TickCount64 };
                hb.InFlight.AddRange(InFlight());
                await WriteAsync(call.RequestStream, new AgentMessage { Heartbeat = hb }, sessionCts.Token);
            }
        }, sessionCts.Token);

        foreach (var r in _outbox.Due(Clock.NowMs(), 0))
            await WriteAsync(call.RequestStream, new AgentMessage { Result = r }, sessionCts.Token);

        try
        {
            while (await call.ResponseStream.MoveNext(sessionCts.Token))
            {
                var m = call.ResponseStream.Current;
                switch (m.BodyCase)
                {
                    case CoreMessage.BodyOneofCase.HeartbeatAck:
                        var echo = m.HeartbeatAck.EchoSentAtAgentMs;
                        if (echo > Interlocked.Read(ref _leaseAnchor)) Interlocked.Exchange(ref _leaseAnchor, echo);
                        break;
                    case CoreMessage.BodyOneofCase.Dispatch:
                        StartAttempt(m.Dispatch);
                        break;
                    case CoreMessage.BodyOneofCase.Cancel:
                        CancelAttempt(m.Cancel.Attempt, m.Cancel.Reason);
                        break;
                    case CoreMessage.BodyOneofCase.Ack:
                        _outbox.Ack(m.Ack.ResultId);
                        Log.Info("result_acked", new { agent = _o.AgentId, result = m.Ack.ResultId, status = m.Ack.Status.ToString() });
                        break;
                }
            }
        }
        finally
        {
            _stream = null;
            sessionCts.Cancel();
            try { await heartbeat; } catch { /* stopped with the session */ }
        }
    }

    private async Task WriteAsync(IClientStreamWriter<AgentMessage> stream, AgentMessage m, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try { await stream.WriteAsync(m, ct); }
        finally { _writeLock.Release(); }
    }

    private void StartAttempt(Dispatch d)
    {
        if (_running.ContainsKey(Key(d.Attempt))) return;
        // A dispatch delivered late (e.g. held in a TCP buffer during a
        // partition) may already have been reassigned by the core. Starting
        // work is only allowed inside the lease; the core reconciles the
        // refused attempt from the in-flight list.
        if (LeaseAge > _leaseMs)
        {
            Log.Warn("dispatch_refused_lease_expired", new { agent = _o.AgentId, run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt, leaseAgeMs = LeaseAge });
            return;
        }
        int slot;
        lock (_slotsInUse)
        {
            slot = Array.IndexOf(_slotsInUse, false);
            if (slot < 0)
            {
                // The core never exceeds the declared slots (CA-008.3); if it
                // did, the attempt is not started and the core reconciles it.
                Log.Error("no_free_slot", new { run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt });
                return;
            }
            _slotsInUse[slot] = true;
        }
        StepProcess p;
        try
        {
            p = new StepProcess(_o, d, slot, _incarnation, proc => { if (OperatingSystem.IsWindows()) _job!.Assign(proc); });
        }
        catch (Exception ex)
        {
            lock (_slotsInUse) _slotsInUse[slot] = false;
            Log.Error("step_start_failed", new { run = d.Attempt.RunId, step = d.Attempt.StepKey, error = ex.Message });
            return;
        }
        _running[Key(d.Attempt)] = p;
        Log.Info("attempt_started", new { agent = _o.AgentId, run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt, slot });
        _ = p.Completion.ContinueWith(t => OnFinished(p, t.Result));
    }

    private void OnFinished(StepProcess p, StepResult? result)
    {
        // Persist the result before freeing the slot and before sending it.
        if (result is not null && _running.ContainsKey(Key(p.Attempt))) _outbox.Put(result);
        _running.TryRemove(Key(p.Attempt), out _);
        lock (_slotsInUse) _slotsInUse[p.Slot] = false;
        // Outputs are untrusted step data (T-09): logged as size-limited text.
        // Track C load steps report their resource use there.
        var outputs = result?.OutputsJson is { Length: > 0 and <= 4096 } json ? json : null;
        Log.Info("attempt_finished", new { agent = _o.AgentId, run = p.Attempt.RunId, step = p.Attempt.StepKey, attempt = p.Attempt.Attempt, outcome = result?.Outcome.ToString() ?? "no_result", outputs });
        if (result is not null && _stream is { } s)
            _ = WriteAsync(s, new AgentMessage { Result = result }, CancellationToken.None).ContinueWith(_ => { });
    }

    private void CancelAttempt(AttemptRef a, string reason)
    {
        if (_running.TryRemove(Key(a), out var p))
        {
            p.Cancel();
            Log.Info("attempt_cancelled", new { agent = _o.AgentId, run = a.RunId, step = a.StepKey, attempt = a.Attempt, reason });
        }
        _outbox.DropAttempt(a);
    }

    // Self-fencing (PoC proposal for ADR-007): without a heartbeat
    // acknowledgement for the lease time, the core will soon declare this agent
    // lost and may re-dispatch its steps, so the agent stops them first.
    private async Task LeaseWatchdog(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(200, ct);
            var silent = LeaseAge;
            if (silent <= _leaseMs || _running.IsEmpty) continue;
            foreach (var (k, p) in _running.ToArray())
            {
                if (_running.TryRemove(k, out _))
                {
                    p.Cancel();
                    Log.Warn("self_fenced", new { agent = _o.AgentId, run = k.Item1, step = k.Item2, attempt = k.Item3, silentMs = silent });
                }
            }
        }
    }

    private async Task ResendLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct);
            if (_stream is not { } s) continue;
            foreach (var r in _outbox.Due(Clock.NowMs(), 3000))
            {
                try { await WriteAsync(s, new AgentMessage { Result = r }, ct); }
                catch { break; }
            }
        }
    }
}

internal static class AgentMessageExtensions
{
    public static AgentMessage Wrap(this Hello h) => new() { Hello = h };
}
