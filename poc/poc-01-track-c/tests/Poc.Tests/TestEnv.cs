using System.Net;
using System.Net.Sockets;
using Automatos.Poc.Common;
using Automatos.Poc.Harness;
using Automatos.Poc.Verifier;
using Npgsql;
using Xunit.Abstractions;

namespace Automatos.Poc.Tests;

// One throw-away installation per test: its own directory, ports and database.
// PostgreSQL cases run only when POC_PG is set to a connection string of a
// server where the user may create databases, e.g.
//   POC_PG="Host=127.0.0.1;Port=55432;Username=postgres"
public sealed class TestEnv : IDisposable
{
    private static readonly Random PortRng = new();
    private readonly ITestOutputHelper _out;
    private readonly string? _pgDatabase;

    public Cluster Cluster { get; }
    public string Dir { get; }

    public static IEnumerable<object[]> Databases()
    {
        yield return ["sqlite"];
        if (Environment.GetEnvironmentVariable("POC_PG") is not null) yield return ["postgres"];
    }

    static TestEnv()
    {
        // Run the core and agent built with the same configuration as the tests.
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        Environment.SetEnvironmentVariable("POC_BUILD_CONFIG", config);
    }

    public TestEnv(string db, ITestOutputHelper output, Func<ClusterOptions, ClusterOptions>? tune = null)
    {
        _out = output;
        Dir = Path.Combine(Path.GetTempPath(), "poc-tests", Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Dir);
        string target;
        if (db == "postgres")
        {
            var admin = Environment.GetEnvironmentVariable("POC_PG")!;
            _pgDatabase = "poc_test_" + Guid.NewGuid().ToString("N")[..10];
            using (var c = new NpgsqlConnection(admin))
            {
                c.Open();
                c.Exec(null, $"CREATE DATABASE {_pgDatabase}");
            }
            target = new NpgsqlConnectionStringBuilder(admin) { Database = _pgDatabase }.ToString();
        }
        else target = Path.Combine(Dir, "platform.db");

        var options = new ClusterOptions
        {
            DbKind = db,
            DbTarget = target,
            WorkDir = Dir,
            CorePort = FreePortBlock(4),
            AgentCount = 2,
            Slots = 4,
            // Faster timings than the campaign so tests stay short.
            HeartbeatMs = 500,
            LostMs = 3000,
            LeaseMs = 2000,
            StepSleepMinMs = 100,
            StepSleepMaxMs = 300,
        };
        Cluster = new Cluster(tune is null ? options : tune(options));
        output.WriteLine($"test env {Dir} db={db} port={Cluster.Options.CorePort}");
    }

    private static int FreePortBlock(int n)
    {
        for (var tries = 0; tries < 200; tries++)
        {
            var basePort = PortRng.Next(20_000, 60_000);
            var listeners = new List<TcpListener>();
            try
            {
                for (var i = 0; i < n; i++)
                {
                    var l = new TcpListener(IPAddress.Loopback, basePort + i);
                    l.Start();
                    listeners.Add(l);
                }
                return basePort;
            }
            catch (SocketException) { }
            finally { listeners.ForEach(l => l.Stop()); }
        }
        throw new InvalidOperationException("no free port block");
    }

    public async Task StartCoreAsync()
    {
        Cluster.StartCore();
        await Cluster.WaitReadyAsync(TimeSpan.FromSeconds(60));
    }

    public Workload Workload() => new(Cluster, new Random(1));

    public async Task<string> SubmitAsync(string key, string flow = "flow-alpha", int priority = Priority.Normal, long maxWaitMs = 0) =>
        await Workload().SubmitAsync(key, flow, priority, CancellationToken.None, maxWaitMs);

    public List<T> Query<T>(string sql, Func<System.Data.Common.DbDataReader, T> map, params (string, object?)[] ps)
    {
        using var c = Cluster.Db.Open();
        return c.Query(null, sql, map, ps);
    }

    public long Scalar(string sql, params (string, object?)[] ps)
    {
        using var c = Cluster.Db.Open();
        return Convert.ToInt64(c.Scalar(null, sql, ps));
    }

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"timed out waiting for: {what}");
    }

    public Task WaitAllFinalAsync(TimeSpan timeout) =>
        WaitUntilAsync(() => Scalar("SELECT COUNT(*) FROM runs WHERE status IN ('queued', 'running')") == 0, timeout, "all runs final");

    public VerifyReport Verify(bool quiesced = true)
    {
        var report = InvariantVerifier.Verify(Cluster.Db, new LedgerReader(Cluster.LedgerDir).Read,
            InvariantVerifier.ReadJournal(Cluster.JournalPath),
            new VerifyOptions { Quiesced = quiesced, MaxAttempts = Cluster.Options.MaxAttempts });
        _out.WriteLine(report.Summary());
        foreach (var (k, v) in report.Stats) _out.WriteLine($"  {k}: {v}");
        foreach (var d in report.Violations.SelectMany(v => v.Value.Select(x => $"{v.Key}: {x}")).Take(20)) _out.WriteLine("  " + d);
        return report;
    }

    // The harness keeps log files open for writing; Windows refuses File.ReadAllText (FileShare.Read) on them.
    public string Logs(string name)
    {
        var path = Path.Combine(Cluster.LogDir, name);
        if (!File.Exists(path)) return "";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(fs).ReadToEnd();
    }

    public void Dispose()
    {
        Cluster.Dispose();
        if (_pgDatabase is not null)
        {
            try
            {
                NpgsqlConnection.ClearAllPools();
                using var c = new NpgsqlConnection(Environment.GetEnvironmentVariable("POC_PG"));
                c.Open();
                c.Exec(null, $"DROP DATABASE IF EXISTS {_pgDatabase} WITH (FORCE)");
            }
            catch { /* best effort */ }
        }
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}
