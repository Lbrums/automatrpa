// PoC-05 bench: starts the host, runs the ADR-009 validation scenarios and writes one JSON result per
// scenario. The verdict of each case comes from what the clients observed, not from the host's report.
// Disposable (DEC-50).
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poc.Events.Bench;
using Client = Poc.Events.Bench.Client;

var a = Args.Parse(args);
Directory.CreateDirectory(a.Out);
var all = new Dictionary<string, Func<Task<JsonObject>>>
{
    ["latency"] = () => Scenarios.Latency(a, a.Streams, a.Seconds),
    ["reconnect"] = () => Scenarios.Reconnect(a),
    ["restart"] = () => Scenarios.Restart(a),
    ["slow"] = () => Scenarios.Slow(a),
    ["auth"] = () => Scenarios.Authz(a),
    ["injection"] = () => Scenarios.Injection(a),
    ["logs"] = () => Scenarios.Logs(a),
    ["idle"] = () => Scenarios.Idle(a),
    ["memory"] = () => Scenarios.Memory(a),
};
if (a.Command == "serve") { await Scenarios.Serve(a); return 0; }
var failed = 0;
foreach (var name in a.Scenarios)
{
    var sw = Stopwatch.StartNew();
    JsonObject r;
    try { r = await all[name](); }
    catch (Exception e) { r = new JsonObject { ["pass"] = false, ["error"] = e.ToString() }; }
    r["scenario"] = name; r["label"] = a.Label; r["base"] = a.Base.ToString(); r["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1);
    File.WriteAllText(Path.Combine(a.Out, $"{name}.json"), r.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    var pass = r["pass"]?.GetValue<bool>() == true;
    if (!pass) failed++;
    Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name} ({sw.Elapsed.TotalSeconds:F0} s) {r["summary"]}");
}
return failed == 0 ? 0 : 1;

public sealed class Args
{
    public string Command = "run";
    public string HostPath = "";
    public string Web = "web";
    public string Db = "poc05.db";
    public string Out = "results/raw";
    public string Label = "local";
    public Uri Base = new("https://127.0.0.1:5443");
    public Uri Control = new("https://127.0.0.1:5443");
    public List<string> Scenarios = ["latency", "reconnect", "restart", "slow", "auth", "injection", "logs", "idle"];
    public string HostArgs = "";
    public int Streams = 50, Seconds = 300, Minutes = 60, Hold = 0, Heartbeat = 15, IdleSeconds = 100;

    public static Args Parse(string[] args)
    {
        var a = new Args();
        var i = 0;
        if (args.Length > 0 && !args[0].StartsWith("--")) a.Command = args[i++];
        for (; i < args.Length; i++)
        {
            string Next() => args[++i];
            switch (args[i])
            {
                case "--host": a.HostPath = Next(); break;
                case "--web": a.Web = Next(); break;
                case "--db": a.Db = Next(); break;
                case "--out": a.Out = Next(); break;
                case "--label": a.Label = Next(); break;
                case "--base": a.Base = new Uri(Next()); break;
                case "--control": a.Control = new Uri(Next()); break;
                case "--scenarios": a.Scenarios = Next().Split(',').ToList(); break;
                case "--host-args": a.HostArgs = Next(); break;
                case "--streams": a.Streams = int.Parse(Next()); break;
                case "--seconds": a.Seconds = int.Parse(Next()); break;
                case "--minutes": a.Minutes = int.Parse(Next()); break;
                case "--hold": a.Hold = int.Parse(Next()); break;
                case "--heartbeat": a.Heartbeat = int.Parse(Next()); break;
                case "--idle-seconds": a.IdleSeconds = int.Parse(Next()); break;
                case "--http1": Client.Http1Only = true; break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }
        return a;
    }
}

/// <summary>Runs the host as a child process, so a scenario can kill and restart it like a crash.</summary>
public sealed class HostProcess : IAsyncDisposable
{
    Process? _p;
    readonly Args _a;
    readonly string _extra;
    public readonly StringBuilder Output = new();

    public HostProcess(Args a, string extra = "") { _a = a; _extra = extra; }

    public async Task Start()
    {
        var dll = _a.HostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo(dll ? "dotnet" : _a.HostPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (dll) { psi.FileName = Environment.GetEnvironmentVariable("DOTNET") ?? "dotnet"; psi.ArgumentList.Add(_a.HostPath); }
        foreach (var x in new[] { "--web", _a.Web, "--db", _a.Db, "--control" }) psi.ArgumentList.Add(x);
        foreach (var x in $"{_a.HostArgs} {_extra}".Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(x);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _p = Process.Start(psi)!;
        _p.OutputDataReceived += (_, e) => { if (e.Data is null) return; lock (Output) Output.AppendLine(e.Data); if (e.Data.Contains("host ready")) ready.TrySetResult(); };
        _p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (Output) Output.AppendLine(e.Data); };
        _p.BeginOutputReadLine(); _p.BeginErrorReadLine();
        if (await Task.WhenAny(ready.Task, Task.Delay(30_000)) != ready.Task) throw new Exception("host did not start: " + Output);
    }

    public void Kill() { try { _p?.Kill(entireProcessTree: true); _p?.WaitForExit(10_000); } catch (InvalidOperationException) { } }

    public async ValueTask DisposeAsync() { Kill(); await Task.CompletedTask; }
}

public sealed class Control(Uri baseUri)
{
    readonly Client _c = new(baseUri);
    public async Task<JsonElement> Post(string path, object body)
    {
        var r = await _c.Http.PostAsync(path, new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), Encoding.UTF8, "application/json"));
        r.EnsureSuccessStatusCode();
        var text = await r.Content.ReadAsStringAsync();
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }
    public Task<JsonElement> Stats() => _c.Json("/poc/stats");
}

/// <summary>Samples host CPU and memory while a scenario runs.</summary>
public sealed class Sampler
{
    public readonly List<JsonElement> Samples = [];
    readonly CancellationTokenSource _stop = new();
    Task? _t;

    public void Start(Control ctl, TimeSpan every) => _t = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            try { var s = await ctl.Stats(); lock (Samples) Samples.Add(s.Clone()); } catch (HttpRequestException) { }
            try { await Task.Delay(every, _stop.Token); } catch (OperationCanceledException) { }
        }
    });

    public async Task<JsonObject> Stop()
    {
        _stop.Cancel(); if (_t is not null) await _t;
        if (Samples.Count < 2) return new JsonObject();
        var f = Samples[0]; var l = Samples[^1];
        var wall = (l.GetProperty("atUs").GetInt64() - f.GetProperty("atUs").GetInt64()) / 1e6;
        var cpu = wall <= 0 ? 0 : (l.GetProperty("cpuSeconds").GetDouble() - f.GetProperty("cpuSeconds").GetDouble()) / wall / l.GetProperty("cpus").GetInt32() * 100;
        return new JsonObject
        {
            ["hostCpuPercentOfMachine"] = Math.Round(cpu, 1),
            ["workingSetMbMax"] = Math.Round(Samples.Max(s => s.GetProperty("workingSetMb").GetDouble()), 1),
            ["gcCommittedMbMax"] = Math.Round(Samples.Max(s => s.GetProperty("gcCommittedMb").GetDouble()), 1),
            ["publishedPerSecond"] = Math.Round((l.GetProperty("published").GetInt64() - f.GetProperty("published").GetInt64()) / wall, 1),
            ["transactionsPerSecond"] = Math.Round((l.GetProperty("transactions").GetInt64() - f.GetProperty("transactions").GetInt64()) / wall, 1),
            ["os"] = l.GetProperty("os").GetString(), ["cpus"] = l.GetProperty("cpus").GetInt32(),
        };
    }
}

/// <summary>Checks that a full-visibility stream sees every event exactly once and in order.</summary>
public sealed class Continuity
{
    public long Events, Gaps, Duplicates, Resets;
    long _last = -1; string? _epoch;
    public void See(SseEvent e)
    {
        if (e.Type == "reset") { Resets++; _epoch = e.Epoch; _last = e.Seq; return; }
        if (e.Id is null) return;
        Events++;
        if (_epoch is not null && e.Epoch == _epoch && _last >= 0)
        {
            if (e.Seq <= _last) Duplicates++;
            else if (e.Seq != _last + 1) Gaps++;
        }
        _epoch = e.Epoch; _last = e.Seq;
    }
}

public static class Stats
{
    public static double P(List<double> xs, double q)
    {
        if (xs.Count == 0) return -1;   // nothing delivered (JSON has no NaN)
        var s = xs.OrderBy(x => x).ToList();
        return Math.Round(s[(int)Math.Min(s.Count - 1, Math.Ceiling(q * s.Count) - 1)], 2);
    }
}
