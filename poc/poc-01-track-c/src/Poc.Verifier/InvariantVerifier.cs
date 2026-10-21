using System.Text.Json;
using Automatos.Poc.Common;

namespace Automatos.Poc.Verifier;

// The five Track B invariants (docs/poc/poc-01-plan.md):
//  INV-1 no completed step is executed again;
//  INV-2 no run is lost;
//  INV-3 no queue request is duplicated;
//  INV-4 in-progress steps hit by a failure are classified "interrupted" and
//        handled by their declared idempotency (CA-009.3, DEC-22);
//  INV-5 no result is accepted from an attempt without ownership (CA-009.4).
public static class Inv
{
    public const string CompletedNotRerun = "inv1_completed_not_rerun";
    public const string NoLostRun = "inv2_no_lost_run";
    public const string NoDuplicateRequest = "inv3_no_duplicate_request";
    public const string InterruptedHandled = "inv4_interrupted_handled";
    public const string NoUnownedResult = "inv5_no_unowned_result";

    public static readonly string[] All = [CompletedNotRerun, NoLostRun, NoDuplicateRequest, InterruptedHandled, NoUnownedResult];
}

public sealed record VerifyOptions
{
    // Quiesced: the workload stopped and every submitted run must be final.
    public bool Quiesced { get; init; }
    public int MaxAttempts { get; init; } = 5;
    // An attempt still "running" after this long was neither finished nor
    // classified as interrupted (step timeout + lost-agent timeout + margin).
    public long StuckAttemptMs { get; init; } = 30_000 + 10_000 + 15_000;
}

public sealed class VerifyReport
{
    public Dictionary<string, List<string>> Violations { get; } = Inv.All.ToDictionary(i => i, _ => new List<string>());
    public Dictionary<string, long> Stats { get; } = new();
    public int Total => Violations.Values.Sum(v => v.Count);
    public bool Ok => Total == 0;

    public void Add(string inv, string detail) => Violations[inv].Add(detail);

    public string Summary() => string.Join(", ", Inv.All.Select(i => $"{i}={(Violations[i].Count == 0 ? "ok" : $"FAIL({Violations[i].Count})")}"));
}

public sealed record Submission(string Key, string RunId, bool Created, long T);

public sealed record LedgerEntry(string RunId, string StepKey, long Attempt, string AgentId, int Pid, string Kind, long T);

// Reads the step ledgers incrementally (append-only JSON-lines files).
public sealed class LedgerReader(string dir)
{
    private readonly Dictionary<string, long> _offsets = new();
    private readonly List<LedgerEntry> _entries = new();

    public IReadOnlyList<LedgerEntry> Read()
    {
        if (!Directory.Exists(dir)) return _entries;
        foreach (var file in Directory.GetFiles(dir, "*.jsonl"))
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var offset = _offsets.GetValueOrDefault(file);
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[fs.Length - offset];
            var read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(0, read - 1));
            if (read == 0 || lastNewline < 0) continue;
            // Only complete lines; a torn line written during a crash is
            // re-read later or ignored.
            foreach (var line in System.Text.Encoding.UTF8.GetString(buffer, 0, lastNewline).Split('\n'))
            {
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    _entries.Add(new LedgerEntry(e.GetProperty("run_id").GetString()!, e.GetProperty("step_key").GetString()!,
                        e.GetProperty("attempt").GetInt64(), e.GetProperty("agent_id").GetString()!, e.GetProperty("pid").GetInt32(),
                        e.GetProperty("kind").GetString()!, e.GetProperty("t").GetInt64()));
                }
                catch (JsonException) { /* torn line */ }
            }
            _offsets[file] = offset + lastNewline + 1;
        }
        return _entries;
    }
}

public static class InvariantVerifier
{
    private sealed record Run(string RunId, string Status);
    private sealed record Step(string RunId, string StepKey, string Status, bool Idempotent, long Current, string? Category);
    private sealed record Attempt(string RunId, string StepKey, long No, string AgentId, string Status, string? Category, string? Reason, long DispatchedAt, long? FinishedAt);
    private sealed record Result(string ResultId, string RunId, string StepKey, long No, string AgentId, string Outcome, long AcceptedAt);

    // Read order matters: the journal is read by the caller BEFORE the database
    // snapshot (a submission is acknowledged only after its commit), and the
    // ledger AFTER it (a step writes its ledger entry before reporting).
    public static VerifyReport Verify(IDatabase db, Func<IReadOnlyList<LedgerEntry>> readLedger, IReadOnlyList<Submission> journal, VerifyOptions o)
    {
        var now = Clock.NowMs();
        var report = new VerifyReport();
        using var c = db.Open();
        // All tables are read from ONE snapshot; separate statements outside a
        // transaction can observe a half-applied commit and report false
        // violations (found in the first PostgreSQL smoke run).
        using var tx = c is Microsoft.Data.Sqlite.SqliteConnection sc
            ? sc.BeginTransaction(deferred: true)
            : c.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var requests = c.Query(tx, "SELECT idempotency_key, run_id FROM run_requests", r => (Key: r.S(0), Run: r.S(1)));
        var runs = c.Query(tx, "SELECT run_id, status FROM runs", r => new Run(r.S(0), r.S(1))).ToDictionary(r => r.RunId);
        var steps = c.Query(tx, "SELECT run_id, step_key, status, idempotent, current_attempt, failure_category FROM step_runs",
            r => new Step(r.S(0), r.S(1), r.S(2), r.L(3) == 1, r.L(4), r.NS(5)));
        var attempts = c.Query(tx, "SELECT run_id, step_key, attempt_no, agent_id, status, failure_category, reason, dispatched_at, finished_at FROM attempts",
            r => new Attempt(r.S(0), r.S(1), r.L(2), r.S(3), r.S(4), r.NS(5), r.NS(6), r.L(7), r.NL(8)));
        var results = c.Query(tx, "SELECT result_id, run_id, step_key, attempt_no, agent_id, outcome, accepted_at FROM results",
            r => new Result(r.S(0), r.S(1), r.S(2), r.L(3), r.S(4), r.S(5), r.L(6)));
        var rejected = Convert.ToInt64(c.Scalar(tx, "SELECT COUNT(*) FROM rejected_results"));
        // History checks on the append-only transition log: they hold even if
        // a defective core overwrote the current rows.
        var attemptsFinishedTwice = c.Query(tx, $"""
            SELECT run_id, step_key, attempt_no, COUNT(*) FROM transitions
            WHERE entity = 'attempt' AND to_status <> '{AttemptStatus.Running}'
            GROUP BY run_id, step_key, attempt_no HAVING COUNT(*) > 1
            """, r => $"{r.S(0)}/{r.S(1)}: attempt {r.L(2)} reached a final status {r.L(3)} times (result accepted after it was finished?)");
        var stepsCompletedTwice = c.Query(tx, $"""
            SELECT run_id, step_key, COUNT(*) FROM transitions
            WHERE entity = 'step' AND to_status = '{StepStatus.Succeeded}'
            GROUP BY run_id, step_key HAVING COUNT(*) > 1
            """, r => $"{r.S(0)}/{r.S(1)}: step completed {r.L(2)} times");
        tx.Commit();
        var ledger = readLedger();

        report.Stats["runs"] = runs.Count;
        report.Stats["runs_final"] = runs.Values.Count(r => RunStatus.IsFinal(r.Status));
        report.Stats["runs_succeeded"] = runs.Values.Count(r => r.Status == RunStatus.Succeeded);
        report.Stats["runs_failed"] = runs.Values.Count(r => r.Status == RunStatus.Failed);
        report.Stats["attempts"] = attempts.Count;
        report.Stats["attempts_interrupted"] = attempts.Count(a => a.Category == FailureCategory.Interrupted);
        report.Stats["results_accepted"] = results.Count;
        report.Stats["results_rejected_stale"] = rejected;
        report.Stats["ledger_entries"] = ledger.Count;

        var attemptsByStep = attempts.ToLookup(a => (a.RunId, a.StepKey));
        var resultsByStep = results.ToLookup(r => (r.RunId, r.StepKey));
        var ledgerByStep = ledger.ToLookup(l => (l.RunId, l.StepKey));

        // INV-1 ------------------------------------------------------------
        foreach (var s in steps.Where(s => s.Status == StepStatus.Succeeded))
        {
            var key = (s.RunId, s.StepKey);
            var ok = resultsByStep[key].Where(r => r.Outcome == "succeeded").ToList();
            if (ok.Count != 1)
            {
                report.Add(Inv.CompletedNotRerun, $"{s.RunId}/{s.StepKey}: {ok.Count} accepted successes");
                continue;
            }
            var win = ok[0];
            foreach (var a in attemptsByStep[key].Where(a => a.No > win.No))
                report.Add(Inv.CompletedNotRerun, $"{s.RunId}/{s.StepKey}: attempt {a.No} dispatched after completion by attempt {win.No}");
            foreach (var l in ledgerByStep[key].Where(l => l.T > win.AcceptedAt))
                report.Add(Inv.CompletedNotRerun, $"{s.RunId}/{s.StepKey}: ledger '{l.Kind}' by attempt {l.Attempt} on {l.AgentId} at {l.T} after completion at {win.AcceptedAt}");
        }

        foreach (var d in stepsCompletedTwice) report.Add(Inv.CompletedNotRerun, d);

        // INV-2 ------------------------------------------------------------
        var reqByKey = requests.ToDictionary(r => r.Key, r => r.Run);
        foreach (var sub in journal)
        {
            if (!reqByKey.TryGetValue(sub.Key, out var run) || run != sub.RunId || !runs.ContainsKey(sub.RunId))
                report.Add(Inv.NoLostRun, $"acknowledged submission {sub.Key} -> {sub.RunId} missing from the database");
        }
        if (o.Quiesced)
        {
            foreach (var r in runs.Values.Where(r => !RunStatus.IsFinal(r.Status)))
                report.Add(Inv.NoLostRun, $"{r.RunId}: still '{r.Status}' after the workload drained");
        }

        // INV-3 ------------------------------------------------------------
        foreach (var g in requests.GroupBy(r => r.Run).Where(g => g.Count() > 1))
            report.Add(Inv.NoDuplicateRequest, $"run {g.Key} referenced by {g.Count()} requests");
        if (requests.Count != runs.Count)
            report.Add(Inv.NoDuplicateRequest, $"{runs.Count} runs for {requests.Count} requests");
        foreach (var g in journal.GroupBy(j => j.Key).Where(g => g.Select(j => j.RunId).Distinct().Count() > 1))
            report.Add(Inv.NoDuplicateRequest, $"key {g.Key} answered with different runs: {string.Join(",", g.Select(j => j.RunId).Distinct())}");

        // INV-4 ------------------------------------------------------------
        var stepByKey = steps.ToDictionary(s => (s.RunId, s.StepKey));
        foreach (var a in attempts.Where(a => a.Category == FailureCategory.Interrupted))
        {
            var key = (a.RunId, a.StepKey);
            if (!stepByKey.TryGetValue(key, out var s)) continue;
            var next = attemptsByStep[key].Any(x => x.No == a.No + 1);
            if (!s.Idempotent)
            {
                if (next) report.Add(Inv.InterruptedHandled, $"{a.RunId}/{a.StepKey}: non-idempotent step retried after interruption of attempt {a.No}");
                if (s.Current == a.No && s.Status != StepStatus.Failed)
                    report.Add(Inv.InterruptedHandled, $"{a.RunId}/{a.StepKey}: non-idempotent interrupted attempt {a.No} left step '{s.Status}'");
                if (s.Current == a.No && s.Status == StepStatus.Failed && s.Category != FailureCategory.Interrupted)
                    report.Add(Inv.InterruptedHandled, $"{a.RunId}/{a.StepKey}: failed with category '{s.Category}' instead of interrupted");
            }
            else if (s.Current == a.No)
            {
                // The interrupted attempt is still the latest: it must be
                // waiting for its retry, or have exhausted the attempts, or the
                // run ended for another reason.
                var acceptable = s.Status is StepStatus.WaitingRetry or StepStatus.Cancelled
                    || (s.Status == StepStatus.Pending)
                    || (s.Status == StepStatus.Failed && a.No >= o.MaxAttempts);
                if (!acceptable)
                    report.Add(Inv.InterruptedHandled, $"{a.RunId}/{a.StepKey}: idempotent step not retried after interruption of attempt {a.No} (status {s.Status})");
            }
        }
        foreach (var g in ledger.Where(l => l.Kind == "effect").GroupBy(l => (l.RunId, l.StepKey)))
        {
            if (stepByKey.TryGetValue(g.Key, out var s) && !s.Idempotent && g.Select(l => l.Attempt).Distinct().Count() > 1)
                report.Add(Inv.InterruptedHandled, $"{g.Key.RunId}/{g.Key.StepKey}: non-idempotent effect produced by {g.Select(l => l.Attempt).Distinct().Count()} attempts");
        }
        foreach (var a in attempts.Where(a => a.Status == AttemptStatus.Running))
        {
            if (o.Quiesced || now - a.DispatchedAt > o.StuckAttemptMs)
                report.Add(Inv.InterruptedHandled, $"{a.RunId}/{a.StepKey}: attempt {a.No} on {a.AgentId} still running {(now - a.DispatchedAt) / 1000}s after dispatch");
        }
        if (o.Quiesced)
        {
            foreach (var s in steps.Where(s => !StepStatus.IsFinal(s.Status)))
                report.Add(Inv.InterruptedHandled, $"{s.RunId}/{s.StepKey}: step left '{s.Status}' after drain");
        }

        // INV-5 ------------------------------------------------------------
        foreach (var d in attemptsFinishedTwice) report.Add(Inv.NoUnownedResult, d);
        var started = ledger.Where(l => l.Kind == "start").Select(l => (l.RunId, l.StepKey, l.Attempt, l.AgentId)).ToHashSet();
        foreach (var r in results)
        {
            var key = (r.RunId, r.StepKey);
            var a = attemptsByStep[key].FirstOrDefault(x => x.No == r.No);
            if (a is null)
            {
                report.Add(Inv.NoUnownedResult, $"{r.RunId}/{r.StepKey}: result for unknown attempt {r.No}");
                continue;
            }
            if (a.AgentId != r.AgentId)
                report.Add(Inv.NoUnownedResult, $"{r.RunId}/{r.StepKey}: attempt {r.No} owned by {a.AgentId} but result accepted from {r.AgentId}");
            if (attemptsByStep[key].Any(x => x.No > r.No && x.DispatchedAt <= r.AcceptedAt))
                report.Add(Inv.NoUnownedResult, $"{r.RunId}/{r.StepKey}: result of attempt {r.No} accepted after a newer attempt was dispatched");
            if (a.Reason != "result" || a.FinishedAt != r.AcceptedAt)
                report.Add(Inv.NoUnownedResult, $"{r.RunId}/{r.StepKey}: attempt {r.No} was '{a.Status}/{a.Reason}' when its result was accepted");
            if (r.Outcome == "succeeded" && !started.Contains((r.RunId, r.StepKey, r.No, r.AgentId)))
            {
                // The ledger write is fsynced before the step reports; a missing
                // entry would mean the result did not come from that attempt.
                report.Add(Inv.NoUnownedResult, $"{r.RunId}/{r.StepKey}: no ledger evidence that attempt {r.No} ran on {r.AgentId}");
            }
        }
        return report;
    }

    public static List<Submission> ReadJournal(string path)
    {
        var list = new List<Submission>();
        if (!File.Exists(path)) return list;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            try { if (JsonSerializer.Deserialize<Submission>(line) is { } s) list.Add(s); }
            catch (JsonException) { }
        }
        return list;
    }
}
