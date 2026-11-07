using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Vault;
using AutomatRpa.Protocol.Admin.V1;
using Grpc.Core;
using CallerMessage = AutomatRpa.Protocol.Admin.V1.Caller;
using EnrollmentCode = AutomatRpa.Protocol.Admin.V1.EnrollmentCode;
using Status = AutomatRpa.Protocol.Admin.V1.Status;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>What the administration commands work on, given by the host.</summary>
/// <param name="ProductVersion">The core's version.</param>
/// <param name="Vault">The open vault store, or null when the vault is not open in this process.</param>
/// <param name="Maintenance">The core runs in maintenance mode (ADR-013, rule 7).</param>
/// <param name="Agents">Agent credentials, or null when the agent channel does not run in this process.</param>
public sealed record LocalAdminContext(string ProductVersion, VaultStore? Vault, bool Maintenance = false, AgentAdministration? Agents = null);

/// <summary>What the agent commands work on (DEC-94).</summary>
/// <param name="Credentials">The agent credentials of the queue and schedule module.</param>
/// <param name="Revoke">Revokes an agent and ends its open session: the agent channel's
/// <see cref="AgentChannelService.RevokeAsync"/>. False when the agent does not exist.</param>
/// <param name="CoreKeyFingerprint">The fingerprint of the core's TLS key, which goes into every enrollment token
/// so the agent can pin it.</param>
public sealed record AgentAdministration(AgentCredentials Credentials, Func<string, AuditActor, Task<bool>> Revoke, string CoreKeyFingerprint);

/// <summary>The <c>LocalAdmin</c> service, version 1 (ADR-013, RF-018). Authorization and audit happen before
/// and after each method, in <see cref="AdminAuthorization"/>.</summary>
public sealed class LocalAdminService(LocalAdminContext core, ExclusiveCommands exclusive) : LocalAdmin.LocalAdminBase
{
    /// <inheritdoc />
    public override Task<Status> GetStatus(GetStatusRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = (AdminCaller)context.GetHttpContext().Items[AdminAuthorization.CallerKey]!;
        return Task.FromResult(new Status
        {
            ProductVersion = core.ProductVersion,
            VaultOpen = core.Vault is not null,
            Maintenance = core.Maintenance,
            Caller = new CallerMessage
            {
                User = caller.User,
                Sid = caller.Sid,
                Logon = caller.Logon,
                ProcessId = caller.ProcessId,
                SessionId = caller.SessionId,
            },
        });
    }

    /// <inheritdoc />
    public override async Task RotateMasterKey(RotateMasterKeyRequest request, IServerStreamWriter<Progress> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var vault = core.Vault ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "the vault is not open in the core"));
        using var command = exclusive.TryEnter("rotate_master_key")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        await responseStream.WriteAsync(new Progress { Stage = "rotating", Percent = 0 }, context.CancellationToken).ConfigureAwait(false);
        // One transaction, never cancelled half way (ADR-012, decision 4).
        var keyId = await Task.Run(vault.RotateMasterKey, CancellationToken.None).ConfigureAwait(false);
        await responseStream.WriteAsync(new Progress { Stage = "done", Percent = 100, Done = true, Result = keyId }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override Task<EnrollmentCode> CreateEnrollmentCode(CreateEnrollmentCodeRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var agents = Agents();
        var environmentId = agents.Credentials.EnvironmentIdByName(request.Environment)
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "no environment with that name"));
        var code = agents.Credentials.CreateEnrollment(environmentId, Actor(context));
        return Task.FromResult(new EnrollmentCode
        {
            Token = EnrollmentTokens.Format(code.Code, agents.CoreKeyFingerprint),
            ExpiresAtUnixMs = code.ExpiresAt.ToUnixTimeMilliseconds(),
        });
    }

    /// <inheritdoc />
    public override async Task<RevokeAgentResponse> RevokeAgent(RevokeAgentRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var agents = Agents();
        if (string.IsNullOrWhiteSpace(request.AgentId) || !await agents.Revoke(request.AgentId, Actor(context)).ConfigureAwait(false))
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "no agent with that id"));
        }

        return new RevokeAgentResponse();
    }

    private AgentAdministration Agents() =>
        core.Agents ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "the agent channel does not run in the core"));

    /// <summary>The operating-system user of the call, as the domain audit records it (CA-020.5).</summary>
    private static AuditActor Actor(ServerCallContext context)
    {
        var caller = (AdminCaller)context.GetHttpContext().Items[AdminAuthorization.CallerKey]!;
        return new AuditActor("os_user", caller.Sid, caller.User, "cli");
    }
}
