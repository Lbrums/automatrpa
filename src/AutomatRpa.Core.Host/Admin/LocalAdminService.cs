using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Host.Setup;
using AutomatRpa.Core.Scheduling.Agents;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
public sealed record LocalAdminContext(string ProductVersion, VaultStore? Vault, bool Maintenance = false, AgentAdministration? Agents = null)
{
    /// <summary>The open vault store; the initial setup opens it in a running core.</summary>
    public VaultStore? Vault { get; set; } = Vault;

    /// <summary>Agent credentials; set when the agent channel starts in a running core.</summary>
    public AgentAdministration? Agents { get; set; } = Agents;

    /// <summary>The initial setup and the TLS certificate, or null when this process does not offer them.</summary>
    public CoreSetup? Setup { get; init; }

    /// <summary>Called once the initial setup is done, so the core starts operating without a restart. It gets
    /// the result and opens the vault and the agent channel. A failure here never fails the setup call.</summary>
    public Func<SetupResult, Task>? Configured { get; init; }

    /// <summary>The core's log, for what the channel cannot report in a response.</summary>
    public Action<string>? Log { get; init; }
}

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
        var installation = core.Setup?.Current();
        return Task.FromResult(new Status
        {
            ProductVersion = core.ProductVersion,
            VaultOpen = core.Vault is not null,
            Maintenance = core.Maintenance,
            Configured = installation is not null,
            InstallationId = installation?.Id ?? string.Empty,
            InstallationMode = installation?.Mode ?? string.Empty,
            TlsKeyFingerprint = core.Setup?.TlsKeyFingerprint() ?? string.Empty,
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

    /// <inheritdoc />
    public override async Task<InitialSetupResponse> InitialSetup(InitialSetupRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        using var command = exclusive.TryEnter("initial_setup")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        var password = request.AdminPassword.ToCharArray();
        var passphrase = request.RecoveryPassphrase.ToCharArray();
        try
        {
            var certificate = Certificate(request.Tls);
            var info = Describe(certificate);
            SetupResult result;
            try
            {
                // Key generation and the password hash take about a second: off the request thread.
                result = await Task.Run(() => setup.Run(
                    new SetupInput(request.InstallationName, request.Mode, request.AdminUsername, request.AdminDisplayName, password, passphrase, certificate),
                    Actor(context)), CancellationToken.None).ConfigureAwait(false);
            }
            catch (ArgumentException invalid)
            {
                throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, Sentence(invalid)));
            }
            catch (InvalidOperationException done)
            {
                throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, done.Message));
            }


            var response = new InitialSetupResponse
            {
                InstallationId = result.Installation.Id,
                AdminUserId = result.AdminUserId,
                VaultId = result.VaultId,
                RecoveryKeyFile = Google.Protobuf.ByteString.CopyFrom(result.RecoveryKeyFile),
                Tls = info,
            };
            response.Environments.AddRange(result.Installation.Environments.Select(e => e.Name));

            // The setup is committed and the response holds the only copy of the recovery key (ADR-012, decision
            // 3): the start of operation never fails the call. When it cannot start now (a port in use, say), the
            // core says so in its log and starts operating at its next start.
            if (core.Configured is not null)
            {
                try
                {
                    await core.Configured(result).ConfigureAwait(false);
                }
                catch (Exception notOperating) when (notOperating is not OutOfMemoryException)
                {
                    core.Log?.Invoke($"the installation is set up, but the core could not start operating: {notOperating.Message}; it starts at the next start of the service");
                }
            }

            return response;
        }
        finally
        {
            Array.Clear(password);
            Array.Clear(passphrase);
        }
    }

    /// <inheritdoc />
    public override Task<TlsCertificate> SetTlsCertificate(SetTlsCertificateRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        using var certificate = Certificate(request.Tls);
        try
        {
            setup.ReplaceCertificate(certificate, Actor(context));
        }
        catch (InvalidOperationException notSetUp)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, notSetUp.Message));
        }

        return Task.FromResult(Describe(certificate));
    }

    private CoreSetup Setup() =>
        core.Setup ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "the initial setup is not available in this process"));

    private static X509Certificate2 Certificate(TlsCertificateSource? source)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            switch (source?.SourceCase)
            {
                case TlsCertificateSource.SourceOneofCase.Pkcs12:
                    var data = source.Pkcs12.Data.ToByteArray();
                    try
                    {
                        return CoreCertificateStore.FromPkcs12(data, source.Pkcs12.Password, now);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(data);
                    }

                case TlsCertificateSource.SourceOneofCase.SelfSigned:
                    return CoreCertificateStore.SelfSigned([.. source.SelfSigned.Names], now);
                default:
                    throw new ArgumentException("the TLS certificate is missing: give a PKCS#12 file or the names of a self-signed one");
            }
        }
        catch (ArgumentException invalid)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, Sentence(invalid)));
        }
    }

    private static TlsCertificate Describe(X509Certificate2 certificate) => new()
    {
        KeyFingerprint = AutomatRpa.Abstractions.CertificateFingerprints.Of(certificate),
        Subject = certificate.Subject,
        NotAfterUnixMs = new DateTimeOffset(certificate.NotAfter.ToUniversalTime()).ToUnixTimeMilliseconds(),
        SelfSigned = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData),
    };

    /// <summary>The message of an argument exception without the parameter name .NET appends.</summary>
    private static string Sentence(ArgumentException error)
    {
        var cut = error.Message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return cut > 0 ? error.Message[..cut] : error.Message;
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
