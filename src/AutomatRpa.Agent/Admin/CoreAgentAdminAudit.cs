using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Admin;

/// <summary>Sends the audit records of the agent's local administration channel to the core over the agent
/// protocol (DEC-97, ADR-013 item 9; RF-020, CA-020.5). Each record is written to a durable outbox in the agent's
/// state folder before it is sent, sent at once when a session is open and again at every new session, and dropped
/// only when the core acknowledges it, so a call of the channel is audited even when the core is unreachable or
/// the agent restarts. The records never hold a call's contents, so never a password.</summary>
public sealed class CoreAgentAdminAudit : IAgentAdminAudit
{
    private readonly DurableOutbox<AdminAudit> outbox;
    private readonly TimeProvider clock;
    private readonly TextWriter? log;
    private readonly Lock gate = new();
    private Func<AgentMessage, Task>? send;

    /// <param name="stateDirectory">The agent's state folder; the outbox is its <c>audit-outbox</c> folder.</param>
    /// <param name="clock">The clock of the records' time.</param>
    /// <param name="log">The agent's log, which also gets each record as a line; optional.</param>
    public CoreAgentAdminAudit(string stateDirectory, TimeProvider clock, TextWriter? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        outbox = new DurableOutbox<AdminAudit>(Path.Combine(stateDirectory, "audit-outbox"), ".audit", AdminAudit.Parser);
        this.clock = clock;
        this.log = log;
    }

    /// <summary>The records the core has not acknowledged yet, oldest first.</summary>
    public IReadOnlyList<AdminAudit> Pending() => outbox.Pending();

    /// <inheritdoc />
    public void Record(AgentAdminAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var caller = record.Caller;
        var message = new AdminAudit
        {
            RecordId = Guid.NewGuid().ToString(),
            AtUnixMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
            Action = record.Action,
            Result = record.Result,
            Code = record.Code ?? string.Empty,
            Slot = record.Slot ?? string.Empty,
            OsUser = caller?.User ?? string.Empty,
            OsSid = caller?.Sid ?? string.Empty,
            Logon = caller?.Logon ?? string.Empty,
            ProcessId = caller?.ProcessId ?? 0,
            SessionId = caller?.SessionId ?? 0,
            AdministratorsEnabled = caller?.AdministratorsEnabled ?? false,
            HighIntegrity = caller?.HighIntegrity ?? false,
            System = caller?.System ?? false,
            Remote = caller?.Remote ?? false,
        };
        Func<AgentMessage, Task>? sender;
        lock (gate)
        {
            outbox.Add(message.RecordId, message);
            sender = send;
        }

        if (log is not null)
        {
            new LogAgentAdminAudit(log, clock).Record(record);
        }

        // Best effort now; a record the session does not take goes again at the next session.
        _ = TrySendAsync(sender, message);
    }

    /// <summary>A session opened: sends every pending record on it, and the new ones as they come.</summary>
    public async Task OnSessionAsync(Func<AgentMessage, Task> sessionSend)
    {
        ArgumentNullException.ThrowIfNull(sessionSend);
        lock (gate)
        {
            send = sessionSend;
        }

        foreach (var record in Pending())
        {
            if (!await TrySendAsync(sessionSend, record).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>The session ended: records wait in the outbox for the next one.</summary>
    public void OnSessionEnded()
    {
        lock (gate)
        {
            send = null;
        }
    }

    /// <summary>The core recorded <paramref name="ack"/>'s record: it leaves the outbox.</summary>
    public void Acknowledged(AdminAuditAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        outbox.Remove(ack.RecordId);
    }

    private static async Task<bool> TrySendAsync(Func<AgentMessage, Task>? sender, AdminAudit record)
    {
        if (sender is null)
        {
            return false;
        }

        try
        {
            await sender(new AgentMessage { AdminAudit = record }).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or Grpc.Core.RpcException)
        {
            // The session broke; the record stays in the outbox.
            return false;
        }
    }
}

/// <summary>Work that also carries the audit records of the agent's administration channel on every session
/// (DEC-97), and the blocked connections of attempts (DEC-143): it hands each session to
/// <see cref="CoreAgentAdminAudit"/> and <paramref name="blocked"/> and their acknowledgements back, and
/// everything else to <paramref name="inner"/>.</summary>
public sealed class AuditingWork(IAgentWork inner, CoreAgentAdminAudit audit, Network.BlockedConnectionAudit? blocked = null) : IAgentWork
{
    /// <inheritdoc />
    public IReadOnlyList<AttemptRef> InFlight => inner.InFlight;

    /// <inheritdoc />
    public ulong LastDispatchSeq => inner.LastDispatchSeq;

    /// <inheritdoc />
    public Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation) =>
        inner.OnDispatchAsync(dispatch, leaseValid, send, cancellation);

    /// <inheritdoc />
    public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => inner.OnCancelAsync(cancel, cancellation);

    /// <inheritdoc />
    public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation) => inner.OnResultAckAsync(ack, cancellation);

    /// <inheritdoc />
    public async Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation)
    {
        await inner.OnSessionAsync(send, cancellation).ConfigureAwait(false);
        await audit.OnSessionAsync(send).ConfigureAwait(false);
        if (blocked is not null)
        {
            await blocked.OnSessionAsync(send).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void OnSessionEnded()
    {
        blocked?.OnSessionEnded();
        audit.OnSessionEnded();
        inner.OnSessionEnded();
    }

    /// <inheritdoc />
    public Task OnLeaseLostAsync(CancellationToken cancellation) => inner.OnLeaseLostAsync(cancellation);

    /// <inheritdoc />
    public Task OnAdminAuditAckAsync(AdminAuditAck ack, CancellationToken cancellation)
    {
        audit.Acknowledged(ack);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OnLogAckAsync(LogAck ack, CancellationToken cancellation) => inner.OnLogAckAsync(ack, cancellation);

    /// <inheritdoc />
    public Task OnConnectionBlockedAckAsync(ConnectionBlockedAck ack, CancellationToken cancellation)
    {
        blocked?.Acknowledged(ack);
        return Task.CompletedTask;
    }
}
