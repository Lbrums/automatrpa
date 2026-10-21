using Automatos.Poc.Common;
using Automatos.Poc.Verifier;

// Stand-alone verifier: reads the database, the step ledgers and the harness
// submission journal and prints the invariant report. Exit code 1 on violation.
var a = new Args(args);
var db = DatabaseFactory.Create(a.Required("db"), a.Required("db-target"));
var ledger = new LedgerReader(a.Required("ledger"));
var journal = InvariantVerifier.ReadJournal(a.Get("journal", ""));
var report = InvariantVerifier.Verify(db, ledger.Read, journal, new VerifyOptions
{
    Quiesced = a.Flag("quiesced"),
    MaxAttempts = a.Int("max-attempts", 5),
});
foreach (var (k, v) in report.Stats) Console.WriteLine($"{k}: {v}");
Console.WriteLine(report.Summary());
foreach (var (inv, list) in report.Violations)
    foreach (var d in list.Take(20)) Console.WriteLine($"  {inv}: {d}");
return report.Ok ? 0 : 1;
