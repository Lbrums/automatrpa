using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;

namespace Automatos.Poc.Agent;

// Runs one attempt as a child process and speaks the agent <-> step contract
// of the PROPOSED ADR-007 Part 2, in its minimal form:
//  - stdin/stdout, one JSON message per line;
//  - every protocol line on stdout is prefixed by a random per-attempt marker;
//    any other stdout line is a log line; stderr is an unstructured log;
//  - the first message on each side declares the protocol version;
//  - inputs arrive over stdin, never in arguments or environment variables.
// The marker itself travels in the first stdin line (ADR-007 does not say how
// the step learns it; see FINDINGS.md).
public sealed class StepProcess
{
    private const int MaxLineChars = 64 * 1024;

    private readonly Process _process;
    private readonly string _marker = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    private readonly TaskCompletionSource<StepResult?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _attemptDir;
    private readonly string _pidFile;
    private volatile bool _killed;
    private StepResult? _result;
    private bool _helloOk;

    public AttemptRef Attempt { get; }
    public int Slot { get; }
    public Task<StepResult?> Completion => _done.Task;

    public StepProcess(AgentOptions o, Dispatch d, int slot, string incarnation, Action<Process>? onStarted)
    {
        Attempt = d.Attempt;
        Slot = slot;
        _attemptDir = Path.Combine(o.WorkDir, "attempts", $"{d.Attempt.RunId}_{d.Attempt.StepKey}_{d.Attempt.Attempt}");
        Directory.CreateDirectory(_attemptDir);
        var psi = new ProcessStartInfo(o.Python)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _attemptDir,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(ScriptFor(o, d.StepType));
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.Start();
        // Windows children of a below-normal process inherit its priority
        // class, so the browser started by the step runs below normal too.
        if (o.StepPriority == "belownormal")
            try { _process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { /* already exited */ }
        onStarted?.Invoke(_process);

        _pidFile = Path.Combine(o.WorkDir, "pids", _process.Id.ToString());
        File.WriteAllText(_pidFile, _process.StartTime.ToUniversalTime().Ticks.ToString());

        var ledger = Path.Combine(o.LedgerDir, $"{o.AgentId}-{incarnation}-s{slot}.jsonl");
        var start = new JsonObject
        {
            ["type"] = "start",
            ["protocol"] = ProtocolVersions.AgentStep,
            ["marker"] = _marker,
            ["context"] = new JsonObject
            {
                ["run_id"] = d.Attempt.RunId,
                ["step_key"] = d.Attempt.StepKey,
                ["attempt"] = d.Attempt.Attempt,
                ["agent_id"] = o.AgentId,
                ["work_dir"] = _attemptDir,
                ["idempotent"] = d.Idempotent,
            },
            ["inputs"] = JsonNode.Parse(string.IsNullOrEmpty(d.InputJson) ? "{}" : d.InputJson),
            // Test-only: where the step records its simulated external effect.
            ["ledger"] = ledger,
        };
        _process.StandardInput.WriteLine(start.ToJsonString());
        _process.StandardInput.Flush();

        var stdout = Task.Run(ReadStdout);
        var stderr = Task.Run(ReadStderr);
        _ = Task.Run(async () =>
        {
            var timedOut = !await WaitExitAsync(d.TimeoutMs == 0 ? 30_000 : (int)d.TimeoutMs);
            if (timedOut)
            {
                // CA-003.3: past the time limit the process is killed and the
                // attempt fails as "timeout".
                KillProcess();
                Finish(Failed(FailureCategory.Timeout, "step exceeded its time limit"), honourKill: false);
                return;
            }
            // Drain the pipes so a result line written just before exit is seen.
            await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(2000));
            Finish(_result ?? Failed(FailureCategory.Internal, $"step exited with code {_process.ExitCode} without a result"), honourKill: true);
        });
    }

    // "work" is the Track B test step; Track C step types run <type>_step.py
    // from the same directory. Step types come from the core but are still
    // checked, so they can never name a path outside that directory.
    private static string ScriptFor(AgentOptions o, string stepType)
    {
        if (stepType is "" or "work") return o.StepScript;
        if (!stepType.All(char.IsAsciiLetterLower)) throw new ArgumentException($"invalid step type '{stepType}'");
        return Path.Combine(Path.GetDirectoryName(o.StepScript)!, $"{stepType}_step.py");
    }

    private async Task<bool> WaitExitAsync(int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await _process.WaitForExitAsync(cts.Token); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private async Task ReadStdout()
    {
        string? line;
        while ((line = await _process.StandardOutput.ReadLineAsync()) is not null)
        {
            if (line.Length > MaxLineChars) line = line[..MaxLineChars];
            if (!line.StartsWith(_marker + " ", StringComparison.Ordinal))
            {
                // Untrusted output: logged as text, never interpreted (T-09).
                Log.Info("step_stdout", new { run = Attempt.RunId, step = Attempt.StepKey, attempt = Attempt.Attempt, text = line });
                continue;
            }
            JsonNode? msg;
            try { msg = JsonNode.Parse(line[(_marker.Length + 1)..]); }
            catch (JsonException) { _result = Failed(FailureCategory.Permanent, "malformed protocol line"); KillProcess(); return; }
            switch (msg?["type"]?.GetValue<string>())
            {
                case "hello":
                    // CA-004.3: an incompatible step is refused before it starts.
                    if (msg["protocol"]?.GetValue<int>() != ProtocolVersions.AgentStep)
                    {
                        _result = Failed(FailureCategory.Permanent, "incompatible step protocol version");
                        KillProcess();
                        return;
                    }
                    _helloOk = true;
                    break;
                case "result" when _helloOk:
                    _result = new StepResult
                    {
                        ResultId = Guid.NewGuid().ToString("N"),
                        Attempt = Attempt,
                        Outcome = Outcome.Succeeded,
                        OutputsJson = msg["outputs"]?.ToJsonString() ?? "{}",
                    };
                    break;
                case "error" when _helloOk:
                    _result = Failed(msg["category"]?.GetValue<string>() ?? FailureCategory.Internal, msg["message"]?.GetValue<string>() ?? "");
                    break;
                case "log":
                    Log.Info("step_log", new { run = Attempt.RunId, step = Attempt.StepKey, attempt = Attempt.Attempt, text = msg["message"]?.ToString() });
                    break;
            }
        }
    }

    private async Task ReadStderr()
    {
        string? line;
        while ((line = await _process.StandardError.ReadLineAsync()) is not null)
            Log.Info("step_stderr", new { run = Attempt.RunId, step = Attempt.StepKey, attempt = Attempt.Attempt, text = line.Length > MaxLineChars ? line[..MaxLineChars] : line });
    }

    private StepResult Failed(string category, string message) => new()
    {
        ResultId = Guid.NewGuid().ToString("N"),
        Attempt = Attempt,
        Outcome = Outcome.Failed,
        FailureCategory = category,
        Message = message,
    };

    private void Finish(StepResult result, bool honourKill)
    {
        try { File.Delete(_pidFile); } catch { /* best effort */ }
        // CA-012.4: the attempt directory is removed after the attempt.
        try { Directory.Delete(_attemptDir, recursive: true); } catch { /* best effort */ }
        // A killed attempt (cancelled, or self-fenced) reports nothing: the
        // core already decided its fate.
        _done.TrySetResult(honourKill && _killed ? null : result);
    }

    // Cancel from the core or self-fencing: the attempt reports no result.
    public void Cancel()
    {
        _killed = true;
        KillProcess();
    }

    private void KillProcess()
    {
        try { _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }
}
