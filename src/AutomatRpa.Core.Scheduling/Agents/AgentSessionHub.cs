using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Protocol.Agent.V1;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>The installation's protocol settings (ADR-007 rule 4, DEC-69, Q-AG.1).</summary>
public sealed record AgentSessionOptions
{
    /// <summary>The only protocol version of this package.</summary>
    public const uint ProtocolVersion = 1;

    /// <summary>Heartbeat interval, default 2 s.</summary>
    public uint HeartbeatIntervalMs { get; init; } = 2000;

    /// <summary>Agent lease, default 7 s; always below <see cref="LostAfterMs"/>.</summary>
    public uint LeaseMs { get; init; } = 7000;

    /// <summary>Silence after which the agent is lost and its attempts are interrupted, default 10 s.</summary>
    public uint LostAfterMs { get; init; } = 10000;

    /// <summary>Oldest agent version accepted, or null for any (CA-012.2, DEC-92): a setting of the installation,
    /// with no minimum by default.</summary>
    public Version? MinimumAgentVersion { get; init; }

    /// <summary>How long an agent that refused a dispatch for its disk quota (RF-010, provisional DEC-147) or its
    /// local drain (RNF-010, provisional DEC-149) gets no new step, default 30 s: the step waits for it or goes to
    /// another agent, instead of a refusal each pass.</summary>
    public TimeSpan RefusalPause { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Size limits sent in the Welcome (Q-AG.1, DEC-88).</summary>
    public Limits Limits { get; init; } = new()
    {
        MaxMessageBytes = 4 * 1024 * 1024,
        MaxOutputsBytes = 1024 * 1024,
        MaxLogLineBytes = 16 * 1024,
        MaxLogBatchLines = 500,
        MaxAttemptFileBytes = 1UL << 30,
        MaxAttemptFilesBytes = 1UL << 30,
    };
}

/// <summary>One agent session: one stream, from an accepted Hello until it ends.</summary>
public sealed class AgentSession
{
    internal AgentSession(string sessionId, string agentId, string environment, DateTimeOffset now, string environmentId = "")
    {
        SessionId = sessionId;
        AgentId = agentId;
        Environment = environment;
        EnvironmentId = environmentId;
        LastHeartbeat = now;
    }

    /// <summary>The session.</summary>
    public string SessionId { get; }

    /// <summary>The agent, as its certificate identifies it.</summary>
    public string AgentId { get; }

    /// <summary>Its environment's kind, production or development, as the Welcome states it.</summary>
    public string Environment { get; }

    /// <summary>The id of its environment: only runs of that environment dispatch to it (DEC-12).</summary>
    public string EnvironmentId { get; }

    /// <summary>False once the session was superseded, lost or closed.</summary>
    public bool IsOpen
    {
        get => Volatile.Read(ref open);
        internal set => Volatile.Write(ref open, value);
    }

    private bool open = true;
    private long lastHeartbeatTicks;

    /// <summary>The attempts the agent runs at once, from its Hello (at least 1).</summary>
    public int Slots { get; internal set; } = 1;

    /// <summary>What the agent offers (interpreters, browsers), from its Hello (RF-008).</summary>
    public IReadOnlyList<string> Capabilities { get; internal set; } = [];

    /// <summary>The agent is draining (RF-012, CA-012.5): it gets no new step and finishes the ones it runs.
    /// Read from <c>agents.draining</c> at each <see cref="AgentSessionHub.OpenSessions"/>.</summary>
    public bool Draining { get; internal set; }

    /// <summary>The agent refused a dispatch for its disk quota (RF-010, provisional DEC-147) or because it drains
    /// for an update (RNF-010, provisional DEC-149), and gets no new step until
    /// <see cref="AgentSessionOptions.RefusalPause"/> passes. Set at each <see cref="AgentSessionHub.OpenSessions"/>.</summary>
    public bool Paused { get; internal set; }

    internal DateTimeOffset PausedUntil { get; set; }

    /// <summary>When the last heartbeat arrived. Written by the stream's reader without the hub's lock
    /// (<see cref="AgentSessionHub.Acknowledge"/>), so it is kept as UTC ticks read and written atomically.</summary>
    internal DateTimeOffset LastHeartbeat
    {
        get => new(Interlocked.Read(ref lastHeartbeatTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref lastHeartbeatTicks, value.UtcTicks);
    }
}

/// <summary>The result of a Hello.</summary>
/// <param name="Session">The new session, or null when the Hello was refused.</param>
/// <param name="Replies">What to send on the new stream, in order: Welcome or Reject, then any reconciliation cancel.</param>
/// <param name="Superseded">An older session of the same agent, which now gets <see cref="Rejected.Superseded"/>.</param>
public sealed record HelloOutcome(AgentSession? Session, IReadOnlyList<CoreMessage> Replies, AgentSession? Superseded)
{
    /// <summary>The Reject to send on the superseded stream before closing it (Q-AG.5).</summary>
    public CoreMessage? SupersededReply => Superseded is null ? null : Rejected.Superseded;
}

/// <summary>The Reject messages of the protocol.</summary>
public static class Rejected
{
    /// <summary>Sent on the old stream when a new session of the same agent starts (Q-AG.5).</summary>
    public static CoreMessage Superseded => Reject(RejectReason.Superseded, "a new session of this agent started");

    internal static CoreMessage Reject(RejectReason reason, string detail) => new() { Reject = new Reject { Reason = reason, Detail = detail } };
}

/// <summary>The core side of the agent sessions (ADR-007 Part 1, DEC-88), independent of the transport:
/// <list type="bullet">
/// <item>the Hello: version (rule 1, CA-012.2), identity from the certificate (T-01), supersession (Q-AG.5);</item>
/// <item>heartbeats and their acknowledgement (rule 2), and the loss of a silent agent, whose attempts are
/// interrupted (CA-009.2);</item>
/// <item>the ownership token (rule 6) and durable results with accepted, duplicate or stale answers (rule 7,
/// CA-009.4, CA-009.5);</item>
/// <item>reconciliation on every Hello and heartbeat (rule 8), and dispatch refusals (rule 9).</item>
/// </list>
/// The transport calls it under one lock, so the calls never interleave.</summary>
public sealed partial class AgentSessionHub
{
    private readonly SqliteConnection connection;
    private readonly IAttemptLedger attempts;
    private readonly IAgentStateHistory history;
    private readonly IAttemptLogStore logs;
    private readonly AgentSessionOptions options;
    private readonly TimeProvider clock;
    private readonly IAuditTrail? audit;
    private readonly INetworkAllowlists? network;
    private readonly Dictionary<string, AgentSession> byAgent = new(StringComparer.Ordinal);
    private readonly Lock gate;
    private readonly DateTimeOffset started;
    private bool absentChecked;

    /// <summary>Creates the hub.</summary>
    public AgentSessionHub(
        SqliteConnection connection, IAttemptLedger attempts, IAgentStateHistory history, IAttemptLogStore logs, AgentSessionOptions options, TimeProvider clock,
        IAuditTrail? audit = null, INetworkAllowlists? network = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LeaseMs >= options.LostAfterMs)
        {
            throw new ArgumentException("the lease must be shorter than the time to loss (ADR-007 rule 3)", nameof(options));
        }

        this.connection = connection;
        // Shared with every other component on this connection (agent credentials among them).
        gate = PlatformDatabase.Gate(connection);
        this.attempts = attempts;
        this.history = history;
        this.logs = logs;
        this.options = options;
        this.clock = clock;
        this.audit = audit;
        this.network = network;
        started = clock.GetUtcNow();
    }

    /// <summary>Opens a session from the first message of a stream. <paramref name="certificateFingerprint"/> is
    /// the fingerprint of the client certificate the transport authenticated (mutual TLS, AP-03): the agent's
    /// identity never comes from a message field (T-01).</summary>
    public HelloOutcome Open(string certificateFingerprint, AgentMessage first)
    {
        ArgumentNullException.ThrowIfNull(first);
        lock (gate)
        {
            if (first.BodyCase != AgentMessage.BodyOneofCase.Hello)
            {
                return Refuse(RejectReason.BadMessage, "the first message of a session is Hello");
            }

            var hello = first.Hello;
            if (hello.ProtocolVersion != AgentSessionOptions.ProtocolVersion)
            {
                return Refuse(RejectReason.ProtocolVersion, string.Create(CultureInfo.InvariantCulture,
                    $"protocol version {hello.ProtocolVersion} is not supported; this core speaks version {AgentSessionOptions.ProtocolVersion}"));
            }

            // Pre-release and build parts (1.2.0-rc.1, 1.2.0+abc) do not change the comparison.
            var core = hello.AgentVersion.Split('-', '+')[0];
            if (!Version.TryParse(core, out var version) || version < options.MinimumAgentVersion)
            {
                return Refuse(RejectReason.AgentVersion, $"agent version '{hello.AgentVersion}' is not accepted; the oldest accepted is {options.MinimumAgentVersion?.ToString() ?? "any valid version"}");
            }

            var now = clock.GetUtcNow();
            var agent = Agent(certificateFingerprint, now);
            if (agent.Refusal is { } refusal)
            {
                return refusal;
            }

            var (agentId, environment) = (agent.Id!, agent.Environment!);
            byAgent.TryGetValue(agentId, out var previous);
            if (previous is not null)
            {
                previous.IsOpen = false;
            }

            using (var tx = PlatformDatabase.BeginShared(connection))
            {
                // DEC-94, rule 5: the first connection with a renewed credential retires the ones issued before it.
                AgentCredentials.RetirePredecessors(connection, tx, agentId, certificateFingerprint, now.ToUnixTimeMilliseconds());
                ChangeStatus(tx, agentId, "connected", "hello", """
                    version = @version, protocol_version = @protocol, capabilities = @capabilities, slots_total = @slots,
                    last_connected_at = @now, last_seen_at = @now
                    """, ("@version", hello.AgentVersion), ("@protocol", (long)hello.ProtocolVersion),
                    ("@capabilities", JsonSerializer.Serialize(hello.Capabilities.ToArray())), ("@slots", (long)Math.Max(1, hello.Slots)),
                    ("@now", now.ToUnixTimeMilliseconds()));
                tx.Commit();
            }

            var session = new AgentSession(Guid.CreateVersion7(now).ToString(), agentId, environment, now, agent.EnvironmentId!);
            session.Slots = (int)Math.Max(1, hello.Slots);
            session.Capabilities = [.. hello.Capabilities];
            byAgent[agentId] = session;
            var replies = new List<CoreMessage>
            {
                new()
                {
                    Welcome = new Welcome
                    {
                        SessionId = session.SessionId,
                        AgentId = agentId,
                        Environment = environment,
                        HeartbeatIntervalMs = options.HeartbeatIntervalMs,
                        LeaseMs = options.LeaseMs,
                        LostAfterMs = options.LostAfterMs,
                        Limits = options.Limits,
                        NetworkAllowlist = network is null ? null : NetworkAllowlistMessage.Of(network.Allowed(agent.EnvironmentId!)),
                    },
                },
            };
            replies.AddRange(Reconcile(agentId, hello.InFlight, hello.LastDispatchSeq, hello: true));
            return new HelloOutcome(session, replies, previous);
        }
    }

    /// <summary>Answers a heartbeat at once, as the stream reads it, without the hub's lock and before the messages
    /// still waiting ahead of it are handled: a slow result or log batch never delays the acknowledgement, so the
    /// agent's lease and the core's time to loss follow the agent's liveness and not the core's backlog (ADR-007
    /// rules 2 and 3, DEC-155). The heartbeat is then handled again in order by <see cref="Receive"/>, for the
    /// reconciliation.</summary>
    public IReadOnlyList<CoreMessage> Acknowledge(AgentSession session, Heartbeat heartbeat)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(heartbeat);
        if (!session.IsOpen)
        {
            return [];
        }

        var now = clock.GetUtcNow();
        session.LastHeartbeat = now;
        return [new CoreMessage { HeartbeatAck = new HeartbeatAck { EchoSentAtAgentMs = heartbeat.SentAtAgentMs, CoreTimeUnixMs = now.ToUnixTimeMilliseconds() } }];
    }

    /// <summary>Handles a message of an open session and returns what to send back.</summary>
    public IReadOnlyList<CoreMessage> Receive(AgentSession session, AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(message);
        lock (gate)
        {
            if (!session.IsOpen)
            {
                return [Rejected.Superseded];
            }

            switch (message.BodyCase)
            {
                case AgentMessage.BodyOneofCase.Heartbeat:
                    // The acknowledgement went out already (Acknowledge); what is left is the reconciliation, in the
                    // order of the stream, after every message the agent sent before the heartbeat (rule 8).
                    session.LastHeartbeat = clock.GetUtcNow();
                    return Reconcile(session.AgentId, message.Heartbeat.InFlight, message.Heartbeat.LastDispatchSeq);
                case AgentMessage.BodyOneofCase.Started:
                    attempts.Started(session.AgentId, Key(message.Started.Attempt));
                    return [];
                case AgentMessage.BodyOneofCase.Logs:
                    return [Logs(session, message.Logs)];
                case AgentMessage.BodyOneofCase.Result:
                    return [Result(session, message.Result)];
                case AgentMessage.BodyOneofCase.Refused:
                    var cause = message.Refused.Reason switch
                    {
                        RefusalReason.DiskQuota => "agent_disk_quota",
                        RefusalReason.Draining => "agent_draining",
                        _ => "dispatch_refused",
                    };
                    if (cause != "dispatch_refused")
                    {
                        session.PausedUntil = clock.GetUtcNow() + options.RefusalPause;
                    }

                    attempts.Refused(session.AgentId, Key(message.Refused.Attempt), cause);
                    return [];
                case AgentMessage.BodyOneofCase.AdminAudit:
                    return AdminAudit(session, message.AdminAudit);
                case AgentMessage.BodyOneofCase.ConnectionBlocked:
                    return ConnectionBlocked(session, message.ConnectionBlocked);
                default:
                    session.IsOpen = false;
                    byAgent.Remove(session.AgentId);
                    return [Rejected.Reject(RejectReason.BadMessage, $"unexpected message {message.BodyCase} in an open session")];
            }
        }
    }

    /// <summary>Records a new attempt of <paramref name="stepRunId"/> for the agent of <paramref name="session"/>
    /// before it is sent (rule 6), and returns the dispatch with its ownership token.</summary>
    public CoreMessage Dispatch(AgentSession session, string stepRunId, AutomatRpa.Protocol.Agent.V1.Dispatch content)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        lock (gate)
        {
            if (!session.IsOpen)
            {
                throw new InvalidOperationException("the session is no longer open");
            }

            var attempt = attempts.Dispatch(stepRunId, session.AgentId);
            var dispatch = content.Clone();
            dispatch.Attempt = Ref(attempt.Key);
            dispatch.RunId = attempt.RunId;
            dispatch.StepRunId = attempt.StepRunId;
            dispatch.AttemptNumber = (uint)attempt.Number;
            return new CoreMessage { Dispatch = dispatch };
        }
    }

    /// <summary>The cancel of the live attempt of <paramref name="stepRunId"/> and the agent that runs it, or null
    /// when the step has no live attempt (RF-002, DEC-58, RF-008). The agent stops the step within the cancel grace
    /// of the dispatch (CA-004.4) and reports the attempt as cancelled.</summary>
    public (string AgentId, CoreMessage Message)? Cancel(string stepRunId, CancelReason reason)
    {
        lock (gate)
        {
            return attempts.LiveOf(stepRunId) is { } live
                ? (live.AgentId, new CoreMessage { Cancel = new Cancel { Attempt = Ref(live.Attempt), Reason = reason } })
                : null;
        }
    }

    /// <summary>Whether <paramref name="attempt"/> is the current attempt of <paramref name="agentId"/> (rule 6): the
    /// only attempt whose files the agent may upload (RF-010).</summary>
    public bool OwnsAttempt(string agentId, AttemptKey attempt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        lock (gate)
        {
            return attempts.Live(agentId).Contains(attempt);
        }
    }

    /// <summary>The open sessions, with how many attempts each agent runs now (its live attempts), and whether
    /// each agent is draining.</summary>
    public IReadOnlyList<(AgentSession Session, int Running)> OpenSessions()
    {
        lock (gate)
        {
            var draining = new HashSet<string>(StringComparer.Ordinal);
            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT id FROM agents WHERE draining = 1;";
                using var rows = read.ExecuteReader();
                while (rows.Read())
                {
                    draining.Add(rows.GetString(0));
                }
            }

            var open = byAgent.Values.Where(s => s.IsOpen).ToList();
            var now = clock.GetUtcNow();
            foreach (var session in open)
            {
                session.Draining = draining.Contains(session.AgentId);
                session.Paused = session.PausedUntil > now;
            }

            return [.. open.Select(s => (s, attempts.Live(s.AgentId).Count))];
        }
    }

    /// <summary>The stream of <paramref name="session"/> ended. The agent becomes disconnected; its attempts stay
    /// live until it comes back or is lost (rule 2).</summary>
    public void Close(AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (gate)
        {
            if (!session.IsOpen)
            {
                return;
            }

            session.IsOpen = false;
            using var tx = PlatformDatabase.BeginShared(connection);
            ChangeStatus(tx, session.AgentId, "disconnected", "stream_closed", "last_seen_at = @now", ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()));
            tx.Commit();
        }
    }

    /// <summary>Marks as lost every agent silent for <see cref="AgentSessionOptions.LostAfterMs"/> or more and
    /// interrupts its live attempts (rule 2, CA-009.2). The transport calls it periodically.</summary>
    /// <returns>The agents marked lost now.</returns>
    public IReadOnlyList<string> CheckLost()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var lost = byAgent.Values.Where(s => now - s.LastHeartbeat >= TimeSpan.FromMilliseconds(options.LostAfterMs)).ToList();
            foreach (var session in lost)
            {
                session.IsOpen = false;
                byAgent.Remove(session.AgentId);
                using var tx = PlatformDatabase.BeginShared(connection);
                ChangeStatus(tx, session.AgentId, "lost", "heartbeat_timeout", "last_seen_at = @seen",
                    ("@seen", session.LastHeartbeat.ToUnixTimeMilliseconds()));
                foreach (var attempt in attempts.Live(session.AgentId))
                {
                    attempts.Interrupt(session.AgentId, attempt);
                }

                tx.Commit();
            }

            var ids = lost.Select(s => s.AgentId).ToList();
            if (!absentChecked && now - started >= TimeSpan.FromMilliseconds(options.LostAfterMs))
            {
                absentChecked = true;
                ids.AddRange(LoseAbsent());
            }

            return ids;
        }
    }

    /// <summary>The agents that opened no session within <see cref="AgentSessionOptions.LostAfterMs"/> of the hub's
    /// start, the core's restart: one with live attempts is lost and its attempts are interrupted (rule 2,
    /// CA-009.2); one the database still holds as connected, with none, becomes disconnected. Silence is otherwise
    /// measured in memory from a session, so an agent that never came back after a restart kept its attempts live
    /// (gap left by M1).</summary>
    /// <returns>The agents marked lost.</returns>
    private List<string> LoseAbsent()
    {
        using var tx = PlatformDatabase.BeginShared(connection);
        var absent = new List<(string Id, string Status)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT id, status FROM agents WHERE status IN ('connected', 'disconnected') ORDER BY id;";
            using var rows = read.ExecuteReader();
            while (rows.Read())
            {
                absent.Add((rows.GetString(0), rows.GetString(1)));
            }
        }

        var lost = new List<string>();
        foreach (var (agentId, status) in absent.Where(a => !byAgent.ContainsKey(a.Id)))
        {
            var live = attempts.Live(agentId);
            if (live.Count > 0)
            {
                ChangeStatus(tx, agentId, "lost", "not_reconnected", "last_seen_at = COALESCE(last_seen_at, @now)", ("@now", started.ToUnixTimeMilliseconds()));
                foreach (var attempt in live)
                {
                    attempts.Interrupt(agentId, attempt);
                }

                lost.Add(agentId);
            }
            else if (status == "connected")
            {
                ChangeStatus(tx, agentId, "disconnected", "not_reconnected", "last_seen_at = COALESCE(last_seen_at, @now)", ("@now", started.ToUnixTimeMilliseconds()));
            }
        }

        tx.Commit();
        return lost;
    }

    /// <summary>Rule 8: attempts the agent no longer has are interrupted, but only when the agent had already
    /// processed their dispatch (DEC-62, defect C-5); attempts it reports that the core no longer gives it are
    /// cancelled on the agent.</summary>
    /// <remarks>On a Hello, a live attempt whose dispatch is above the last one the agent received went out on a
    /// stream that has ended, or never went out (the core stopped between recording and sending it): the agent
    /// can no longer receive it, and the attempt goes back like a refused one, without consuming a try. Left live,
    /// the first later dispatch would make it look received and lost, and interrupt a step that never started
    /// (found by the N5 core-kill test, CA-009.1; ADR-007 rule 8 as completed by DEC-91).</remarks>
    private List<CoreMessage> Reconcile(string agentId, IEnumerable<AttemptRef> inFlight, ulong lastDispatchSeq, bool hello = false)
    {
        var reported = inFlight.Select(Key).ToHashSet();
        var live = attempts.Live(agentId);
        foreach (var attempt in live.Where(a => !reported.Contains(a)))
        {
            if (attempt.DispatchSeq <= lastDispatchSeq)
            {
                attempts.Interrupt(agentId, attempt);
            }
            else if (hello)
            {
                attempts.Refused(agentId, attempt, "dispatch_undelivered");
            }
        }

        var owned = live.ToHashSet();
        return [.. reported.Where(a => !owned.Contains(a)).Select(a => new CoreMessage
        {
            Cancel = new Cancel { Attempt = Ref(a), Reason = CancelReason.Reconciliation },
        })];
    }

    private CoreMessage Result(AgentSession session, StepResult result)
    {
        var outcome = result.Outcome switch
        {
            Outcome.Succeeded => AttemptOutcome.Succeeded,
            Outcome.Cancelled => AttemptOutcome.Cancelled,
            _ => AttemptOutcome.Failed,
        };
        var category = result.FailureCategory switch
        {
            FailureCategory.Transient => "transient",
            FailureCategory.Timeout => "timeout",
            FailureCategory.Permanent => "permanent",
            FailureCategory.Interrupted => "interrupted",
            _ => outcome == AttemptOutcome.Failed ? "internal" : null,
        };
        var status = attempts.Complete(session.AgentId, new AttemptResult(
            result.ResultId, Key(result.Attempt), outcome, category, DateTimeOffset.FromUnixTimeMilliseconds(result.FinishedAtUnixMs), result.OutputsJson,
            result.Message, result.DetailsJson, result.StateJson,
            [.. result.Files.Select(f => new AttemptFileEntry(f.Path, f.SizeBytes, f.Sha256))], result.ArtifactsJson, [.. result.SpilledOutputs]));
        return new CoreMessage
        {
            ResultAck = new ResultAck
            {
                ResultId = result.ResultId,
                Status = status switch
                {
                    ResultStatus.Accepted => AckStatus.Accepted,
                    ResultStatus.Duplicate => AckStatus.Duplicate,
                    _ => AckStatus.Stale,
                },
            },
        };
    }

    /// <summary>Logs are accepted only for attempts dispatched to this agent (DEC-88, section 4).</summary>
    /// <summary>Records a call of the agent's local administration channel in the audit trail (ADR-013 item 9,
    /// DEC-97; CA-020.5), once per record id, and acknowledges it so the agent drops it from its outbox. The actor
    /// is the operating-system user the agent read from its pipe, the source is the agent, and the agent's id goes
    /// with it. A malformed record ends the session: a well-behaved agent never sends one. Without an audit trail
    /// in this process the record is not acknowledged, so the agent keeps it.</summary>
    private IReadOnlyList<CoreMessage> AdminAudit(AgentSession session, AdminAudit record)
    {
        if (!Guid.TryParse(record.RecordId, out _) || !AdminActionPattern().IsMatch(record.Action) || record.Result is not ("allowed" or "denied" or "failed")
            || record.Code.Length > 64 || record.Slot.Length > 64 || record.OsUser.Length > 256 || record.OsSid.Length > 184 || record.Logon.Length > 32)
        {
            session.IsOpen = false;
            byAgent.Remove(session.AgentId);
            return [Rejected.Reject(RejectReason.BadMessage, "malformed administration audit record")];
        }

        if (audit is null)
        {
            return [];
        }

        using var tx = PlatformDatabase.BeginShared(connection);
        using (var seen = connection.CreateCommand())
        {
            seen.CommandText = "SELECT 1 FROM audit_events WHERE action = $action AND source = 'agent' AND json_extract(detail, '$.record_id') = $id LIMIT 1;";
            seen.Parameters.AddWithValue("$action", record.Action);
            seen.Parameters.AddWithValue("$id", record.RecordId);
            if (seen.ExecuteScalar() is not null)
            {
                return [new CoreMessage { AdminAuditAck = new AdminAuditAck { RecordId = record.RecordId } }];
            }
        }

        var detail = new JsonObject
        {
            ["record_id"] = record.RecordId,
            ["agent_id"] = session.AgentId,
            ["audited_at_agent_ms"] = record.AtUnixMs,
            ["logon"] = record.Logon,
            ["process_id"] = record.ProcessId,
            ["session_id"] = record.SessionId,
            ["administrators_enabled"] = record.AdministratorsEnabled,
            ["high_integrity"] = record.HighIntegrity,
            ["system"] = record.System,
            ["remote"] = record.Remote,
        };
        if (record.Code.Length > 0)
        {
            detail["code"] = record.Code;
        }

        var known = record.OsUser.Length > 0;
        audit.Append(new AuditEntry(
            "os_user", known ? record.OsSid : null, known ? record.OsUser : "unknown", record.Action,
            record.Slot.Length > 0 ? "slot" : null, record.Slot.Length > 0 ? record.Slot : null, record.Slot.Length > 0 ? record.Slot : null,
            session.EnvironmentId.Length > 0 ? session.EnvironmentId : null, "agent", record.Result, null, detail.ToJsonString()));
        tx.Commit();
        return [new CoreMessage { AdminAuditAck = new AdminAuditAck { RecordId = record.RecordId } }];
    }

    /// <summary>Records a connection of an attempt that the slot rule blocked, as Windows recorded it and the agent
    /// matched it to the attempt's processes (RF-029, CA-029.1, DEC-143), once per record id, and acknowledges it.
    /// Only an attempt dispatched to this agent can be named; the record's values are checked as untrusted text
    /// (T-09). A malformed record ends the session; one of an attempt the agent never had is acknowledged and
    /// dropped, so it does not stay in the outbox.</summary>
    private IReadOnlyList<CoreMessage> ConnectionBlocked(AgentSession session, ConnectionBlocked record)
    {
        if (!Guid.TryParse(record.RecordId, out _) || record.Attempt is null || !Guid.TryParse(record.Attempt.AttemptId, out _)
            || !System.Net.IPAddress.TryParse(record.Destination, out var destination) || record.Port > 65535
            || !BlockedProtocolPattern().IsMatch(record.Protocol) || record.Application.Length > 260 || record.Application.Any(char.IsControl))
        {
            session.IsOpen = false;
            byAgent.Remove(session.AgentId);
            return [Rejected.Reject(RejectReason.BadMessage, "malformed blocked connection record")];
        }

        if (audit is null)
        {
            return [];
        }

        var ack = new CoreMessage { ConnectionBlockedAck = new ConnectionBlockedAck { RecordId = record.RecordId } };
        if (attempts.Origin(session.AgentId, Key(record.Attempt)) is not { } origin)
        {
            return [ack];
        }

        using var tx = PlatformDatabase.BeginShared(connection);
        using (var seen = connection.CreateCommand())
        {
            seen.CommandText = "SELECT 1 FROM audit_events WHERE action = 'network.connection_blocked' AND json_extract(detail, '$.record_id') = $id LIMIT 1;";
            seen.Parameters.AddWithValue("$id", record.RecordId);
            if (seen.ExecuteScalar() is not null)
            {
                return [ack];
            }
        }

        var detail = new JsonObject
        {
            ["record_id"] = record.RecordId,
            ["agent_id"] = session.AgentId,
            ["run_id"] = origin.RunId,
            ["step_run_id"] = origin.StepRunId,
            ["step"] = origin.StepNodeId,
            ["destination"] = destination.ToString(),
            ["port"] = record.Port,
            ["protocol"] = record.Protocol,
            ["application"] = record.Application,
            ["process_id"] = record.ProcessId,
            ["blocked_at"] = record.AtUnixMs,
        };
        audit.Append(new AuditEntry("agent", session.AgentId, session.AgentId, "network.connection_blocked", "attempt", record.Attempt.AttemptId,
            origin.StepNodeId, origin.EnvironmentId, "agent", "denied", origin.RunId, detail.ToJsonString()));
        tx.Commit();
        return [ack];
    }

    [GeneratedRegex("^(tcp|udp|[0-9]{1,3})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BlockedProtocolPattern();

    [GeneratedRegex("^agent_admin\\.[a-z_]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex AdminActionPattern();

    private CoreMessage Logs(AgentSession session, LogBatch batch)
    {
        var key = Key(batch.Attempt);
        var stored = attempts.Live(session.AgentId).Contains(key)
            ? logs.Append(key, [.. batch.Lines.Select(l => new AttemptLogLine(
                l.Seq, DateTimeOffset.FromUnixTimeMilliseconds(l.AtUnixMs), Name(l.Level), Name(l.Source), l.Message, l.Truncated))])
            : 0UL;
        return new CoreMessage { LogAck = new LogAck { Attempt = batch.Attempt, StoredThroughSeq = stored } };
    }

    private static string Name(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Warning => "warning",
        LogLevel.Error => "error",
        _ => "info",
    };

    private static string Name(LogSource source) => source switch
    {
        LogSource.Stdout => "stdout",
        LogSource.Stderr => "stderr",
        LogSource.Agent => "agent",
        _ => "step",
    };

    /// <summary>The agent of a certificate fingerprint, or the refusal (T-01; CA-012.1).</summary>
    private (string? Id, string? Environment, HelloOutcome? Refusal, string? EnvironmentId) Agent(string fingerprint, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.id, e.kind, c.revoked_at, c.expires_at, e.id FROM agent_credentials c
            JOIN agents a ON a.id = c.agent_id JOIN environments e ON e.id = a.environment_id
            WHERE c.fingerprint = @fingerprint;
            """;
        command.Parameters.AddWithValue("@fingerprint", fingerprint ?? string.Empty);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return (null, null, Refuse(RejectReason.UnknownAgent, "no agent has this certificate"), null);
        }

        if (!reader.IsDBNull(2) || reader.GetInt64(3) <= now.ToUnixTimeMilliseconds())
        {
            return (null, null, Refuse(RejectReason.CredentialRevoked, "the agent's credential is revoked or expired"), null);
        }

        return (reader.GetString(0), reader.GetString(1), null, reader.GetString(4));
    }

    /// <summary>Changes the agent's status, bumps its version and writes the history row, all in the shared
    /// transaction <paramref name="tx"/>.</summary>
    private void ChangeStatus(SqliteTransaction tx, string agentId, string status, string cause, string extra, params (string Name, object? Value)[] parameters)
    {
        string from;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT status FROM agents WHERE id = @id;";
            read.Parameters.AddWithValue("@id", agentId);
            from = (string)read.ExecuteScalar()!;
        }

        using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText = $"UPDATE agents SET status = @status, {extra}, resource_version = resource_version + 1 WHERE id = @id RETURNING resource_version;";
        update.Parameters.AddWithValue("@status", status);
        update.Parameters.AddWithValue("@id", agentId);
        foreach (var (name, value) in parameters)
        {
            update.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        var version = (long)update.ExecuteScalar()!;
        history.Record(agentId, from, status, cause, version);
    }

    private static HelloOutcome Refuse(RejectReason reason, string detail) => new(null, [Rejected.Reject(reason, detail)], null);

    private static AttemptKey Key(AttemptRef r) => new(r.AttemptId, r.DispatchSeq);

    private static AttemptRef Ref(AttemptKey k) => new() { AttemptId = k.AttemptId, DispatchSeq = k.DispatchSeq };
}
