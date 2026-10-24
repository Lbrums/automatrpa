using System.Net.Security;
using System.Security.Authentication;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;
using Grpc.Net.Client;

namespace Automatos.Poc.Harness;

public sealed record ClusterOptions
{
    public required string DbKind { get; init; }
    public required string DbTarget { get; init; }
    public required string WorkDir { get; init; }
    public int CorePort { get; init; } = 7443;
    public int AgentCount { get; init; } = 2;
    public int Slots { get; init; } = 4;
    public bool UseProxy { get; init; } = true;
    public string? Python { get; init; }
    public int HeartbeatMs { get; init; } = 2000;
    public int LostMs { get; init; } = 10000;
    public int LeaseMs { get; init; } = 7000;
    public int GlobalLimit { get; init; } = 6;
    public int FlowLimit { get; init; } = 3;
    public int MaxAttempts { get; init; } = 5;
    public int StepSleepMinMs { get; init; } = 200;
    public int StepSleepMaxMs { get; init; } = 1500;
    public uint AgentProtocolVersion { get; init; } = ProtocolVersions.AgentCore;
    // Host name the agents use to reach the core (certificate SAN). The core
    // listens on 127.0.0.1 only; "localhost" resolves to ::1 first and on
    // Windows Server 2022/2025 a refused loopback connect takes ~2 s, which
    // exhausted the 2 s connect timeout before IPv4 was tried.
    public string CoreHost { get; init; } = "127.0.0.1";
    public bool UnsafeSkipOwnershipCheck { get; init; }
    // Track C: workload inputs and a time limit that fits a browser run.
    public int StepTimeoutMs { get; init; } = 30_000;
    public string SupportUrl { get; init; } = "http://127.0.0.1:8080";
    public string DatasetPath { get; init; } = "";
    // Test-only: delay between a dispatch arriving at the agent and the step
    // process start, to reproduce a saturated server (defect C-5).
    public int AgentStartDelayMs { get; init; }
    // O-C1 / DEC-63: priority class of step processes (normal, belownormal).
    public string StepPriority { get; init; } = "normal";
    // Test-only: the agents refuse their first N dispatches (ADR-007 rule 9).
    public int AgentRefuseFirst { get; init; }
}

// Starts and kills the core and the agents of one test installation.
public sealed class Cluster : IDisposable
{
    private readonly ClusterOptions _o;
    private ManagedProcess? _core;
    private readonly ManagedProcess?[] _agents;
    private readonly TcpProxy?[] _proxies;
    private GrpcChannel? _adminChannel;

    public ClusterOptions Options => _o;
    public IDatabase Db { get; }
    public string CertDir => Path.Combine(_o.WorkDir, "certs");
    public string LedgerDir => Path.Combine(_o.WorkDir, "ledger");
    public string LogDir => Path.Combine(_o.WorkDir, "logs");
    public string JournalPath => Path.Combine(_o.WorkDir, "submissions.jsonl");
    public string AgentId(int i) => $"agent-{i + 1}";
    public int AgentCount => _o.AgentCount;
    public TcpProxy? Proxy(int i) => _proxies[i];

    public Cluster(ClusterOptions o)
    {
        _o = o;
        _agents = new ManagedProcess?[o.AgentCount];
        _proxies = new TcpProxy?[o.AgentCount];
        Directory.CreateDirectory(o.WorkDir);
        Directory.CreateDirectory(LedgerDir);
        if (!File.Exists(Path.Combine(CertDir, TestCertificates.CaFile)))
            TestCertificates.Generate(CertDir, Enumerable.Range(0, o.AgentCount).Select(AgentId).Append("harness"), [o.CoreHost]);
        Db = DatabaseFactory.Create(o.DbKind, o.DbTarget);
        if (o.UseProxy)
            for (var i = 0; i < o.AgentCount; i++) _proxies[i] = new TcpProxy(o.CorePort + 1 + i, o.CorePort);
    }

    public void StartCore()
    {
        _core?.Kill();
        _core = new ManagedProcess(Bins.Dotnet,
        [
            Bins.Dll("Poc.Core"),
            "--db", _o.DbKind, "--db-target", _o.DbTarget, "--listen", $"127.0.0.1:{_o.CorePort}", "--certs", CertDir,
            "--heartbeat-ms", _o.HeartbeatMs.ToString(), "--lost-ms", _o.LostMs.ToString(), "--lease-ms", _o.LeaseMs.ToString(),
            "--global-limit", _o.GlobalLimit.ToString(), "--flow-limit", _o.FlowLimit.ToString(), "--max-attempts", _o.MaxAttempts.ToString(),
            "--step-sleep-min-ms", _o.StepSleepMinMs.ToString(), "--step-sleep-max-ms", _o.StepSleepMaxMs.ToString(),
            "--step-timeout-ms", _o.StepTimeoutMs.ToString(), "--support-url", _o.SupportUrl,
            .. (_o.DatasetPath != "" ? new[] { "--dataset", _o.DatasetPath } : []),
            .. (_o.UnsafeSkipOwnershipCheck ? new[] { "--unsafe-skip-ownership-check" } : []),
        ], Path.Combine(LogDir, "core.log"));
    }

    public void KillCore() => _core?.Kill();
    public int? CorePid => _core?.Pid;
    public int? AgentPid(int i) => _agents[i]?.Pid;
    public bool CoreRunning => _core?.Running == true;

    public void StartAgent(int i)
    {
        _agents[i]?.Kill();
        var port = _o.UseProxy ? _o.CorePort + 1 + i : _o.CorePort;
        var args = new List<string>
        {
            Bins.Dll("Poc.Agent"), "--id", AgentId(i), "--core", $"https://{_o.CoreHost}:{port}", "--certs", CertDir,
            "--work", Path.Combine(_o.WorkDir, "agents"), "--ledger", LedgerDir, "--step-script", Bins.StepScript,
            "--slots", _o.Slots.ToString(), "--protocol-version", _o.AgentProtocolVersion.ToString(),
        };
        if (_o.Python is not null) { args.Add("--python"); args.Add(_o.Python); }
        if (_o.AgentRefuseFirst > 0) { args.Add("--test-refuse-first"); args.Add(_o.AgentRefuseFirst.ToString()); }
        if (_o.StepPriority != "normal") { args.Add("--step-priority"); args.Add(_o.StepPriority); }
        if (_o.AgentStartDelayMs > 0) { args.Add("--test-start-delay-ms"); args.Add(_o.AgentStartDelayMs.ToString()); }
        if (OperatingSystem.IsWindows() && !_o.UseProxy)
        {
            // Firewall mode: one executable per agent so a program-based rule
            // can cut a single agent (the apphost loads Poc.Agent.dll).
            args.RemoveAt(0);
            _agents[i] = new ManagedProcess(AgentExe(i), args, Path.Combine(LogDir, $"{AgentId(i)}.log"));
        }
        else _agents[i] = new ManagedProcess(Bins.Dotnet, args, Path.Combine(LogDir, $"{AgentId(i)}.log"));
    }

    public string AgentExe(int i)
    {
        var dir = Path.GetDirectoryName(Bins.Dll("Poc.Agent"))!;
        var copy = Path.Combine(dir, $"{AgentId(i)}.exe");
        if (!File.Exists(copy)) File.Copy(Path.Combine(dir, "Poc.Agent.exe"), copy);
        return copy;
    }

    public void KillAgent(int i) => _agents[i]?.Kill();
    public bool AgentRunning(int i) => _agents[i]?.Running == true;

    public void StartAll()
    {
        StartCore();
        for (var i = 0; i < _o.AgentCount; i++) StartAgent(i);
    }

    public PocAdmin.PocAdminClient Admin()
    {
        if (_adminChannel is null)
        {
            var ca = TestCertificates.Load(CertDir, TestCertificates.CaFile);
            var cert = TestCertificates.Load(CertDir, TestCertificates.ClientFile("harness"));
            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = [cert],
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, c, _, _) =>
                        c is not null && TestCertificates.ValidatesAgainst(new System.Security.Cryptography.X509Certificates.X509Certificate2(c), ca),
                },
                ConnectTimeout = TimeSpan.FromSeconds(2),
            };
            _adminChannel = GrpcChannel.ForAddress($"https://{_o.CoreHost}:{_o.CorePort}", new GrpcChannelOptions { HttpHandler = handler });
        }
        return new PocAdmin.PocAdminClient(_adminChannel);
    }

    public async Task<StatusReply?> TryStatusAsync()
    {
        try { return await Admin().GetStatusAsync(new StatusRequest(), deadline: DateTime.UtcNow.AddSeconds(1)); }
        catch { return null; }
    }

    public async Task<StatusReply> WaitReadyAsync(TimeSpan timeout, Func<StatusReply, bool>? until = null)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            var s = await TryStatusAsync();
            if (s is { Ready: true } && (until is null || until(s))) return s;
            await Task.Delay(50);
        }
        throw new TimeoutException("core did not become ready");
    }

    public async Task<T> WithDbAsync<T>(Func<IDatabase, T> f, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (true)
        {
            try { return f(Db); }
            catch when (DateTime.UtcNow < end)
            {
                Db.Reset();
                await Task.Delay(250);
            }
        }
    }

    public long Count(string where) =>
        WithDbAsync(db =>
        {
            using var c = db.Open();
            return Convert.ToInt64(c.Scalar(null, $"SELECT COUNT(*) FROM runs WHERE {where}"));
        }, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

    public void Dispose()
    {
        for (var i = 0; i < _agents.Length; i++) _agents[i]?.Dispose();
        _core?.Dispose();
        foreach (var p in _proxies) p?.Dispose();
        _adminChannel?.Dispose();
    }
}
