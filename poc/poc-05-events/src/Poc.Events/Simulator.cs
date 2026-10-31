using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Poc.Events;

/// <summary>Attempt facts the log stream needs without touching the database on every batch.</summary>
public sealed class AttemptInfo(long id, string folder, string flow)
{
    public long Id { get; } = id;
    public string Folder { get; } = folder;
    public string Flow { get; } = flow;
    public long Tail;          // last stored line number
    public volatile bool Done;
}

/// <summary>
/// Single writer (AP-04) that simulates the RF-023 state machine under the RNF-014 mixed profile:
/// triggers (a burst plus a steady rate), a global limit of concurrent runs, steps with attempts,
/// retries and log lines. Every change is committed to SQLite before its events are published (AP-05).
/// </summary>
public sealed class Simulator(Options o, EventHub hub, ILogger<Simulator> log) : BackgroundService
{
    sealed class Run { public long Id; public required string Flow; public required string Folder; public long Version; public int Steps; public int Next; public bool Failed; }
    sealed class StepRun { public long Id; public required Run Run; public long Version; public int No; public required AttemptInfo Attempt; public long AttemptVersion; public int AttemptNo = 1; public long EndsAtMs; public bool Fails; public double LogCarry; }
    sealed record Flood(long Attempt, int LinesPerSecond, int Seconds, int LongLineChars);

    public static readonly string[] Flows = Enumerable.Range(1, 30).Select(i => $"f{i:00}").ToArray();
    public static string FolderOf(string flow) => int.Parse(flow[1..]) switch { <= 10 => "fin", <= 20 => "ops", _ => "hr" };

    readonly ConcurrentQueue<Action<SqliteConnection>> _commands = new();
    readonly Queue<Run> _queued = new();
    readonly List<StepRun> _running = [];
    readonly HashSet<string> _queueDirty = [];
    readonly Random _rng = new(o.Seed);
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    long _ids;
    int _runningRuns;
    volatile bool _generate = o.Generator;
    public readonly ConcurrentDictionary<long, AttemptInfo> Attempts = new();
    public long Transactions;

    public string ConnectionString => new SqliteConnectionStringBuilder { DataSource = o.Db, Pooling = true }.ToString();

    public bool Generating { get => _generate; set => _generate = value; }
    public int QueuedCount => _queued.Count;

    public void Enqueue(Action<SqliteConnection> command) => _commands.Enqueue(command);

    public SqliteConnection OpenRead()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = o.Db, Mode = SqliteOpenMode.ReadOnly, Pooling = true }.ToString());
        c.Open();
        return c;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();
        foreach (var f in new[] { o.Db, o.Db + "-wal", o.Db + "-shm" }) File.Delete(f);
        using var db = new SqliteConnection(ConnectionString);
        db.Open();
        Exec(db, """
            PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;
            CREATE TABLE runs(id INTEGER PRIMARY KEY, flow TEXT, folder TEXT, state TEXT, version INTEGER, updated_us INTEGER);
            CREATE TABLE step_runs(id INTEGER PRIMARY KEY, run_id INTEGER, no INTEGER, state TEXT, version INTEGER);
            CREATE TABLE attempts(id INTEGER PRIMARY KEY, step_run_id INTEGER, run_id INTEGER, folder TEXT, flow TEXT, state TEXT, version INTEGER);
            CREATE TABLE logs(attempt_id INTEGER, n INTEGER, text TEXT, PRIMARY KEY(attempt_id, n)) WITHOUT ROWID;
            CREATE INDEX runs_state ON runs(state);
            """);

        long nextTriggerMs = 0, nextQueueMs = 0, nextAgentMs = 0, burstLeft = o.Burst, lastTickMs = 0;
        var burstEveryMs = 60_000.0 / Math.Max(1, o.Burst);
        long nextBurstMs = 0;
        var floods = new List<(Flood F, long EndMs, double Carry)>();
        while (!stop.IsCancellationRequested)
        {
            var now = _clock.ElapsedMilliseconds;
            while (_commands.TryDequeue(out var cmd)) cmd(db);
            while (_floodQueue.TryDequeue(out var fl)) floods.Add((fl, now + fl.Seconds * 1000L, 0));

            if (_generate)
            {
                if (burstLeft > 0 && now >= nextBurstMs) { Trigger(db, Flows[_rng.Next(Flows.Length)]); burstLeft--; nextBurstMs = now + (long)burstEveryMs; }
                if (o.TriggersPerMinute > 0 && now >= nextTriggerMs) { Trigger(db, Flows[_rng.Next(Flows.Length)]); nextTriggerMs = now + 60_000 / o.TriggersPerMinute; }
                while (_runningRuns < o.Concurrency && _queued.Count > 0) Dispatch(db, _queued.Dequeue());
            }

            // Step completions and log lines, one transaction per tick for the logs (as the core would batch
            // agent log messages), one transaction per state change.
            var elapsed = Math.Max(1, now - lastTickMs); lastTickMs = now;
            var logs = new List<(AttemptInfo A, string Text)>();
            foreach (var s in _running.ToList())
            {
                s.LogCarry += o.LogLinesPerSecond * elapsed / 1000.0;
                for (; s.LogCarry >= 1; s.LogCarry--) logs.Add((s.Attempt, $"run {s.Run.Id} step {s.No}: processed item {s.Attempt.Tail + logs.Count(l => l.A == s.Attempt) + 1}"));
                if (now >= s.EndsAtMs) { if (logs.Count > 0) { AppendLogs(db, logs); logs.Clear(); } EndStep(db, s, now); }
            }
            for (var i = floods.Count - 1; i >= 0; i--)
            {
                var (f, endMs, carry) = floods[i];
                if (!Attempts.TryGetValue(f.Attempt, out var a)) { floods.RemoveAt(i); continue; }
                carry += f.LinesPerSecond * elapsed / 1000.0;
                for (; carry >= 1; carry--) logs.Add((a, f.LongLineChars > 0 && (a.Tail + logs.Count) % 10 == 0 ? new string('x', f.LongLineChars) : $"flood line {a.Tail + logs.Count(l => l.A == a) + 1}"));
                if (now >= endMs) { floods.RemoveAt(i); if (logs.Count > 0) { AppendLogs(db, logs); logs.Clear(); } FinishAttempt(db, a); }
                else floods[i] = (f, endMs, carry);
            }
            if (logs.Count > 0) AppendLogs(db, logs);

            // Coalesced queue notice (ADR-009, rule "Agregação"): at most one per folder per second.
            if (now >= nextQueueMs && _queueDirty.Count > 0)
            {
                var us = Evt.NowUs();
                hub.Publish(_queueDirty.Select(f => new Evt { Type = "queue.changed", Folder = f, Queued = _queued.Count(r => r.Folder == f), CommittedUs = us }).ToList());
                _queueDirty.Clear(); nextQueueMs = now + 1000;
            }
            if (now >= nextAgentMs)
            {
                hub.Publish([new Evt { Type = "agent.state", State = "online", Queued = _runningRuns, CommittedUs = Evt.NowUs() }]);
                nextAgentMs = now + 30_000;
            }
            await Task.Delay(10, stop).ContinueWith(_ => { });
        }
        log.LogInformation("simulator stopped after {Tx} transactions", Transactions);
    }

    readonly ConcurrentQueue<Flood> _floodQueue = new();

    /// <summary>Creates an attempt outside the generator whose logs are flooded (rate limit test, Q-09.4).</summary>
    public Task<long> StartFlood(string flow, int linesPerSecond, int seconds, int longLineChars)
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(db =>
        {
            var folder = FolderOf(flow);
            var run = new Run { Id = ++_ids, Flow = flow, Folder = folder, Steps = 1 };
            var a = new AttemptInfo(++_ids, folder, flow);
            Commit(db, [("INSERT INTO runs VALUES($1,$2,$3,'running',1,$4)", [run.Id, flow, folder, Evt.NowUs()]),
                        ("INSERT INTO attempts VALUES($1,0,$2,$3,$4,'running',1)", [a.Id, run.Id, folder, flow])],
                   [new Evt { Type = "attempt.state", Folder = folder, Flow = flow, Run = run.Id, Attempt = a.Id, State = "running", Version = 1 }]);
            Attempts[a.Id] = a;
            _floodQueue.Enqueue(new Flood(a.Id, linesPerSecond, seconds, longLineChars));
            tcs.SetResult(a.Id);
        });
        return tcs.Task;
    }

    /// <summary>Writes the given hostile lines to a fresh attempt and finishes it (T-09 injection test).</summary>
    public Task<long> InjectLog(string flow, IReadOnlyList<string> lines)
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(db =>
        {
            var folder = FolderOf(flow);
            var runId = ++_ids;
            var a = new AttemptInfo(++_ids, folder, flow);
            Commit(db, [("INSERT INTO runs VALUES($1,$2,$3,'running',1,$4)", [runId, flow, folder, Evt.NowUs()]),
                        ("INSERT INTO attempts VALUES($1,0,$2,$3,$4,'running',1)", [a.Id, runId, folder, flow])], []);
            Attempts[a.Id] = a;
            AppendLogs(db, lines.Select(l => (a, l)).ToList());
            FinishAttempt(db, a);
            tcs.SetResult(a.Id);
        });
        return tcs.Task;
    }

    public void TriggerBurst(int n) => Enqueue(db => { for (var i = 0; i < n; i++) Trigger(db, Flows[_rng.Next(Flows.Length)]); });

    void Trigger(SqliteConnection db, string flow)
    {
        var r = new Run { Id = ++_ids, Flow = flow, Folder = FolderOf(flow), Version = 1, Steps = _rng.Next(o.StepsMin, o.StepsMax + 1) };
        Commit(db, [("INSERT INTO runs VALUES($1,$2,$3,'queued',1,$4)", [r.Id, r.Flow, r.Folder, Evt.NowUs()])],
               [RunEvt(r, "queued")]);
        _queued.Enqueue(r);
        _queueDirty.Add(r.Folder);
    }

    void Dispatch(SqliteConnection db, Run r)
    {
        _runningRuns++;
        r.Version++;
        Commit(db, [("UPDATE runs SET state='running', version=$2, updated_us=$3 WHERE id=$1", [r.Id, r.Version, Evt.NowUs()])], [RunEvt(r, "running")]);
        _queueDirty.Add(r.Folder);
        StartStep(db, r);
    }

    void StartStep(SqliteConnection db, Run r)
    {
        var s = new StepRun { Id = ++_ids, Run = r, No = ++r.Next, Version = 1, Attempt = new AttemptInfo(++_ids, r.Folder, r.Flow), AttemptVersion = 1 };
        BeginAttempt(db, s, 1);
        _running.Add(s);
        Attempts[s.Attempt.Id] = s.Attempt;
    }

    void BeginAttempt(SqliteConnection db, StepRun s, int no)
    {
        var r = s.Run;
        s.EndsAtMs = _clock.ElapsedMilliseconds + _rng.Next(o.StepMsMin, o.StepMsMax + 1);
        s.Fails = _rng.NextDouble() < o.AttemptFailure;
        var sql = new List<(string, object[])>();
        if (no == 1) sql.Add(("INSERT INTO step_runs VALUES($1,$2,$3,'running',1)", [s.Id, r.Id, s.No]));
        sql.Add(("INSERT INTO attempts VALUES($1,$2,$3,$4,$5,'running',1)", [s.Attempt.Id, s.Id, r.Id, r.Folder, r.Flow]));
        var evts = new List<Evt>();
        if (no == 1) evts.Add(new Evt { Type = "step.state", Folder = r.Folder, Flow = r.Flow, Run = r.Id, Step = s.Id, State = "running", Version = s.Version });
        evts.Add(new Evt { Type = "attempt.state", Folder = r.Folder, Flow = r.Flow, Run = r.Id, Step = s.Id, Attempt = s.Attempt.Id, State = "running", Version = 1 });
        Commit(db, sql, evts);
    }

    void EndStep(SqliteConnection db, StepRun s, long now)
    {
        var r = s.Run;
        var a = s.Attempt;
        s.AttemptVersion++;
        var aState = s.Fails ? "failed" : "succeeded";
        var retry = s.Fails && s.AttemptNo == 1;
        var sql = new List<(string, object[])> { ("UPDATE attempts SET state=$2, version=$3 WHERE id=$1", [a.Id, aState, s.AttemptVersion]) };
        var evts = new List<Evt> { new() { Type = "attempt.state", Folder = r.Folder, Flow = r.Flow, Run = r.Id, Step = s.Id, Attempt = a.Id, State = aState, Version = s.AttemptVersion } };
        a.Done = true;
        if (s.Fails && !retry) r.Failed = true;
        if (!retry)
        {
            s.Version++;
            sql.Add(("UPDATE step_runs SET state=$2, version=$3 WHERE id=$1", [s.Id, aState, s.Version]));
            evts.Add(new Evt { Type = "step.state", Folder = r.Folder, Flow = r.Flow, Run = r.Id, Step = s.Id, State = aState, Version = s.Version });
        }
        Commit(db, sql, evts);
        _running.Remove(s);
        if (retry)
        {
            var next = new StepRun { Id = s.Id, Run = r, No = s.No, Version = s.Version, Attempt = new AttemptInfo(++_ids, r.Folder, r.Flow), AttemptVersion = 1, AttemptNo = 2 };
            BeginAttempt(db, next, 2);
            _running.Add(next);
            Attempts[next.Attempt.Id] = next.Attempt;
            return;
        }
        if (r.Failed || r.Next >= r.Steps)
        {
            r.Version++;
            var st = r.Failed ? "failed" : "succeeded";
            Commit(db, [("UPDATE runs SET state=$2, version=$3, updated_us=$4 WHERE id=$1", [r.Id, st, r.Version, Evt.NowUs()])], [RunEvt(r, st)]);
            _runningRuns--;
            ForgetOldAttempts();
        }
        else StartStep(db, r);
    }

    void ForgetOldAttempts()
    {
        if (Attempts.Count < 20_000) return;
        foreach (var id in Attempts.Where(p => p.Value.Done).Select(p => p.Key).OrderBy(k => k).Take(Attempts.Count - 10_000).ToList())
        Attempts.TryRemove(id, out _);
    }

    void FinishAttempt(SqliteConnection db, AttemptInfo a)
    {
        Commit(db, [("UPDATE attempts SET state='succeeded', version=2 WHERE id=$1", [a.Id])],
               [new Evt { Type = "attempt.state", Folder = a.Folder, Flow = a.Flow, Attempt = a.Id, State = "succeeded", Version = 2 }]);
        a.Done = true;
    }

    void AppendLogs(SqliteConnection db, List<(AttemptInfo A, string Text)> lines)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO logs VALUES($1,$2,$3)";
        var p1 = cmd.CreateParameter(); p1.ParameterName = "$1"; cmd.Parameters.Add(p1);
        var p2 = cmd.CreateParameter(); p2.ParameterName = "$2"; cmd.Parameters.Add(p2);
        var p3 = cmd.CreateParameter(); p3.ParameterName = "$3"; cmd.Parameters.Add(p3);
        var tails = new Dictionary<AttemptInfo, long>();
        foreach (var (a, text) in lines)
        {
            var n = (tails.TryGetValue(a, out var t) ? t : a.Tail) + 1;
            tails[a] = n;
            p1.Value = a.Id; p2.Value = n; p3.Value = text;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        Transactions++;
        // Readers only see a line after it is committed.
        foreach (var (a, n) in tails) Interlocked.Exchange(ref a.Tail, n);
    }

    Evt RunEvt(Run r, string state) => new() { Type = "run.state", Folder = r.Folder, Flow = r.Flow, Run = r.Id, State = state, Version = r.Version };

    void Commit(SqliteConnection db, List<(string Sql, object[] Args)> statements, List<Evt> events)
    {
        using (var tx = db.BeginTransaction())
        {
            foreach (var (sql, args) in statements)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue($"${i + 1}", args[i]);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        Transactions++;
        // Published only after the commit (AP-05); the latency clock starts here.
        var us = Evt.NowUs();
        foreach (var e in events) e.CommittedUs = us;
        hub.Publish(events);
    }

    static void Exec(SqliteConnection db, string sql) { using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
}
