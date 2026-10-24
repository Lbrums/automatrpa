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
    // Test-only: see ClusterOptions.AgentStartDelayMs.
    public int TestStartDelayMs { get; init; }
    // Test-only: refuse the first N dispatches (ADR-007 rule 9).
    public int TestRefuseFirst { get; init; }
    // O-C1 / DEC-63 (input for ADR-006): run step processes below the agent
    // and the core, so a saturated server still serves heartbeats.
    public string StepPriority { get; init; } = "normal";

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
            TestStartDelayMs = a.Int("test-start-delay-ms", 0),
            TestRefuseFirst = a.Int("test-refuse-first", 0),
            StepPriority = a.Get("step-priority", "normal"),
        };
    }
}

public sealed class Agent
{
    private readonly AgentOptions _o;
    private readonly string _incarnation = Guid.NewGuid().ToString("N")[..12];
    private readonly Outbox _outbox;
    // Attempts this agent owns from the moment their dispatch arrives, before
    // the step process exists (ADR-007 rule 8, DEC-62).
    private readonly ConcurrentDictionary<(string, string, uint), AttemptEntry> _running = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly bool[] _slotsInUse;
    private readonly WindowsJob? _job;
    private IClientStreamWriter<AgentMessage>? _stream;
    // Lease anchor: agent monotonic time (Environment.TickCount64) at which the
    // newest heartbeat acknowledged by the core was SENT.
    private long _leaseAnchor;
    private int _leaseMs = 7000;
    // Highest Dispatch.dispatch_seq processed in the current session.
    private long _lastDispatchSeq;
    private int _testRefusals;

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
        _testRefusals = o.TestRefuseFirst;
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
        _running.Values.Select(e => e.Attempt).Concat(_outbox.Attempts())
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
        Interlocked.Exchange(ref _lastDispatchSeq, 0);
        Interlocked.Exchange(ref _leaseAnchor, helloSentAt);
        _stream = call.RequestStream;
        Log.Info("connected", new { agent = _o.AgentId, session = first.Welcome.SessionId, inFlight = hello.InFlight.Count });

        var hbInterval = (int)first.Welcome.HeartbeatIntervalMs;
        var heartbeat = Task.Run(async () =>
        {
            while (!sessionCts.IsCancellationRequested)
            {
                await Task.Delay(hbInterval, sessionCts.Token);
                // The sequence number is read BEFORE the in-flight list: every
                // dispatch it covers was registered before it was counted.
                var hb = new Heartbeat { SentAtAgentMs = Environment.TickCount64, LastDispatchSeq = (ulong)Interlocked.Read(ref _lastDispatchSeq) };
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
                        await AcceptDispatchAsync(m.Dispatch, call.RequestStream, sessionCts.Token);
                        // Counted only after the attempt is registered (or refused).
                        Interlocked.Exchange(ref _lastDispatchSeq, (long)m.Dispatch.DispatchSeq);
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

    // Runs on the stream reader and must stay fast: it only registers the
    // attempt; the step process starts on another thread.
    private async Task AcceptDispatchAsync(Dispatch d, IClientStreamWriter<AgentMessage> stream, CancellationToken ct)
    {
        if (_running.ContainsKey(Key(d.Attempt))) return;
        // A dispatch delivered late (e.g. held in a TCP buffer during a
        // partition) may already have been reassigned by the core. Starting
        // work is only allowed inside the lease; the core reconciles the
        // refused attempt from the in-flight list.
        if (LeaseAge > _leaseMs)
        {
            Log.Warn("dispatch_refused_lease_expired", new { agent = _o.AgentId, run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt, leaseAgeMs = LeaseAge });
            // Sent before the dispatch is counted in heartbeats (rule 9).
            await WriteAsync(stream, Refusal(d.Attempt, "lease_expired"), ct);
            return;
        }
        if (Interlocked.Decrement(ref _testRefusals) >= 0)
        {
            Log.Warn("dispatch_refused_test", new { agent = _o.AgentId, run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt });
            await WriteAsync(stream, Refusal(d.Attempt, "test"), ct);
            return;
        }
        // A newer attempt of a step this agent still runs means the core gave
        // up on the older one: stop it before the new one starts, so two
        // attempts of the same step never run at once (DEC-62).
        var older = _running.Where(kv => kv.Key.Item1 == d.Attempt.RunId && kv.Key.Item2 == d.Attempt.StepKey && kv.Key.Item3 < d.Attempt.Attempt).ToList();
        foreach (var (k, e) in older)
        {
            if (!_running.TryRemove(k, out _)) continue;
            e.Cancel();
            Log.Warn("attempt_superseded", new { agent = _o.AgentId, run = k.Item1, step = k.Item2, attempt = k.Item3, by = d.Attempt.Attempt });
        }
        var entry = new AttemptEntry(d.Attempt);
        _running[Key(d.Attempt)] = entry;
        _ = Task.Run(() => StartAttemptAsync(d, entry, older.Select(o => o.Value.Exited).ToList()));
    }

    private async Task StartAttemptAsync(Dispatch d, AttemptEntry entry, List<Task> older)
    {
        if (older.Count > 0) await Task.WhenAny(Task.WhenAll(older), Task.Delay(10_000));
        if (_o.TestStartDelayMs > 0) await Task.Delay(_o.TestStartDelayMs);
        // A superseded attempt may still hold its slot for a moment.
        var slot = -1;
        for (var i = 0; i < 50 && slot < 0 && !entry.Cancelled; i++)
        {
            lock (_slotsInUse)
            {
                slot = Array.IndexOf(_slotsInUse, false);
                if (slot >= 0) _slotsInUse[slot] = true;
            }
            if (slot < 0) await Task.Delay(100);
        }
        if (slot < 0 || !entry.TryBeginStart())
        {
            // The core never exceeds the declared slots (CA-008.3); if it did,
            // the attempt is not started and the core reconciles it.
            if (slot >= 0) lock (_slotsInUse) _slotsInUse[slot] = false;
            if (slot < 0 && !entry.Cancelled)
            {
                Log.Error("no_free_slot", new { run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt });
                await RefuseAsync(d.Attempt, "no_free_slot");
            }
            _running.TryRemove(new KeyValuePair<(string, string, uint), AttemptEntry>(Key(d.Attempt), entry));
            entry.MarkExited();
            return;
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
            await RefuseAsync(d.Attempt, "start_failed");
            _running.TryRemove(new KeyValuePair<(string, string, uint), AttemptEntry>(Key(d.Attempt), entry));
            entry.MarkExited();
            return;
        }
        entry.Attach(p);
        Log.Info("attempt_started", new { agent = _o.AgentId, run = d.Attempt.RunId, step = d.Attempt.StepKey, attempt = d.Attempt.Attempt, slot });
        _ = p.Completion.ContinueWith(t => OnFinished(entry, p, t.Result));
    }

    private static AgentMessage Refusal(AttemptRef a, string reason) => new() { Refused = new DispatchRefused { Attempt = a, Reason = reason } };

    // Refusal of a registered attempt: sent while the attempt is still listed
    // in heartbeats, so the core sees the refusal first. Without a session the
    // next Hello reconciles it instead.
    private async Task RefuseAsync(AttemptRef a, string reason)
    {
        if (_stream is not { } s) return;
        try { await WriteAsync(s, Refusal(a, reason), CancellationToken.None); }
        catch { /* stream broken: Hello reconciles */ }
    }

    private void OnFinished(AttemptEntry entry, StepProcess p, StepResult? result)
    {
        // Persist the result before freeing the slot and before sending it.
        var key = new KeyValuePair<(string, string, uint), AttemptEntry>(Key(p.Attempt), entry);
        if (result is not null && _running.TryGetValue(key.Key, out var current) && current == entry) _outbox.Put(result);
        _running.TryRemove(key);
        lock (_slotsInUse) _slotsInUse[p.Slot] = false;
        entry.MarkExited();
        // Outputs are untrusted step data (T-09): logged as size-limited text.
        // Track C load steps report their resource use there.
        var outputs = result?.OutputsJson is { Length: > 0 and <= 4096 } json ? json : null;
        Log.Info("attempt_finished", new { agent = _o.AgentId, run = p.Attempt.RunId, step = p.Attempt.StepKey, attempt = p.Attempt.Attempt, outcome = result?.Outcome.ToString() ?? "no_result", outputs });
        if (result is not null && _stream is { } s)
            _ = WriteAsync(s, new AgentMessage { Result = result }, CancellationToken.None).ContinueWith(_ => { });
    }

    private void CancelAttempt(AttemptRef a, string reason)
    {
        if (_running.TryRemove(Key(a), out var e))
        {
            e.Cancel();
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
            foreach (var (k, e) in _running.ToArray())
            {
                // An attempt whose process has not started yet is refused
                // (ADR-007 rule 9) instead of fenced, so it does not cost an
                // attempt; the refusal leaves before heartbeats stop listing it.
                if (e.TryCancelBeforeStart())
                {
                    await RefuseAsync(e.Attempt, "lease_expired");
                    if (_running.TryRemove(new KeyValuePair<(string, string, uint), AttemptEntry>(k, e)))
                        Log.Warn("dispatch_refused_lease_expired", new { agent = _o.AgentId, run = k.Item1, step = k.Item2, attempt = k.Item3, leaseAgeMs = silent });
                }
                else if (_running.TryRemove(new KeyValuePair<(string, string, uint), AttemptEntry>(k, e)))
                {
                    e.Cancel();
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

// One owned attempt: registered when its dispatch arrives; the process is
// attached once started. A cancel before the process exists stops it as soon
// as it is attached.
internal sealed class AttemptEntry(AttemptRef attempt)
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StepProcess? _process;
    private bool _cancelled;
    private bool _starting;

    public AttemptRef Attempt { get; } = attempt;
    public bool Cancelled { get { lock (_gate) return _cancelled; } }
    // Completes when the attempt holds no process and no slot any more.
    public Task Exited => _exited.Task;

    // Called right before the process starts; false if already cancelled.
    public bool TryBeginStart()
    {
        lock (_gate) { if (_cancelled) return false; _starting = true; return true; }
    }

    // Cancels only if the process was never going to start (rule 9 refusal).
    public bool TryCancelBeforeStart()
    {
        lock (_gate) { if (_starting) return false; _cancelled = true; return true; }
    }

    public void Attach(StepProcess p)
    {
        bool cancel;
        lock (_gate) { _process = p; cancel = _cancelled; }
        if (cancel) p.Cancel();
    }

    public void Cancel()
    {
        StepProcess? p;
        lock (_gate) { _cancelled = true; p = _process; }
        p?.Cancel();
    }

    public void MarkExited() => _exited.TrySetResult();
}

internal static class AgentMessageExtensions
{
    public static AgentMessage Wrap(this Hello h) => new() { Hello = h };
}
