using System.Text;
using AutomatRpa.Protocol.Admin.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;
using CallerMessage = AutomatRpa.Protocol.Admin.V1.Caller;
using Status = Grpc.Core.Status;

namespace AutomatRpa.Agent.Admin;

/// <summary>One audit record of the agent's channel (ADR-013, rule 4; CA-020.5): who, what, the slot it named and
/// how it ended. Never the message contents, so never a password.</summary>
/// <param name="Caller">The caller, or null when the transport gave none.</param>
/// <param name="Action">A stable code: <c>agent_admin.</c> and the method in snake case.</param>
/// <param name="Result"><c>allowed</c>, <c>denied</c> or <c>failed</c>.</param>
/// <param name="Code">The gRPC status of a call that did not complete; null otherwise.</param>
/// <param name="Slot">The slot the call named, or null.</param>
public sealed record AgentAdminAuditRecord(AgentAdminCaller? Caller, string Action, string Result, string? Code, string? Slot);

/// <summary>Where the agent's channel writes its audit records. DEC-97 sends them to the core over the agent
/// protocol; until that message exists the host writes them to the agent's log.</summary>
public interface IAgentAdminAudit
{
    /// <summary>Records <paramref name="record"/>.</summary>
    void Record(AgentAdminAuditRecord record);
}

/// <summary>Writes each audit record as one line of the agent's log.</summary>
public sealed class LogAgentAdminAudit(TextWriter log, TimeProvider clock) : IAgentAdminAudit
{
    /// <inheritdoc />
    public void Record(AgentAdminAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var caller = record.Caller is { } c ? $"{c.User} ({c.Sid}), logon {c.Logon}, process {c.ProcessId}" : "unknown caller";
        var line = $"{clock.GetUtcNow():O} audit {record.Action} {record.Result}{(record.Code is null ? string.Empty : " " + record.Code)}"
            + $"{(record.Slot is null ? string.Empty : " slot " + record.Slot)} by {caller}";
        lock (log)
        {
            log.WriteLine(line);
        }
    }
}

/// <summary>Authorizes and audits every call of the agent's channel, as the core's channel does (ADR-013, rules 3
/// and 4): the caller comes from the transport, a refused caller gets PERMISSION_DENIED before the method runs,
/// and every call leaves one audit record.</summary>
/// <para>A failure that is not an answer of the method reaches the client only as "Exception was thrown by
/// handler", so it goes to the agent's log with the action, never with the request (RNF-006, RF-011).</para>
public sealed class AgentAdminAuthorization(IAgentAdminCallerSource callers, IAgentAdminAudit audit, AgentAdminOptions options) : Interceptor
{
    /// <summary>The key under which the authorized caller is kept in the call's <c>HttpContext.Items</c>.</summary>
    public const string CallerKey = "automatrpa.agent_admin.caller";

    /// <inheritdoc />
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        var action = Action(context.Method);
        var slot = request switch
        {
            StageSlotPasswordRequest stage => stage.Slot,
            CommitSlotPasswordRequest commit => commit.Slot,
            _ => null,
        };
        var http = context.GetHttpContext();
        var caller = callers.Read(http);
        if (caller is null || !caller.Allowed)
        {
            audit.Record(new AgentAdminAuditRecord(caller, action, "denied", null, slot));
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                "local administration of the agent needs an administrator of this server with an elevated token, or SYSTEM (run the terminal as administrator)"));
        }

        http.Items[CallerKey] = caller;
        try
        {
            var response = await continuation(request, context).ConfigureAwait(false);
            audit.Record(new AgentAdminAuditRecord(caller, action, "allowed", null, slot));
            return response;
        }
        catch (Exception error)
        {
            audit.Record(new AgentAdminAuditRecord(caller, action, "failed", error is RpcException rpc ? rpc.StatusCode.ToString() : "internal", slot));
            if (error is not RpcException)
            {
                options.Log?.Invoke($"{action} failed on an unexpected error: {error}");
            }

            throw;
        }
    }

    /// <summary>agent_admin. and the method name in snake case.</summary>
    public static string Action(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var name = method[(method.LastIndexOf('/') + 1)..];
        var text = new StringBuilder("agent_admin.");
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                text.Append('_');
            }

            text.Append(char.ToLowerInvariant(name[i]));
        }

        return text.ToString();
    }
}

/// <summary>The <c>AgentAdmin</c> service (ADR-013, item 9; DEC-97). Authorization and audit happen in
/// <see cref="AgentAdminAuthorization"/>.</summary>
public sealed class AgentAdminService(AgentAdminOptions options) : AgentAdmin.AgentAdminBase
{
    /// <inheritdoc />
    public override Task<AgentStatus> GetAgentStatus(GetAgentStatusRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = (AgentAdminCaller)context.GetHttpContext().Items[AgentAdminAuthorization.CallerKey]!;
        var status = new AgentStatus
        {
            ProductVersion = options.ProductVersion,
            Caller = new CallerMessage { User = caller.User, Sid = caller.Sid, Logon = caller.Logon, ProcessId = caller.ProcessId, SessionId = caller.SessionId },
        };
        foreach (var slot in options.Passwords.Slots.Order(StringComparer.OrdinalIgnoreCase))
        {
            var (has, pending) = options.Passwords.State(slot);
            status.Slots.Add(new SlotStatus { Name = slot, HasPassword = has, RotationPending = pending });
        }

        status.Drain = DrainState();
        return Task.FromResult(status);
    }

    /// <inheritdoc />
    public override Task<DrainState> SetDraining(SetDrainingRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (options.Drain is not { } drain)
        {
            throw new RpcException(new Status(StatusCode.Unimplemented, "this agent runs no attempts, so it has nothing to drain"));
        }

        drain.Draining = request.Draining;
        options.Log?.Invoke(request.Draining ? "drain started: new dispatches are refused until the agent restarts or the drain ends" : "drain ended");
        return Task.FromResult(DrainState());
    }

    private DrainState DrainState() =>
        options.Drain is { } drain ? new DrainState { Draining = drain.Draining, InFlight = (uint)Math.Max(0, drain.InFlight) } : new DrainState();

    /// <inheritdoc />
    public override Task<AgentNetworkAllowlist> GetNetworkAllowlist(GetNetworkAllowlistRequest request, ServerCallContext context)
    {
        if (options.Network?.Latest is not { } latest)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                "the agent has not received the environment's allowed list from the core yet: start the agent and let it connect"));
        }

        var answer = new AgentNetworkAllowlist { Digest = latest.List.Digest, ReceivedAt = latest.At.ToUnixTimeMilliseconds() };
        answer.Destinations.AddRange(latest.List.Destinations.Select(d => new AgentAllowedDestination { Host = d.Host, Port = d.Port }));
        answer.Slots.AddRange(options.Passwords.Slots.Order(StringComparer.OrdinalIgnoreCase));
        return Task.FromResult(answer);
    }

    /// <inheritdoc />
    public override Task<StageSlotPasswordResponse> StageSlotPassword(StageSlotPasswordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var slot = Known(request.Slot);
        if (request.Password.Length < MinimumPasswordLength)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"a slot password has at least {MinimumPasswordLength} characters"));
        }

        try
        {
            options.Passwords.Stage(slot, request.Password);
        }
        catch (Exception e) when (e is not RpcException)
        {
            throw new RpcException(new Status(StatusCode.Internal, $"the agent could not store the password: {e.GetType().Name}: {e.Message}"));
        }
        return Task.FromResult(new StageSlotPasswordResponse());
    }

    /// <inheritdoc />
    public override Task<CommitSlotPasswordResponse> CommitSlotPassword(CommitSlotPasswordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var slot = Known(request.Slot);
        if (!options.Passwords.State(slot).HasPassword)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, $"the slot {slot} has no password in the agent's store"));
        }

        bool committed;
        try
        {
            committed = options.Passwords.Commit(slot);
        }
        catch (Exception e) when (e is not RpcException)
        {
            // The caller is a local administrator: the reason helps them, and it never holds a password.
            throw new RpcException(new Status(StatusCode.Internal, $"the commit failed: {e.GetType().Name}: {e.Message}"));
        }

        if (!committed)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                $"the account {slot} does not take the staged password; the previous one still logs it on"));
        }

        return Task.FromResult(new CommitSlotPasswordResponse());
    }

    /// <inheritdoc />
    public override async Task<EnrollAgentResponse> EnrollAgent(EnrollAgentRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var enrollment = options.Enrollment
            ?? throw new RpcException(new Status(StatusCode.Unimplemented, "this agent does not enroll through its local channel"));
        if (enrollment.Enrolled)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "the agent is already enrolled"));
        }

        if (!Uri.TryCreate(request.CoreUrl, UriKind.Absolute, out var core) || core.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(request.Name))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "the core address must be https://host:port and the agent needs a name"));
        }

        try
        {
            var (agentId, environment) = await enrollment.EnrollAsync(core, request.Token, request.Name, context.CancellationToken).ConfigureAwait(false);
            return new EnrollAgentResponse { AgentId = agentId, Environment = environment };
        }
        catch (AutomatRpa.Agent.Credentials.CredentialException e)
        {
            // The reason comes from the agent's credential code and never holds the code itself.
            throw new RpcException(new Status(StatusCode.FailedPrecondition, e.Message));
        }
    }

    /// <summary>The shortest password the agent stores: the CLI generates 40 characters (SlotProvisioning).</summary>
    public const int MinimumPasswordLength = 20;

    private string Known(string slot) =>
        options.Passwords.Slots.FirstOrDefault(s => string.Equals(s, slot, StringComparison.OrdinalIgnoreCase))
        ?? throw new RpcException(new Status(StatusCode.NotFound, "no slot with that name on this agent"));
}

/// <summary>What the agent's channel works on.</summary>
/// <param name="ProductVersion">The agent's version.</param>
/// <param name="Passwords">The slot passwords.</param>
/// <param name="Enrollment">Enrolls the agent from its own process (DEC-115), or null where the channel does not.</param>
public sealed record AgentAdminOptions(string ProductVersion, ISlotPasswords Passwords, IAgentEnrollment? Enrollment = null)
{
    /// <summary>The agent's log, for a failure the channel cannot report in a response.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>The latest allowed network destinations from the core (RF-029), or null.</summary>
    public AutomatRpa.Agent.Connection.NetworkAllowlistCache? Network { get; init; }

    /// <summary>The agent's local drain for an update (RNF-010, DEC-149), or null where the agent runs no attempts.</summary>
    public AutomatRpa.Agent.Attempts.AgentDrain? Drain { get; init; }
}

/// <summary>The enrollment the agent's channel runs inside the agent's process, so the key belongs to the
/// agent service's account (DEC-94, DEC-115).</summary>
public interface IAgentEnrollment
{
    /// <summary>Whether the agent holds a credential already.</summary>
    bool Enrolled { get; }

    /// <summary>Enrolls with the core and returns the agent's id and environment.</summary>
    /// <exception cref="AutomatRpa.Agent.Credentials.CredentialException">The core refused or did not answer.</exception>
    Task<(string AgentId, string Environment)> EnrollAsync(Uri core, string token, string name, CancellationToken cancellation);
}
