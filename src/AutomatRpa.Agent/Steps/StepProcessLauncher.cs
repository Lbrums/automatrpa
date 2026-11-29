using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Steps;

/// <summary>How to start the process of a step type version: an interpreter and the entry file, or an executable.
/// Never a command line through a shell (DEC-89, Q-ST.4).</summary>
/// <param name="FileName">The interpreter or the executable.</param>
/// <param name="Arguments">Its arguments, each passed as one argument.</param>
/// <param name="OutputTypes">The type of each output of the manifest (for example <c>table</c>), so the agent knows
/// which outputs name files (RF-010); null when unknown.</param>
/// <param name="Browsers">The cataloged browsers of the version, for the start context (RF-013, CA-013.4); empty
/// when it has none.</param>
public sealed record StepProgram(string FileName, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? OutputTypes = null,
    IReadOnlyList<CatalogBrowser>? Browsers = null);

/// <summary>Finds the program of a dispatched step type version: the catalog interpreter plus the entry point for
/// <c>python</c>, or the entry file for <c>executable</c> (DEC-89). The step-type files and the Python catalog
/// (RF-024) feed it.</summary>
public interface IStepProgramResolver
{
    /// <summary>The program of <paramref name="dispatch"/>'s step type version.</summary>
    StepProgram Resolve(Dispatch dispatch);
}

/// <summary>What a step writes besides its result, for the attempt's log (ADR-007 Part 2). Messages are already
/// masked (CA-011.4).</summary>
public interface IStepLogSink
{
    /// <summary>One line of the attempt's log.</summary>
    void Write(AttemptRef attempt, LogLevel level, LogSource source, string message, string fieldsJson);
}

/// <summary>Starts step processes and speaks the step contract with them (ADR-007 Part 2, DEC-89): one JSON
/// message per line; the agent writes plain lines on stdin, the first one being <c>start</c>, with a random
/// marker; on stdout only lines that begin with the marker and a space are protocol, every other line is a log, and
/// stderr is an unstructured log. Inputs and credentials travel only on stdin: never in arguments or environment
/// variables (RF-011, RNF-003).</summary>
/// <remarks>The isolation of ADR-006 (Job Object, slot account, Low integrity) wraps the start on Windows in M2.
/// The attempt directory is created here and removed once the process ended (CA-012.4); before that removal, the
/// files a successful step leaves for the core (tables and artifacts, RF-010) are copied to
/// <paramref name="filesRoot"/>, where the outbox takes them with the result.</remarks>
public sealed class StepProcessLauncher(IStepProgramResolver programs, string attemptsRoot, IStepLogSink logs, TimeProvider clock, IStepHost? host = null,
    AttemptLimits? limits = null, string? filesRoot = null, AttemptFileLimits? fileLimits = null, Network.AttemptProcesses? processes = null) : IStepLauncher
{
    private readonly IStepHost host = host ?? new PlainStepHost();
    private readonly AttemptLimits limits = limits ?? AttemptLimits.Default;
    private readonly string filesRoot = filesRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(attemptsRoot))!, "attempt-files");
    private readonly AttemptFileLimits fileLimits = fileLimits ?? AttemptFileLimits.Default;

    /// <summary>The only step contract version of this release (DEC-89).</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Longest stdout or stderr line kept, in characters; longer lines are cut and marked (Q-AG.1).</summary>
    public const int MaxLineLength = 16 * 1024;

    /// <inheritdoc />
    public Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        var workDir = Path.Combine(attemptsRoot, AttemptFolder(dispatch.Attempt.AttemptId));
        var program = programs.Resolve(dispatch);
        IHostedStep process;
        try
        {
            process = host.Start(new StepStart(program.FileName, program.Arguments, workDir, limits));
            // Its processes, for the blocked connections the system records (DEC-143).
            processes?.Track(dispatch.Attempt, process);
        }
        catch
        {
            // Nothing ran in it: the folder goes with the refused start (CA-012.4).
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }

            throw;
        }

        var running = new StepProcess(process, dispatch, workDir, logs, clock)
        {
            OutputTypes = program.OutputTypes,
            Browsers = program.Browsers ?? [],
            Staging = Path.Combine(filesRoot, AttemptFolder(dispatch.Attempt.AttemptId)),
            FileLimits = fileLimits,
            DiskQuota = limits.DiskBytes,
        };
        running.Begin();
        return Task.FromResult<IStepProcess>(running);
    }

    /// <summary>The attempt id is a UUID from the core; anything else does not name a folder.</summary>
    private static string AttemptFolder(string attemptId) =>
        Guid.TryParse(attemptId, out var id) ? id.ToString("N") : throw new ArgumentException("an attempt id is a UUID", nameof(attemptId));

    /// <summary>One running step process and its side of the contract.</summary>
    /// <summary>The time a step has to say hello (DEC-95): the silence limit, and at least one minute, so a slow
    /// interpreter start on a loaded server does not count as silence.</summary>
    internal static TimeSpan StartLimit(Dispatch dispatch) =>
        TimeSpan.FromMilliseconds(Math.Max(dispatch.HeartbeatTimeoutMs, 60000));

    private sealed class StepProcess : IStepProcess
    {
        private readonly IHostedStep process;
        private readonly Dispatch dispatch;
        private readonly string workDir;
        private readonly IStepLogSink logs;
        private readonly TimeProvider clock;
        private readonly string marker = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        private readonly TaskCompletionSource<StepOutcome> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private readonly List<string> secrets = [];
        private long lastSign;
        private bool helloSeen;
        private long helloAt;
        private StepOutcome? reported;
        private StepOutcome? stopReason;

        /// <summary>The bytes the attempt directory may hold (DEC-147); 0 for no quota.</summary>
        public long DiskQuota { get; init; }

        public StepProcess(IHostedStep process, Dispatch dispatch, string workDir, IStepLogSink logs, TimeProvider clock)
        {
            this.process = process;
            this.dispatch = dispatch;
            this.workDir = workDir;
            this.logs = logs;
            this.clock = clock;
            lastSign = clock.GetTimestamp();
        }

        public Task<StepOutcome> Completion => done.Task;

        public IReadOnlyDictionary<string, string>? OutputTypes { get; init; }

        /// <summary>The cataloged browsers the start context names (RF-013).</summary>
        public IReadOnlyList<CatalogBrowser> Browsers { get; init; } = [];

        public required string Staging { get; init; }

        public required AttemptFileLimits FileLimits { get; init; }

        public void Begin()
        {
            var startLine = StartMessage().ToJsonString();
            _ = RunAsync(startLine);
        }

        public async Task StopAsync(TimeSpan grace)
        {
            lock (gate)
            {
                stopReason ??= new StepOutcome(Outcome.Cancelled, Message: "the attempt was cancelled");
            }

            await StopProcessAsync(grace).ConfigureAwait(false);
        }

        private async Task RunAsync(string startLine)
        {
            try
            {
                await process.Input.WriteLineAsync(startLine).ConfigureAwait(false);
                await process.Input.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The process ended before reading its start line; its exit is reported below.
            }

            var stdout = ReadStdoutAsync();
            var stderr = ReadStderrAsync();
            var watch = WatchAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await watch.ConfigureAwait(false);
            var outcome = FinalOutcome();
            process.Dispose();
            outcome = CollectFiles(outcome);
            await RemoveWorkDirAsync().ConfigureAwait(false);
            done.TrySetResult(outcome);
        }

        /// <summary>RF-010: the files of a successful result leave the attempt directory before it is removed. A failure
        /// to read them fails the attempt as permanent: the step named a file it did not write as the contract says.</summary>
        private StepOutcome CollectFiles(StepOutcome outcome)
        {
            try
            {
                if (Directory.Exists(Staging))
                {
                    Directory.Delete(Staging, recursive: true);
                }

                var collected = AttemptFileCollector.Collect(outcome, workDir, Staging, OutputTypes, Mask, FileLimits);
                if (collected.FilesDirectory is null && Directory.Exists(Staging))
                {
                    Directory.Delete(Staging, recursive: true);
                }

                if (collected.Outcome != outcome.Outcome)
                {
                    Log(LogLevel.Error, LogSource.Agent, collected.Message, string.Empty);
                }

                return collected;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log(LogLevel.Error, LogSource.Agent, "the files of the result could not be read: " + e.GetType().Name, string.Empty);
                if (Directory.Exists(Staging))
                {
                    Directory.Delete(Staging, recursive: true);
                }

                return new StepOutcome(Outcome.Failed, FailureCategory.Permanent, Message: "the files of the result could not be read");
            }
        }

        /// <summary>Removes the attempt directory once the process ended, whatever the outcome (CA-012.4).</summary>
        private async Task RemoveWorkDirAsync()
        {
            if (await AttemptDirectory.RemoveAsync(workDir, clock).ConfigureAwait(false) is { } failure)
            {
                Log(LogLevel.Warning, LogSource.Agent, "the attempt directory could not be removed: " + failure, string.Empty);
            }
        }

        /// <summary>How the attempt ended: a stop by the platform wins; then what the step reported; then the exit.</summary>
        private StepOutcome FinalOutcome()
        {
            lock (gate)
            {
                if (stopReason is { } stop)
                {
                    return stop;
                }

                if (process.LimitExceeded is { } limit)
                {
                    // RNF-004: the platform ended the attempt for a limit; running it again would hit it again.
                    return new StepOutcome(Outcome.Failed, FailureCategory.Permanent, Message: limit);
                }

                if (reported is { } outcome)
                {
                    return outcome;
                }
            }

            return new StepOutcome(Outcome.Failed, FailureCategory.Permanent,
                Message: $"the step ended without a result (exit code {process.ExitCode})");
        }

        private async Task ReadStdoutAsync()
        {
            var prefix = marker + " ";
            while (await process.Output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    Volatile.Write(ref lastSign, clock.GetTimestamp());
                    OnProtocolLine(line[prefix.Length..]);
                }
                else
                {
                    Log(LogLevel.Info, LogSource.Stdout, line, string.Empty);
                }
            }
        }

        private async Task ReadStderrAsync()
        {
            while (await process.ErrorOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                Log(LogLevel.Warning, LogSource.Stderr, line, string.Empty);
            }
        }

        /// <summary>One protocol message from the step. Anything malformed or out of order ends the attempt as a
        /// permanent failure: the step does not follow the contract.</summary>
        private void OnProtocolLine(string json)
        {
            JsonObject message;
            try
            {
                message = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("not an object");
            }
            catch (JsonException)
            {
                Violation("a protocol line is not a JSON object");
                return;
            }

            var type = message["type"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? (string)t! : string.Empty;
            if (!helloSeen)
            {
                if (type != "hello")
                {
                    Violation("the first protocol message of a step is hello");
                    return;
                }

                helloSeen = true;
                // The silence limit counts from the hello (DEC-95): the interpreter's start is not the step's silence.
                Volatile.Write(ref helloAt, clock.GetTimestamp());
                if (message["protocol_version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != ProtocolVersion)
                {
                    // CA-004.3: a step that speaks another version is ended before it starts.
                    Violation($"the step speaks protocol version {message["protocol_version"]?.ToJsonString() ?? "none"}; this agent speaks {ProtocolVersion}");
                }

                return;
            }

            switch (type)
            {
                case "heartbeat":
                    break;
                case "log":
                    Log(Level((string?)message["level"]), LogSource.Step, (string?)message["message"] ?? string.Empty,
                        message["fields"] is JsonObject fields ? fields.ToJsonString() : string.Empty);
                    break;
                case "progress":
                    Log(LogLevel.Info, LogSource.Step, $"progress {message["fraction"]?.ToJsonString() ?? "-"} {(string?)message["message"]}".TrimEnd(), string.Empty);
                    break;
                case "result" when message["outputs"] is JsonObject outputs:
                    // RF-028: state writes travel with the result and are masked like the outputs.
                    Report(new StepOutcome(Outcome.Succeeded, OutputsJson: Mask(outputs.ToJsonString()),
                        StateJson: message["state"] is JsonObject state ? Mask(state.ToJsonString()) : string.Empty,
                        ArtifactsJson: message["artifacts"] is JsonArray kept && kept.Count > 0 ? Mask(kept.ToJsonString()) : string.Empty));
                    break;
                case "error" when (string?)message["category"] is "transient" or "permanent":
                    // Timeout, interrupted and internal are the platform's, never the step's (Q-ST.2).
                    Report(new StepOutcome(Outcome.Failed,
                        (string?)message["category"] == "transient" ? FailureCategory.Transient : FailureCategory.Permanent,
                        Message: Mask((string?)message["message"] ?? string.Empty),
                        ArtifactsJson: message["artifacts"] is JsonArray evidence && evidence.Count > 0 ? Mask(evidence.ToJsonString()) : string.Empty));
                    break;
                default:
                    Violation($"unexpected protocol message '{type}'");
                    break;
            }
        }

        private void Report(StepOutcome outcome)
        {
            lock (gate)
            {
                if (reported is not null)
                {
                    return;
                }

                reported = outcome;
            }

            // The step reported; it has nothing more to say. Closing stdin is the contract's "stop now" for a step
            // that does not exit by itself.
            _ = StopProcessAsync(TimeSpan.FromMilliseconds(dispatch.CancelGraceMs == 0 ? 5000 : dispatch.CancelGraceMs), sendCancel: false);
        }

        private void Violation(string reason)
        {
            lock (gate)
            {
                stopReason ??= new StepOutcome(Outcome.Failed, FailureCategory.Permanent, Message: reason);
            }

            Log(LogLevel.Error, LogSource.Agent, reason, string.Empty);
            _ = StopProcessAsync(TimeSpan.Zero, sendCancel: false);
        }

        /// <summary>The time limit of the attempt (RF-003), the silence limit counted from the step's hello (CA-004.5,
        /// DEC-95) and the start limit before it: each ends the attempt as a timeout.</summary>
        private async Task WatchAsync()
        {
            var started = clock.GetTimestamp();
            var lastDiskCheck = started;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100), clock);
            while (!process.HasExited && await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                // The disk quota of the attempt (RF-010, DEC-147), measured once a second.
                if (DiskQuota > 0 && clock.GetElapsedTime(lastDiskCheck) >= TimeSpan.FromSeconds(1))
                {
                    lastDiskCheck = clock.GetTimestamp();
                    var used = Attempts.AgentDiskQuota.DirectorySize(workDir);
                    if (used > DiskQuota)
                    {
                        Violation(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"the attempt directory holds {used} bytes, over its disk quota of {DiskQuota} (RF-010)"));
                        return;
                    }
                }

                var silence = clock.GetElapsedTime(Volatile.Read(ref lastSign));
                var greeted = Volatile.Read(ref helloAt) != 0;
                string? reason = null;
                if (dispatch.TimeoutMs > 0 && clock.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(dispatch.TimeoutMs))
                {
                    reason = "the attempt reached its time limit";
                }
                else if (greeted && dispatch.HeartbeatTimeoutMs > 0 && silence >= TimeSpan.FromMilliseconds(dispatch.HeartbeatTimeoutMs))
                {
                    reason = "the step sent no heartbeat within the configured time";
                }
                else if (!greeted && clock.GetElapsedTime(started) >= StartLimit(dispatch))
                {
                    // DEC-95: until its hello, the step has the start limit, never less than the silence limit.
                    reason = "the step did not say hello within its start limit";
                }

                if (reason is not null)
                {
                    lock (gate)
                    {
                        stopReason ??= new StepOutcome(Outcome.Failed, FailureCategory.Timeout, Message: reason);
                    }

                    await StopProcessAsync(TimeSpan.Zero, sendCancel: false).ConfigureAwait(false);
                    return;
                }
            }
        }

        /// <summary>CA-004.4: a cancel message with the grace period, then closing stdin ("stop now"), then the end
        /// of the process tree when the grace runs out.</summary>
        private async Task StopProcessAsync(TimeSpan grace, bool sendCancel = true)
        {
            if (process.HasExited)
            {
                return;
            }

            try
            {
                if (sendCancel && grace > TimeSpan.Zero)
                {
                    var cancel = new JsonObject { ["type"] = "cancel", ["reason"] = "requested", ["grace_ms"] = (long)grace.TotalMilliseconds };
                    await process.Input.WriteLineAsync(cancel.ToJsonString()).ConfigureAwait(false);
                    await process.Input.FlushAsync().ConfigureAwait(false);
                }
                else
                {
                    process.Input.Close();
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The process is already going away.
            }

            using var waited = new CancellationTokenSource(grace);
            try
            {
                await process.WaitForExitAsync(waited.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
            }
        }

        private JsonObject StartMessage()
        {
            var inputs = string.IsNullOrEmpty(dispatch.InputsJson) ? new JsonObject() : JsonNode.Parse(dispatch.InputsJson) as JsonObject ?? new JsonObject();
            var credentials = new JsonObject();
            foreach (var credential in dispatch.Credentials)
            {
                var value = JsonNode.Parse(credential.ValueJson.ToStringUtf8()) as JsonObject ?? new JsonObject();
                value["kind"] = credential.Kind;
                foreach (var (key, secret) in value)
                {
                    if (key != "kind" && secret is JsonValue s && s.GetValueKind() == JsonValueKind.String && ((string)s!).Length > 0)
                    {
                        secrets.Add((string)s!);
                    }
                }

                credentials[credential.Name] = value;
            }

            var context = new JsonObject
            {
                ["run_id"] = dispatch.RunId,
                ["step_run_id"] = dispatch.StepRunId,
                ["attempt_id"] = dispatch.Attempt.AttemptId,
                ["attempt_number"] = (long)Math.Max(1, dispatch.AttemptNumber),
                ["step_type"] = dispatch.StepType?.Name ?? string.Empty,
                ["step_version"] = dispatch.StepType?.Version ?? string.Empty,
                ["work_dir"] = workDir,
                ["timeout_ms"] = (long)Math.Max(1, dispatch.TimeoutMs),
                ["heartbeat_interval_ms"] = (long)Math.Max(1, dispatch.HeartbeatTimeoutMs / 3),
            };
            if (dispatch.AllowedPaths.Count > 0)
            {
                // RF-014, CA-014.4: the environment's allowed folders, for the standard file steps.
                context["allowed_paths"] = new JsonArray([.. dispatch.AllowedPaths.Select(p => (JsonNode)JsonValue.Create(p))]);
            }

            if (Browsers.Count > 0)
            {
                // RF-013, CA-013.4: the browsers of the homologated catalog the version depends on, by folder.
                context["browsers"] = new JsonArray([.. Browsers.Select(b => (JsonNode)new JsonObject
                {
                    ["name"] = b.Name,
                    ["version"] = b.Version,
                    ["path"] = b.Folder,
                })]);
            }

            return new JsonObject
            {
                ["type"] = "start",
                ["protocol_version"] = ProtocolVersion,
                ["marker"] = marker,
                ["context"] = context,
                ["inputs"] = inputs,
                ["credentials"] = credentials,
            };
        }

        private void Log(LogLevel level, LogSource source, string message, string fieldsJson)
        {
            var masked = Mask(message);
            if (masked.Length > MaxLineLength)
            {
                masked = masked[..MaxLineLength] + " [truncated]";
            }

            logs.Write(dispatch.Attempt, level, source, masked, Mask(fieldsJson));
        }

        /// <summary>CA-011.4: every credential value the step received is masked in what it writes.</summary>
        private string Mask(string text)
        {
            foreach (var secret in secrets)
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }

            return text;
        }

        private static LogLevel Level(string? level) => level switch
        {
            "debug" => LogLevel.Debug,
            "warning" => LogLevel.Warning,
            "error" => LogLevel.Error,
            _ => LogLevel.Info,
        };
    }
}

/// <summary>The removal of an attempt directory (CA-012.4): nothing a step wrote survives its attempt on the
/// agent's disk. A file the ended process still holds (Windows) is retried for a few seconds.</summary>
internal static class AttemptDirectory
{
    /// <summary>How many times the removal is tried.</summary>
    internal const int Tries = 10;

    /// <summary>Removes <paramref name="path"/> and everything in it.</summary>
    /// <param name="path">The attempt directory.</param>
    /// <param name="clock">The clock of the waits between tries.</param>
    /// <param name="delete">Deletes a directory tree; the tests replace it.</param>
    /// <returns>Null when the directory is gone, or the kind of the last error.</returns>
    internal static async Task<string?> RemoveAsync(string path, TimeProvider clock, Action<string>? delete = null)
    {
        delete ??= p => Directory.Delete(p, recursive: true);
        for (var tries = 1; ; tries++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    delete(path);
                }

                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (tries == Tries)
                {
                    return e.GetType().Name;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20 * tries), clock).ConfigureAwait(false);
            }
        }
    }
}
