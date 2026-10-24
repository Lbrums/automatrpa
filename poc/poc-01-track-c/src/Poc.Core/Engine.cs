using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;

namespace Automatos.Poc.Core;

// The engine is the core's single writer (AP-04): one thread applies every
// state change in a database transaction and only after COMMIT sends any
// message or reply that depends on it (AP-05, RNF-005).
public sealed class Engine
{
    private abstract record Ev;
    private sealed record HelloEv(AgentSession Session, Hello Hello, TaskCompletionSource<string?> Done) : Ev;
    private sealed record ResultEv(AgentSession Session, StepResult Result) : Ev;
    private sealed record SubmitEv(SubmitRunRequest Request, TaskCompletionSource<SubmitRunReply> Done) : Ev;
    private sealed record CancelEv(string RunId, TaskCompletionSource<CancelRunReply> Done) : Ev;
    private sealed record ClosedEv(AgentSession Session) : Ev;

    private readonly CoreOptions _o;
    private readonly IDatabase _db;
    private readonly BlockingCollection<Ev> _events = new();
    private readonly Dictionary<string, AgentSession> _sessions = new();
    private readonly Dictionary<string, long> _lastSeen = new();
    private readonly List<(AgentSession Session, CoreMessage Message)> _pendingSends = new();
    private DbConnection? _conn;
    private long _nextReconnectAt;
    private Thread? _thread;
    private volatile bool _stopping;

    private long _dispatches;
    private long _accepted;
    private long _firstAcceptedAt;
    private long _readyAt;
    private volatile bool _dbHealthy;
    private int _connectedAgents;

    public long StartedAt { get; } = Clock.NowMs();

    public Engine(CoreOptions options, IDatabase db)
    {
        _o = options;
        _db = db;
    }

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "engine" };
        _thread.Start();
    }

    public void Stop() => _stopping = true;

    public StatusReply Status() => new()
    {
        Ready = Interlocked.Read(ref _readyAt) > 0,
        StartedAtUnixMs = StartedAt,
        ReadyAtUnixMs = Interlocked.Read(ref _readyAt),
        DispatchesSinceStart = Interlocked.Read(ref _dispatches),
        AcceptedResultsSinceStart = Interlocked.Read(ref _accepted),
        FirstAcceptedResultAtUnixMs = Interlocked.Read(ref _firstAcceptedAt),
        ConnectedAgents = Volatile.Read(ref _connectedAgents),
        DatabaseHealthy = _dbHealthy,
        Database = _db.Kind,
    };

    public Task<string?> HelloAsync(AgentSession s, Hello h)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Add(new HelloEv(s, h, tcs));
        return tcs.Task;
    }

    public void OnResult(AgentSession s, StepResult r) => _events.Add(new ResultEv(s, r));
    public void OnClosed(AgentSession s) => _events.Add(new ClosedEv(s));

    public Task<SubmitRunReply> SubmitAsync(SubmitRunRequest r)
    {
        var tcs = new TaskCompletionSource<SubmitRunReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Add(new SubmitEv(r, tcs));
        return tcs.Task;
    }

    public Task<CancelRunReply> CancelAsync(string runId)
    {
        var tcs = new TaskCompletionSource<CancelRunReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Add(new CancelEv(runId, tcs));
        return tcs.Task;
    }

    // ---------------------------------------------------------------- loop

    private void Loop()
    {
        var nextTick = 0L;
        while (!_stopping)
        {
            var wait = (int)Math.Clamp(nextTick - Clock.NowMs(), 0, _o.TickMs);
            if (_events.TryTake(out var ev, wait))
            {
                Run(ev);
                continue;
            }
            if (Clock.NowMs() < nextTick) continue;
            nextTick = Clock.NowMs() + _o.TickMs;
            Run(null);
        }
    }

    private void Run(Ev? ev)
    {
        if (ev is ClosedEv closed)
        {
            OnClosedInternal(closed.Session);
            return;
        }
        var conn = Connection();
        if (conn is null)
        {
            Fail(ev, new InvalidOperationException("database unavailable"));
            return;
        }
        _pendingSends.Clear();
        try
        {
            using (var tx = conn.BeginWrite())
            {
                Apply(conn, tx, ev);
                tx.Commit();
            }
            // Messages and replies leave only after the commit (AP-05).
            foreach (var (s, m) in _pendingSends) s.Send(m);
            Complete(ev);
            if (ev is null && Interlocked.Read(ref _readyAt) == 0)
            {
                Interlocked.Exchange(ref _readyAt, Clock.NowMs());
                Log.Info("core_ready", new { db = _db.Kind, startedAt = StartedAt, readyAt = _readyAt });
            }
        }
        catch (Exception ex)
        {
            Log.Error("engine_failure", new { evt = ev?.GetType().Name ?? "tick", error = ex.Message });
            DropConnection();
            Fail(ev, ex);
        }
        finally
        {
            _pendingSends.Clear();
            _completion = null;
        }
    }

    private Action? _completion;

    private void Complete(Ev? ev) => _completion?.Invoke();

    private static void Fail(Ev? ev, Exception ex)
    {
        switch (ev)
        {
            case HelloEv h: h.Done.TrySetResult("core database unavailable, retry later"); break;
            case SubmitEv s: s.Done.TrySetException(ex); break;
            case CancelEv c: c.Done.TrySetException(ex); break;
            // ResultEv: no acknowledgement is sent; the agent keeps the result
            // in its outbox and delivers it again (CA-009.5).
        }
    }

    private DbConnection? Connection()
    {
        if (_conn is not null) return _conn;
        if (Clock.NowMs() < _nextReconnectAt) return null;
        try
        {
            _conn = _db.Open();
            _dbHealthy = true;
            Log.Info("db_connected", new { db = _db.Kind });
            return _conn;
        }
        catch (Exception ex)
        {
            _nextReconnectAt = Clock.NowMs() + 500;
            _dbHealthy = false;
            Log.Warn("db_connect_failed", new { error = ex.Message });
            _db.Reset();
            return null;
        }
    }

    private void DropConnection()
    {
        try { _conn?.Dispose(); } catch { /* broken connection */ }
        _conn = null;
        _dbHealthy = false;
        _db.Reset();
        _nextReconnectAt = Clock.NowMs() + 200;
    }

    private void Apply(DbConnection c, DbTransaction tx, Ev? ev)
    {
        switch (ev)
        {
            case null: Tick(c, tx); break;
            case HelloEv h: Hello(c, tx, h); break;
            case ResultEv r: Result(c, tx, r); break;
            case SubmitEv s: Submit(c, tx, s); break;
            case CancelEv x: Cancel(c, tx, x); break;
        }
    }

    private void Send(AgentSession? s, CoreMessage m)
    {
        if (s is not null) _pendingSends.Add((s, m));
    }

    private AgentSession? LiveSession(string agentId) =>
        _sessions.TryGetValue(agentId, out var s) && !s.IsClosed ? s : null;

    private void OnClosedInternal(AgentSession s)
    {
        if (_sessions.TryGetValue(s.AgentId, out var cur) && cur == s)
        {
            _sessions.Remove(s.AgentId);
            _lastSeen[s.AgentId] = Math.Max(s.LastHeartbeatMs, _lastSeen.GetValueOrDefault(s.AgentId));
            Volatile.Write(ref _connectedAgents, _sessions.Count);
            Log.Info("agent_disconnected", new { agent = s.AgentId, session = s.SessionId });
        }
    }

    // ---------------------------------------------------------------- submit

    private void Submit(DbConnection c, DbTransaction tx, SubmitEv ev)
    {
        var r = ev.Request;
        var now = Clock.NowMs();
        var existing = c.Scalar(tx, "SELECT run_id FROM run_requests WHERE idempotency_key = @k", ("@k", r.IdempotencyKey)) as string;
        if (existing is not null)
        {
            _completion = () => ev.Done.TrySetResult(new SubmitRunReply { RunId = existing, Created = false });
            return;
        }
        if (!TestFlows.Exists(r.Flow) || string.IsNullOrWhiteSpace(r.IdempotencyKey))
        {
            _completion = () => ev.Done.TrySetException(new ArgumentException("unknown flow or empty idempotency key"));
            return;
        }
        var runId = Guid.NewGuid().ToString("N");
        var seq = Convert.ToInt64(c.Scalar(tx, "SELECT COALESCE(MAX(seq), 0) + 1 FROM runs"));
        var maxWait = r.MaxWaitMs > 0 ? r.MaxWaitMs : _o.DefaultMaxWaitMs;
        c.Exec(tx, "INSERT INTO run_requests (idempotency_key, run_id, received_at) VALUES (@k, @r, @t)",
            ("@k", r.IdempotencyKey), ("@r", runId), ("@t", now));
        c.Exec(tx, """
            INSERT INTO runs (run_id, flow, priority, seq, status, enqueued_at, expires_at)
            VALUES (@r, @f, @p, @s, @st, @t, @e)
            """, ("@r", runId), ("@f", r.Flow), ("@p", (long)Math.Clamp(r.Priority, Priority.Low, Priority.High)),
            ("@s", seq), ("@st", RunStatus.Queued), ("@t", now), ("@e", now + maxWait));
        Transition(c, tx, now, "run", runId, null, null, null, RunStatus.Queued, "submitted");
        _completion = () => ev.Done.TrySetResult(new SubmitRunReply { RunId = runId, Created = true });
    }

    // ---------------------------------------------------------------- cancel

    private void Cancel(DbConnection c, DbTransaction tx, CancelEv ev)
    {
        var now = Clock.NowMs();
        var status = c.Scalar(tx, "SELECT status FROM runs WHERE run_id = @r", ("@r", ev.RunId)) as string;
        var cancelled = false;
        if (status == RunStatus.Queued || status == RunStatus.Running)
        {
            if (status == RunStatus.Running) CancelOpenSteps(c, tx, ev.RunId, now, "run_cancelled");
            SetRunStatus(c, tx, ev.RunId, status, RunStatus.Cancelled, now, "cancelled_by_request");
            cancelled = true;
            status = RunStatus.Cancelled;
        }
        var reply = new CancelRunReply { Cancelled = cancelled, Status = status ?? "unknown" };
        _completion = () => ev.Done.TrySetResult(reply);
    }

    // ---------------------------------------------------------------- hello

    private void Hello(DbConnection c, DbTransaction tx, HelloEv ev)
    {
        var s = ev.Session;
        var h = ev.Hello;
        var now = Clock.NowMs();
        if (h.ProtocolVersion != ProtocolVersions.AgentCore)
        {
            _completion = () => ev.Done.TrySetResult($"incompatible protocol version {h.ProtocolVersion}; core speaks {ProtocolVersions.AgentCore}");
            return;
        }

        c.Exec(tx, """
            INSERT INTO agents (agent_id, session_id, incarnation_id, connected_at) VALUES (@a, @s, @i, @t)
            ON CONFLICT (agent_id) DO UPDATE SET session_id = @s, incarnation_id = @i, connected_at = @t
            """, ("@a", s.AgentId), ("@s", s.SessionId), ("@i", s.IncarnationId), ("@t", now));

        var reported = h.InFlight.Select(AttemptKey.From).ToHashSet();
        var cancels = new List<CoreMessage>();
        foreach (var k in reported)
        {
            if (IsCurrentOwner(c, tx, k, s.AgentId))
            {
                c.Exec(tx, "UPDATE attempts SET session_id = @s WHERE run_id = @r AND step_key = @k AND attempt_no = @a",
                    ("@s", s.SessionId), ("@r", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt));
            }
            else
            {
                // A returning agent must stop attempts that are no longer its own (CA-009.4).
                cancels.Add(new CoreMessage { Cancel = new Cancel { Attempt = k.ToRef(), Reason = "not_current_owner" } });
                Log.Info("cancel_stale_attempt", new { agent = s.AgentId, run = k.RunId, step = k.StepKey, attempt = k.Attempt });
            }
        }

        // Attempts the database assigns to this agent but the agent does not
        // know about were lost with a previous agent process (CA-009.2).
        var mine = RunningAttempts(c, tx).Where(a => a.AgentId == s.AgentId).ToList();
        foreach (var a in mine.Where(a => !reported.Contains(a.Key)))
            Interrupt(c, tx, a.Key, now, "unknown_to_agent_on_hello");

        _completion = () =>
        {
            if (_sessions.TryGetValue(s.AgentId, out var old) && old != s) old.Close();
            _sessions[s.AgentId] = s;
            _lastSeen[s.AgentId] = now;
            s.OnAlive(now, h.InFlight, 0);
            Volatile.Write(ref _connectedAgents, _sessions.Count);
            s.Send(new CoreMessage
            {
                Welcome = new Welcome { SessionId = s.SessionId, HeartbeatIntervalMs = (uint)_o.HeartbeatMs, LeaseMs = (uint)_o.LeaseMs },
            });
            foreach (var m in cancels) s.Send(m);
            Log.Info("agent_connected", new { agent = s.AgentId, session = s.SessionId, incarnation = s.IncarnationId, inFlight = reported.Count, cancelled = cancels.Count });
            ev.Done.TrySetResult(null);
        };
    }

    private static bool IsCurrentOwner(DbConnection c, DbTransaction tx, AttemptKey k, string agentId)
    {
        var rows = c.Query(tx, """
            SELECT a.status, a.agent_id, s.status, s.current_attempt
            FROM attempts a JOIN step_runs s ON s.run_id = a.run_id AND s.step_key = a.step_key
            WHERE a.run_id = @r AND a.step_key = @k AND a.attempt_no = @a
            """, r => (AStatus: r.S(0), Agent: r.S(1), SStatus: r.S(2), Current: r.L(3)),
            ("@r", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt));
        return rows.Count == 1
            && rows[0].AStatus == AttemptStatus.Running
            && rows[0].Agent == agentId
            && rows[0].SStatus == StepStatus.Running
            && rows[0].Current == k.Attempt;
    }

    // ---------------------------------------------------------------- result

    private void Result(DbConnection c, DbTransaction tx, ResultEv ev)
    {
        var s = ev.Session;
        var r = ev.Result;
        var k = AttemptKey.From(r.Attempt);
        var now = Clock.NowMs();

        if (c.Scalar(tx, "SELECT result_id FROM results WHERE result_id = @id", ("@id", r.ResultId)) is not null)
        {
            Ack(s, r.ResultId, AckStatus.AckDuplicate);
            return;
        }
        if (c.Scalar(tx, "SELECT result_id FROM rejected_results WHERE result_id = @id", ("@id", r.ResultId)) is not null)
        {
            Ack(s, r.ResultId, AckStatus.AckStale);
            return;
        }

        // Ownership check (AP-05, CA-009.4): only the current attempt, still
        // running and assigned to this agent, may complete the step.
        if (_o.UnsafeSkipOwnershipCheck)
        {
            // Self-test mode: force the attempt back to running so the result
            // is accepted no matter who owns the step.
            c.Exec(tx, "UPDATE attempts SET status = @r WHERE run_id = @run AND step_key = @k AND attempt_no = @a",
                ("@r", AttemptStatus.Running), ("@run", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt));
            var st = c.Scalar(tx, "SELECT status FROM step_runs WHERE run_id = @run AND step_key = @k", ("@run", k.RunId), ("@k", k.StepKey)) as string;
            if (st is not null && st != StepStatus.Running)
                c.Exec(tx, "UPDATE step_runs SET status = @r, current_attempt = @a WHERE run_id = @run AND step_key = @k",
                    ("@r", StepStatus.Running), ("@a", k.Attempt), ("@run", k.RunId), ("@k", k.StepKey));
        }
        else if (!IsCurrentOwner(c, tx, k, s.AgentId))
        {
            c.Exec(tx, """
                INSERT INTO rejected_results (result_id, run_id, step_key, attempt_no, agent_id, reason, received_at)
                VALUES (@id, @r, @k, @a, @ag, @why, @t)
                """, ("@id", r.ResultId), ("@r", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt), ("@ag", s.AgentId),
                ("@why", "not_current_owner"), ("@t", now));
            Log.Info("result_rejected", new { agent = s.AgentId, run = k.RunId, step = k.StepKey, attempt = k.Attempt });
            Ack(s, r.ResultId, AckStatus.AckStale);
            return;
        }

        var succeeded = r.Outcome == Outcome.Succeeded;
        var category = succeeded ? null : (string.IsNullOrEmpty(r.FailureCategory) ? FailureCategory.Internal : r.FailureCategory);
        c.Exec(tx, """
            INSERT INTO results (result_id, run_id, step_key, attempt_no, agent_id, outcome, failure_category, accepted_at)
            VALUES (@id, @r, @k, @a, @ag, @o, @c, @t)
            """, ("@id", r.ResultId), ("@r", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt), ("@ag", s.AgentId),
            ("@o", succeeded ? "succeeded" : "failed"), ("@c", category), ("@t", now));
        FinishAttempt(c, tx, k, succeeded ? AttemptStatus.Succeeded : AttemptStatus.Failed, category, "result", now);

        if (succeeded)
        {
            SetStepStatus(c, tx, k.RunId, k.StepKey, StepStatus.Running, StepStatus.Succeeded, now, null, "result_accepted", k.Attempt);
        }
        else
        {
            var idempotent = Convert.ToInt64(c.Scalar(tx, "SELECT idempotent FROM step_runs WHERE run_id = @r AND step_key = @k",
                ("@r", k.RunId), ("@k", k.StepKey))) == 1;
            var retryable = category is FailureCategory.Transient or FailureCategory.Timeout;
            if (retryable && CountedAttempts(c, tx, k) < _o.MaxAttempts) ScheduleRetry(c, tx, k, category!, now);
            else SetStepStatus(c, tx, k.RunId, k.StepKey, StepStatus.Running, StepStatus.Failed, now, category, $"result_failed idempotent={idempotent}", k.Attempt);
        }

        Ack(s, r.ResultId, AckStatus.AckAccepted);
        var prev = _completion;
        _completion = () =>
        {
            prev?.Invoke();
            Interlocked.Increment(ref _accepted);
            Interlocked.CompareExchange(ref _firstAcceptedAt, Clock.NowMs(), 0);
        };
    }

    private void Ack(AgentSession s, string resultId, AckStatus status) =>
        Send(s, new CoreMessage { Ack = new ResultAck { ResultId = resultId, Status = status } });

    // ---------------------------------------------------------------- tick

    private void Tick(DbConnection c, DbTransaction tx)
    {
        var now = Clock.NowMs();
        DetectLostAgents(c, tx, now);
        ExpireQueued(c, tx, now);
        PromoteQueued(c, tx, now);
        c.Query(tx, "SELECT run_id, step_key, current_attempt FROM step_runs WHERE status = @w AND retry_at <= @t",
                r => (Run: r.S(0), Step: r.S(1), Attempt: r.L(2)), ("@w", StepStatus.WaitingRetry), ("@t", now))
            .ForEach(x => SetStepStatus(c, tx, x.Run, x.Step, StepStatus.WaitingRetry, StepStatus.Pending, now, null, "retry_due", x.Attempt));
        var steps = LoadActiveSteps(c, tx);
        CompleteRuns(c, tx, steps, now);
        Dispatch(c, tx, steps, now);
    }

    private sealed record RunningAttempt(AttemptKey Key, string AgentId, string SessionId, long DispatchedAt);

    private static List<RunningAttempt> RunningAttempts(DbConnection c, DbTransaction tx) =>
        c.Query(tx, "SELECT run_id, step_key, attempt_no, agent_id, session_id, dispatched_at FROM attempts WHERE status = @s",
            r => new RunningAttempt(new AttemptKey(r.S(0), r.S(1), r.L(2)), r.S(3), r.S(4), r.L(5)), ("@s", AttemptStatus.Running));

    // RF-009 / CA-009.2: attempts of an agent that stopped sending heartbeats
    // for LostMs become "interrupted". After a core restart the clock starts at
    // the core start time, giving agents LostMs to reconnect and reconcile.
    private void DetectLostAgents(DbConnection c, DbTransaction tx, long now)
    {
        foreach (var s in _sessions.Values.ToList())
        {
            if (now - s.LastHeartbeatMs > _o.LostMs)
            {
                Log.Warn("agent_lost", new { agent = s.AgentId, session = s.SessionId, silentMs = now - s.LastHeartbeatMs });
                _lastSeen[s.AgentId] = s.LastHeartbeatMs;
                _sessions.Remove(s.AgentId);
                Volatile.Write(ref _connectedAgents, _sessions.Count);
                var dead = s;
                var prev = _completion;
                _completion = () => { prev?.Invoke(); dead.Close(); };
            }
        }

        var running = RunningAttempts(c, tx);
        foreach (var a in running)
        {
            var s = LiveSession(a.AgentId);
            var lastAlive = Math.Max(StartedAt, s?.LastHeartbeatMs ?? _lastSeen.GetValueOrDefault(a.AgentId));
            if (now - lastAlive > _o.LostMs)
            {
                Interrupt(c, tx, a.Key, now, "agent_lost");
                continue;
            }
            if (s is null || a.SessionId != s.SessionId) continue;
            // ADR-007 rule 8 (DEC-62): an attempt is unknown to the agent only
            // when a report proves the agent had processed its dispatch and
            // still did not list it (it refused it, or the attempt ended
            // without a result). Elapsed time alone proves nothing: under CPU
            // saturation a late heartbeat built before the dispatch arrived
            // made the core interrupt a running attempt (defect C-5).
            // The report is read BEFORE the refusals: a report that no longer
            // lists a refused attempt arrived after its DispatchRefused.
            var report = s.LastReport;
            if (s.TakeRefused(a.Key, out var why)) Refuse(c, tx, a.Key, now, why);
            else if (report.LastDispatchSeq >= s.DispatchSeqOf(a.Key) && !report.InFlight.Contains(a.Key))
                Interrupt(c, tx, a.Key, now, "unknown_to_agent");
        }
        var keys = running.Select(a => a.Key).ToHashSet();
        foreach (var s in _sessions.Values) s.ForgetDispatches(keys);
    }

    private void Interrupt(DbConnection c, DbTransaction tx, AttemptKey k, long now, string reason)
    {
        if (!FinishAttempt(c, tx, k, AttemptStatus.Failed, FailureCategory.Interrupted, reason, now)) return;
        var step = c.Query(tx, "SELECT status, idempotent, current_attempt FROM step_runs WHERE run_id = @r AND step_key = @k",
            r => (Status: r.S(0), Idem: r.L(1) == 1, Current: r.L(2)), ("@r", k.RunId), ("@k", k.StepKey)).Single();
        Log.Warn("attempt_interrupted", new { run = k.RunId, step = k.StepKey, attempt = k.Attempt, reason, idempotent = step.Idem });
        if (step.Status != StepStatus.Running || step.Current != k.Attempt) return;
        // CA-009.3 / DEC-22: idempotent steps are retried, the others fail
        // with category "interrupted".
        if (step.Idem && CountedAttempts(c, tx, k) < _o.MaxAttempts) ScheduleRetry(c, tx, k, FailureCategory.Interrupted, now);
        else SetStepStatus(c, tx, k.RunId, k.StepKey, StepStatus.Running, StepStatus.Failed, now, FailureCategory.Interrupted, reason, k.Attempt);
    }

    // ADR-007 rule 9: the agent never started the attempt, so the step goes
    // back to be dispatched again without counting it (idempotent or not).
    // A short delay keeps an agent with an expired lease from being
    // re-offered the step on every tick.
    private void Refuse(DbConnection c, DbTransaction tx, AttemptKey k, long now, string reason)
    {
        if (!FinishAttempt(c, tx, k, AttemptStatus.Refused, null, reason, now)) return;
        Log.Warn("dispatch_refused", new { run = k.RunId, step = k.StepKey, attempt = k.Attempt, reason });
        var n = c.Exec(tx, """
            UPDATE step_runs SET status = @w, retry_at = @t WHERE run_id = @r AND step_key = @k AND status = @run AND current_attempt = @a
            """, ("@w", StepStatus.WaitingRetry), ("@t", now + 500), ("@r", k.RunId), ("@k", k.StepKey), ("@run", StepStatus.Running), ("@a", k.Attempt));
        if (n == 1) Transition(c, tx, now, "step", k.RunId, k.StepKey, k.Attempt, StepStatus.Running, StepStatus.WaitingRetry, "dispatch_refused");
    }

    // Attempts that count against MaxAttempts: refused dispatches do not.
    private static long CountedAttempts(DbConnection c, DbTransaction tx, AttemptKey k) =>
        Convert.ToInt64(c.Scalar(tx, "SELECT COUNT(*) FROM attempts WHERE run_id = @r AND step_key = @k AND status <> @refused",
            ("@r", k.RunId), ("@k", k.StepKey), ("@refused", AttemptStatus.Refused)));

    private void ScheduleRetry(DbConnection c, DbTransaction tx, AttemptKey k, string category, long now)
    {
        var delay = Math.Min(5000, 500L << (int)Math.Min(4, k.Attempt - 1));
        c.Exec(tx, "UPDATE step_runs SET status = @w, retry_at = @t, failure_category = @c WHERE run_id = @r AND step_key = @k AND status = @run",
            ("@w", StepStatus.WaitingRetry), ("@t", now + delay), ("@c", category), ("@r", k.RunId), ("@k", k.StepKey), ("@run", StepStatus.Running));
        Transition(c, tx, now, "step", k.RunId, k.StepKey, k.Attempt, StepStatus.Running, StepStatus.WaitingRetry, category);
    }

    private static bool FinishAttempt(DbConnection c, DbTransaction tx, AttemptKey k, string status, string? category, string reason, long now)
    {
        var n = c.Exec(tx, """
            UPDATE attempts SET status = @st, failure_category = @c, reason = @why, finished_at = @t
            WHERE run_id = @r AND step_key = @k AND attempt_no = @a AND status = @running
            """, ("@st", status), ("@c", category), ("@why", reason), ("@t", now),
            ("@r", k.RunId), ("@k", k.StepKey), ("@a", k.Attempt), ("@running", AttemptStatus.Running));
        if (n == 1) Transition(c, tx, now, "attempt", k.RunId, k.StepKey, k.Attempt, AttemptStatus.Running, status, category ?? reason);
        return n == 1;
    }

    private void ExpireQueued(DbConnection c, DbTransaction tx, long now)
    {
        foreach (var runId in c.Query(tx, "SELECT run_id FROM runs WHERE status = @q AND expires_at < @t", r => r.S(0),
                     ("@q", RunStatus.Queued), ("@t", now)))
            SetRunStatus(c, tx, runId, RunStatus.Queued, RunStatus.Expired, now, "max_wait_exceeded");
    }

    // RF-008: strict priority (DEC-24), then arrival order; global and per-flow limits.
    private void PromoteQueued(DbConnection c, DbTransaction tx, long now)
    {
        var running = c.Query(tx, "SELECT flow, COUNT(*) FROM runs WHERE status = @s GROUP BY flow",
            r => (Flow: r.S(0), N: r.L(1)), ("@s", RunStatus.Running)).ToDictionary(x => x.Flow, x => x.N);
        var total = running.Values.Sum();
        if (total >= _o.GlobalLimit) return;
        var queued = c.Query(tx, "SELECT run_id, flow FROM runs WHERE status = @s ORDER BY priority DESC, seq ASC LIMIT 500",
            r => (Run: r.S(0), Flow: r.S(1)), ("@s", RunStatus.Queued));
        foreach (var q in queued)
        {
            if (total >= _o.GlobalLimit) break;
            if (running.GetValueOrDefault(q.Flow) >= _o.FlowLimit) continue;
            var flow = TestFlows.Get(q.Flow);
            for (var i = 0; i < flow.Steps.Count; i++)
            {
                var st = flow.Steps[i];
                c.Exec(tx, """
                    INSERT INTO step_runs (run_id, step_key, ordinal, status, idempotent, current_attempt)
                    VALUES (@r, @k, @o, @s, @i, 0)
                    """, ("@r", q.Run), ("@k", st.Key), ("@o", (long)i), ("@s", StepStatus.Pending), ("@i", st.Idempotent ? 1L : 0L));
                Transition(c, tx, now, "step", q.Run, st.Key, null, null, StepStatus.Pending, "planned");
            }
            c.Exec(tx, "UPDATE runs SET started_at = @t WHERE run_id = @r", ("@t", now), ("@r", q.Run));
            SetRunStatus(c, tx, q.Run, RunStatus.Queued, RunStatus.Running, now, "dispatched");
            running[q.Flow] = running.GetValueOrDefault(q.Flow) + 1;
            total++;
        }
    }

    private sealed record ActiveStep(string RunId, string StepKey, long Ordinal, string Status, long CurrentAttempt, string Flow, long Priority, long Seq);

    private static List<ActiveStep> LoadActiveSteps(DbConnection c, DbTransaction tx) =>
        c.Query(tx, """
            SELECT s.run_id, s.step_key, s.ordinal, s.status, s.current_attempt, r.flow, r.priority, r.seq
            FROM step_runs s JOIN runs r ON r.run_id = s.run_id
            WHERE r.status = @running
            """, r => new ActiveStep(r.S(0), r.S(1), r.L(2), r.S(3), r.L(4), r.S(5), r.L(6), r.L(7)), ("@running", RunStatus.Running));

    private void CompleteRuns(DbConnection c, DbTransaction tx, List<ActiveStep> steps, long now)
    {
        foreach (var run in steps.GroupBy(s => s.RunId).ToList())
        {
            if (run.Any(s => s.Status == StepStatus.Failed))
            {
                // Default error policy of the test flow: an unhandled step
                // failure fails the run and cancels the remaining steps (RF-003).
                CancelOpenSteps(c, tx, run.Key, now, "sibling_failed");
                SetRunStatus(c, tx, run.Key, RunStatus.Running, RunStatus.Failed, now, "step_failed");
                steps.RemoveAll(s => s.RunId == run.Key);
            }
            else if (run.All(s => s.Status == StepStatus.Succeeded))
            {
                SetRunStatus(c, tx, run.Key, RunStatus.Running, RunStatus.Succeeded, now, "all_steps_succeeded");
                steps.RemoveAll(s => s.RunId == run.Key);
            }
        }
    }

    private void CancelOpenSteps(DbConnection c, DbTransaction tx, string runId, long now, string reason)
    {
        var open = c.Query(tx, "SELECT step_key, status, current_attempt FROM step_runs WHERE run_id = @r",
            r => (Step: r.S(0), Status: r.S(1), Attempt: r.L(2)), ("@r", runId)).Where(s => !StepStatus.IsFinal(s.Status));
        foreach (var s in open)
        {
            if (s.Status == StepStatus.Running)
            {
                var k = new AttemptKey(runId, s.Step, s.Attempt);
                var agent = c.Scalar(tx, "SELECT agent_id FROM attempts WHERE run_id = @r AND step_key = @k AND attempt_no = @a",
                    ("@r", runId), ("@k", s.Step), ("@a", s.Attempt)) as string;
                if (FinishAttempt(c, tx, k, AttemptStatus.Cancelled, null, reason, now) && agent is not null)
                    Send(LiveSession(agent), new CoreMessage { Cancel = new Cancel { Attempt = k.ToRef(), Reason = reason } });
            }
            SetStepStatus(c, tx, runId, s.Step, s.Status, StepStatus.Cancelled, now, null, reason, s.Attempt);
        }
    }

    private void Dispatch(DbConnection c, DbTransaction tx, List<ActiveStep> steps, long now)
    {
        var ready = new List<ActiveStep>();
        foreach (var run in steps.GroupBy(s => s.RunId))
        {
            var byKey = run.ToDictionary(s => s.StepKey);
            var flow = TestFlows.Get(run.First().Flow);
            foreach (var s in run.Where(s => s.Status == StepStatus.Pending))
                if (flow.Step(s.StepKey).DependsOn.All(d => byKey[d].Status == StepStatus.Succeeded))
                    ready.Add(s);
        }
        if (ready.Count == 0) return;

        var used = c.Query(tx, "SELECT agent_id, COUNT(*) FROM attempts WHERE status = @s GROUP BY agent_id",
            r => (Agent: r.S(0), N: r.L(1)), ("@s", AttemptStatus.Running)).ToDictionary(x => x.Agent, x => x.N);
        // Only agents with a fresh heartbeat receive work; slots are never
        // exceeded (CA-008.3).
        var agents = _sessions.Values
            .Where(s => !s.IsClosed && now - s.LastHeartbeatMs <= 2L * _o.HeartbeatMs + 1000)
            .Select(s => new { Session = s, Free = s.Slots - used.GetValueOrDefault(s.AgentId) })
            .Where(a => a.Free > 0)
            .ToDictionary(a => a.Session, a => a.Free);

        foreach (var s in ready.OrderByDescending(s => s.Priority).ThenBy(s => s.Seq).ThenBy(s => s.Ordinal))
        {
            var target = agents.Where(a => a.Value > 0).OrderByDescending(a => a.Value).ThenBy(a => a.Key.AgentId).Select(a => a.Key).FirstOrDefault();
            if (target is null) break;
            var attempt = s.CurrentAttempt + 1;
            // The ownership token (attempt number) is persisted before the
            // dispatch leaves the core (AP-05, CA-009.4).
            var n = c.Exec(tx, """
                UPDATE step_runs SET status = @running, current_attempt = @a, retry_at = NULL
                WHERE run_id = @r AND step_key = @k AND status = @pending AND current_attempt = @prev
                """, ("@running", StepStatus.Running), ("@a", attempt), ("@r", s.RunId), ("@k", s.StepKey),
                ("@pending", StepStatus.Pending), ("@prev", s.CurrentAttempt));
            if (n != 1) continue;
            c.Exec(tx, """
                INSERT INTO attempts (run_id, step_key, attempt_no, agent_id, session_id, status, dispatched_at)
                VALUES (@r, @k, @a, @ag, @s, @st, @t)
                """, ("@r", s.RunId), ("@k", s.StepKey), ("@a", attempt), ("@ag", target.AgentId), ("@s", target.SessionId),
                ("@st", AttemptStatus.Running), ("@t", now));
            Transition(c, tx, now, "step", s.RunId, s.StepKey, attempt, StepStatus.Pending, StepStatus.Running, $"dispatched:{target.AgentId}");
            Transition(c, tx, now, "attempt", s.RunId, s.StepKey, attempt, null, AttemptStatus.Running, target.AgentId);
            agents[target]--;

            var def = TestFlows.Get(s.Flow).Step(s.StepKey);
            var input = def.StepType switch
            {
                "browser" => JsonSerializer.Serialize(new { base_url = _o.SupportUrl, pages = 10 }),
                "api" => JsonSerializer.Serialize(new { base_url = _o.SupportUrl, calls = 50 }),
                "data" => JsonSerializer.Serialize(new { dataset = _o.DatasetPath }),
                _ => JsonSerializer.Serialize(new { sleep_ms = TestFlows.StepSleepMs(s.RunId, s.StepKey, _o.StepSleepMinMs, _o.StepSleepMaxMs) }),
            };
            Send(target, new CoreMessage
            {
                Dispatch = new Protocol.V1.Dispatch
                {
                    Attempt = new AttemptKey(s.RunId, s.StepKey, attempt).ToRef(),
                    StepType = def.StepType,
                    InputJson = input,
                    Idempotent = def.Idempotent,
                    TimeoutMs = (uint)_o.StepTimeoutMs,
                    DispatchSeq = target.NextDispatchSeq(new AttemptKey(s.RunId, s.StepKey, attempt)),
                },
            });
            var prev = _completion;
            _completion = () => { prev?.Invoke(); Interlocked.Increment(ref _dispatches); };
        }
    }

    // ---------------------------------------------------------------- state helpers

    private static void SetRunStatus(DbConnection c, DbTransaction tx, string runId, string from, string to, long now, string reason)
    {
        var final = RunStatus.IsFinal(to);
        var n = c.Exec(tx, $"UPDATE runs SET status = @to{(final ? ", finished_at = @t" : "")}, failure = @why WHERE run_id = @r AND status = @from",
            ("@to", to), ("@t", now), ("@why", final && to != RunStatus.Succeeded ? reason : null), ("@r", runId), ("@from", from));
        if (n != 1) throw new InvalidOperationException($"run {runId}: invalid transition {from} -> {to}");
        Transition(c, tx, now, "run", runId, null, null, from, to, reason);
        Log.Info("run_transition", new { run = runId, from, to, reason });
    }

    private static void SetStepStatus(DbConnection c, DbTransaction tx, string runId, string step, string from, string to, long now,
        string? category, string reason, long attempt)
    {
        var final = StepStatus.IsFinal(to);
        var n = c.Exec(tx, $"""
            UPDATE step_runs SET status = @to{(category is not null ? ", failure_category = @c" : "")}{(final ? ", finished_at = @t" : "")}
            WHERE run_id = @r AND step_key = @k AND status = @from
            """, ("@to", to), ("@c", category), ("@t", now), ("@r", runId), ("@k", step), ("@from", from));
        if (n != 1) throw new InvalidOperationException($"step {runId}/{step}: invalid transition {from} -> {to}");
        Transition(c, tx, now, "step", runId, step, attempt, from, to, category ?? reason);
    }

    private static void Transition(DbConnection c, DbTransaction tx, long now, string entity, string runId, string? step, long? attempt,
        string? from, string to, string? reason) =>
        c.Exec(tx, """
            INSERT INTO transitions (at, entity, run_id, step_key, attempt_no, from_status, to_status, reason)
            VALUES (@t, @e, @r, @k, @a, @f, @to, @why)
            """, ("@t", now), ("@e", entity), ("@r", runId), ("@k", step), ("@a", attempt), ("@f", from), ("@to", to), ("@why", reason));
}
