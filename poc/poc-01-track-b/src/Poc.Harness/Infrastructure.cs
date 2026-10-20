using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Automatos.Poc.Harness;

// Locates the built PoC executables and the step script.
public static class Bins
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable("POC_ROOT") is { } env) return env;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "steps", "work_step.py"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("cannot find the PoC root (steps/work_step.py); set POC_ROOT");
    }

    public static string StepScript => Path.Combine(Root, "steps", "work_step.py");

    // Fixed preference so a campaign never mixes builds: POC_BIN, then the
    // published layout (out/<project>/<project>.dll), then build output.
    public static string Dll(string project)
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("POC_BIN") is { } bin) candidates.Add(Path.Combine(bin, project, project + ".dll"));
        // Tests pin the build configuration they were compiled with.
        if (Environment.GetEnvironmentVariable("POC_BUILD_CONFIG") is { } config)
            candidates.Add(Path.Combine(Root, "src", project, "bin", config, "net10.0", project + ".dll"));
        candidates.Add(Path.Combine(Root, "out", project, project + ".dll"));
        candidates.Add(Path.Combine(Root, "src", project, "bin", "Release", "net10.0", project + ".dll"));
        candidates.Add(Path.Combine(Root, "src", project, "bin", "Debug", "net10.0", project + ".dll"));
        return candidates.FirstOrDefault(File.Exists)
               ?? throw new FileNotFoundException($"{project}.dll not found; build or publish first", candidates[1]);
    }

    public static string Dotnet
    {
        get
        {
            var self = Environment.ProcessPath;
            if (self is not null && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
            if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } root)
            {
                var p = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
                if (File.Exists(p)) return p;
            }
            return "dotnet";
        }
    }
}

// A child process whose output is appended to a log file. Kill() is a forced
// kill (SIGKILL / TerminateProcess) of that process only.
public sealed class ManagedProcess : IDisposable
{
    private readonly Process _p;

    public ManagedProcess(string exe, IEnumerable<string> args, string logFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _p = Process.Start(psi) ?? throw new InvalidOperationException($"cannot start {exe}");
        var log = new StreamWriter(new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var gate = new object();
        void Pump(StreamReader r) => Task.Run(async () =>
        {
            string? line;
            while ((line = await r.ReadLineAsync()) is not null) lock (gate) log.WriteLine(line);
        });
        Pump(_p.StandardOutput);
        Pump(_p.StandardError);
    }

    public int Pid => _p.Id;
    public bool Running => !_p.HasExited;

    public void Kill()
    {
        try { _p.Kill(entireProcessTree: false); _p.WaitForExit(10_000); } catch { /* already exited */ }
    }

    public void Dispose()
    {
        Kill();
        _p.Dispose();
    }
}

public static class Shell
{
    public static int Run(string command, int timeoutMs = 120_000)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            p.Kill(true);
            throw new TimeoutException($"command timed out: {command}");
        }
        if (p.ExitCode != 0)
            Console.Error.WriteLine($"[shell] exit {p.ExitCode}: {command}\n{output.Result}{error.Result}");
        return p.ExitCode;
    }
}

// TCP relay between an agent and the core used to inject network loss on a
// single machine (NOT representative of a firewall drop; see RUNBOOK.md).
// While blocked, no byte is relayed in either direction and new connections
// are held, which looks like a silent partition to both ends.
public sealed class TcpProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private volatile TaskCompletionSource _open = Opened();

    public int Port { get; }

    public TcpProxy(int listenPort, int targetPort)
    {
        Port = listenPort;
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private static TaskCompletionSource Opened()
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.SetResult();
        return t;
    }

    public bool Blocked => !_open.Task.IsCompleted;

    public void Block()
    {
        if (!Blocked) _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Unblock() => _open.TrySetResult();

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Relay(client));
        }
    }

    private async Task Relay(TcpClient client)
    {
        using var _ = client;
        await _open.Task.WaitAsync(_cts.Token);
        using var upstream = new TcpClient();
        try { await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token); }
        catch { return; }
        var a = client.GetStream();
        var b = upstream.GetStream();
        await Task.WhenAny(Pump(a, b), Pump(b, a));
    }

    private async Task Pump(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                await _open.Task.WaitAsync(_cts.Token);
                var n = await from.ReadAsync(buffer, _cts.Token);
                if (n == 0) return;
                await _open.Task.WaitAsync(_cts.Token);
                await to.WriteAsync(buffer.AsMemory(0, n), _cts.Token);
            }
        }
        catch { /* connection closed */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
