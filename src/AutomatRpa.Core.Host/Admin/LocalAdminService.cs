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

    /// <summary>The homologated library catalog (RF-024), or null when this process does not offer it.</summary>
    public AutomatRpa.Core.Catalog.Libraries.LibraryCatalog? Catalog { get; init; }

    /// <summary>Called once a mode change committed, with the added environment, so the running core gives it what
    /// a start gives every environment (its default folder and the standard step types). A failure here never
    /// fails the change.</summary>
    public Action<AutomatRpa.Core.Configuration.InstallationEnvironment>? EnvironmentAdded { get; init; }

    /// <summary>The core's log, for what the channel cannot report in a response.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Backup and restore of the installation (CA-018.4), or null when this process does not offer them.</summary>
    public InstallationBackups? Backups { get; init; }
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

    /// <summary>Largest upload of one operation, in bytes.</summary>
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    /// <inheritdoc />
    public override async Task<CatalogEntries> ApproveCatalogPackages(IAsyncStreamReader<CatalogUpload> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Catalog();
        using var command = exclusive.TryEnter("catalog")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        var folder = catalog.NewUploadFolder();
        try
        {
            var packages = new List<(CatalogPackageHeader Header, string Path)>();
            FileStream? current = null;
            long total = 0;
            try
            {
                while (await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
                {
                    var part = requestStream.Current;
                    if (part.PartCase == CatalogUpload.PartOneofCase.Package)
                    {
                        if (packages.Count >= AutomatRpa.Core.Catalog.Libraries.LibraryCatalog.MaxPackages)
                        {
                            throw Invalid($"an operation has at most {AutomatRpa.Core.Catalog.Libraries.LibraryCatalog.MaxPackages} packages");
                        }

                        Close(current, packages);
                        var path = Path.Combine(folder, packages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        current = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        packages.Add((part.Package, path));
                    }
                    else if (part.PartCase == CatalogUpload.PartOneofCase.Chunk)
                    {
                        if (current is null)
                        {
                            throw Invalid("the bytes of a package come after its header");
                        }

                        total += part.Chunk.Length;
                        if (total > MaxUploadBytes || current.Length + part.Chunk.Length > AutomatRpa.Core.Catalog.Libraries.LibraryCatalog.MaxFileBytes)
                        {
                            throw Invalid("the upload is too large");
                        }

                        part.Chunk.WriteTo(current);
                    }
                }

                Close(current, packages);
                current = null;
            }
            finally
            {
                current?.Dispose();
            }

            if (packages.Count == 0)
            {
                throw Invalid("the upload has no package");
            }

            var actor = Actor(context);
            try
            {
                var entries = await Task.Run(() => catalog.Approve(
                    [.. packages.Select(p => new AutomatRpa.Core.Catalog.Libraries.CatalogPackage(p.Header.Kind, p.Header.FileName, p.Path, p.Header.SourceKind, Empty(p.Header.Source),
                        Empty(p.Header.Name), Empty(p.Header.Version), Empty(p.Header.License), Empty(p.Header.ExpectedSha256)))], actor), CancellationToken.None).ConfigureAwait(false);
                return Describe(entries);
            }
            catch (ArgumentException invalid)
            {
                throw Invalid(Sentence(invalid));
            }
            catch (AutomatRpa.Core.Catalog.Libraries.CatalogRefusedException refused)
            {
                throw Refused(refused);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                core.Log?.Invoke($"could not delete the upload folder {folder}");
            }
        }
    }

    /// <inheritdoc />
    public override Task<ChangeModeResponse> ChangeMode(ChangeModeRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        using var command = exclusive.TryEnter("change_mode")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        AutomatRpa.Core.Configuration.Installation changed;
        AutomatRpa.Core.Configuration.InstallationEnvironment added;
        try
        {
            (changed, added) = setup.ChangeMode(request.Mode, request.Administrator, Actor(context));
        }
        catch (ArgumentException invalid)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, Sentence(invalid)));
        }
        catch (KeyNotFoundException missing)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, missing.Message));
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }

        try
        {
            core.EnvironmentAdded?.Invoke(added);
        }
#pragma warning disable CA1031 // The change committed; what the running core adds next is reported, never undone.
        catch (Exception failed)
#pragma warning restore CA1031
        {
            core.Log?.Invoke($"the {added.Name} environment was added, but preparing it failed until the next start: {failed.Message}");
        }

        return Task.FromResult(new ChangeModeResponse { Mode = changed.Mode, AddedEnvironment = added.Name });
    }

    /// <inheritdoc />
    public override Task<PromotionKeyInfo> CreatePromotionKey(CreatePromotionKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        using var held = exclusive.TryEnter("create_promotion_key")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        try
        {
            var (active, retired) = setup.Promotion.CreateKey(request.Provider, request.KeyName, request.PublicKey.ToByteArray(), Actor(context));
            return Task.FromResult(KeyInfo(setup, active, retired));
        }
        catch (Exception refused) when (refused is ArgumentException or CryptographicException or PlatformNotSupportedException)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, refused.Message));
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<PromotionKeyInfo> GetPromotionKey(GetPromotionKeyRequest request, ServerCallContext context)
    {
        var setup = Setup();
        var active = setup.Promotion.ActiveKey() ?? throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "this installation has no promotion key yet"));
        return Task.FromResult(KeyInfo(setup, active, null));
    }

    /// <inheritdoc />
    public override Task<PromotionOriginInfo> PinPromotionOrigin(PinPromotionOriginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        try
        {
            var origin = setup.Promotion.Pin(request.Name, request.InstallationId, request.PublicKey.ToByteArray(), request.ConfirmedKeyId, Actor(context))
                ?? throw new RpcException(new Grpc.Core.Status(StatusCode.AlreadyExists, "the key is pinned already, or the name or the installation belong to another origin"));
            return Task.FromResult(OriginInfo(origin));
        }
        catch (ArgumentException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<PromotionOrigins> ListPromotionOrigins(ListPromotionOriginsRequest request, ServerCallContext context)
    {
        var list = new PromotionOrigins();
        list.Origins.AddRange(Setup().Promotion.Origins().Select(OriginInfo));
        return Task.FromResult(list);
    }

    /// <inheritdoc />
    public override Task<UnpinPromotionKeyResponse> UnpinPromotionKey(UnpinPromotionKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(request.KeyId) || !Setup().Promotion.Unpin(request.KeyId, Actor(context)))
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "no origin has this key pinned"));
        }

        return Task.FromResult(new UnpinPromotionKeyResponse());
    }

    private static PromotionKeyInfo KeyInfo(CoreSetup setup, AutomatRpa.Core.Promotion.PromotionKey key, string? retired)
    {
        var current = setup.Current();
        return new PromotionKeyInfo
        {
            KeyId = key.KeyId,
            Provider = key.Provider,
            PublicKey = Google.Protobuf.ByteString.CopyFrom(key.PublicKey),
            InstallationId = current?.Id ?? string.Empty,
            InstallationName = current?.Name ?? string.Empty,
            RetiredKeyId = retired ?? string.Empty,
        };
    }

    private static PromotionOriginInfo OriginInfo(AutomatRpa.Core.Promotion.PromotionOrigin origin)
    {
        var info = new PromotionOriginInfo { Name = origin.Name, InstallationId = origin.InstallationId };
        info.Keys.AddRange(origin.Keys.Select(k => new PromotionOriginKey { KeyId = k.KeyId, Active = k.Active }));
        return info;
    }

    /// <inheritdoc />
    public override Task<SelfApproval> GetSelfApproval(GetSelfApprovalRequest request, ServerCallContext context)
    {
        try
        {
            return Task.FromResult(new SelfApproval { Allowed = Setup().SelfApproval() });
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<SelfApproval> SetSelfApproval(SelfApproval request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        try
        {
            setup.SetSelfApproval(request.Allowed, Actor(context));
            return Task.FromResult(new SelfApproval { Allowed = setup.SelfApproval() });
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<AuditRetention> GetAuditRetention(GetAuditRetentionRequest request, ServerCallContext context)
    {
        try
        {
            return Task.FromResult(new AuditRetention { Days = (uint)(Setup().AuditRetention() ?? 0) });
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<AuditRetention> SetAuditRetention(AuditRetention request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        try
        {
            setup.SetAuditRetention(request.Days == 0 ? null : checked((int)request.Days), Actor(context));
            return Task.FromResult(new AuditRetention { Days = (uint)(setup.AuditRetention() ?? 0) });
        }
        catch (Exception invalid) when (invalid is ArgumentException or OverflowException)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, "the audit trail keeps its records for at least 30 days, or every record with 0"));
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<DirectorySettings> GetDirectory(GetDirectoryRequest request, ServerCallContext context)
    {
        try
        {
            return Task.FromResult(Message(Setup().Directory()));
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    /// <inheritdoc />
    public override Task<DirectorySettings> SetDirectory(DirectorySettings request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var setup = Setup();
        try
        {
            setup.SetDirectory(request.Hosts.Count == 0 ? null
                : new AutomatRpa.Core.Configuration.DirectorySettings([.. request.Hosts], request.Port == 0 ? 636 : checked((int)request.Port), request.BaseDn, request.Domain), Actor(context));
            return Task.FromResult(Message(setup.Directory()));
        }
        catch (Exception invalid) when (invalid is ArgumentException or OverflowException)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.InvalidArgument, invalid.Message));
        }
        catch (InvalidOperationException refused)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Message));
        }
    }

    private static DirectorySettings Message(AutomatRpa.Core.Configuration.DirectorySettings? settings)
    {
        var message = new DirectorySettings();
        if (settings is not null)
        {
            message.Hosts.AddRange(settings.Hosts);
            message.Port = (uint)settings.Port;
            message.BaseDn = settings.BaseDn;
            message.Domain = settings.Domain;
        }

        return message;
    }

    /// <inheritdoc />
    public override Task<RemoveCatalogEntryResponse> RemoveCatalogEntry(RemoveCatalogEntryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return Catalog().Remove(request.Kind, request.Name, request.Version, Actor(context))
                ? Task.FromResult(new RemoveCatalogEntryResponse())
                : throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "no catalog entry with that kind, name and version"));
        }
        catch (AutomatRpa.Core.Catalog.Libraries.CatalogRefusedException refused)
        {
            throw Refused(refused);
        }
    }

    /// <inheritdoc />
    public override Task<CatalogEntries> ListCatalog(ListCatalogRequest request, ServerCallContext context) =>
        Task.FromResult(Describe(Catalog().Entries()));

    /// <inheritdoc />
    public override async Task<ImportCatalogVulnerabilitiesResponse> ImportCatalogVulnerabilities(IAsyncStreamReader<VulnerabilityBatch> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Catalog();
        var actor = Actor(context);
        uint advisories = 0;
        uint matches = 0;
        while (await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
        {
            var batch = requestStream.Current;
            try
            {
                matches += (uint)catalog.ImportVulnerabilities([.. batch.Advisories], batch.Source, actor).Count;
            }
            catch (ArgumentException invalid)
            {
                throw Invalid(Sentence(invalid));
            }

            advisories += (uint)batch.Advisories.Count;
        }

        return new ImportCatalogVulnerabilitiesResponse { Advisories = advisories, Matches = matches };
    }

    private static void Close(FileStream? current, List<(CatalogPackageHeader Header, string Path)> packages)
    {
        if (current is null)
        {
            return;
        }

        var size = current.Length;
        current.Flush(flushToDisk: true);
        current.Dispose();
        var header = packages[^1].Header;
        if (header.Size != (ulong)size)
        {
            throw Invalid($"'{header.FileName}' announced {header.Size} bytes and sent {size}");
        }
    }

    private static string? Empty(string text) => text.Length == 0 ? null : text;

    /// <summary>The size of a chunk of a backup on the channel.</summary>
    public const int BackupChunkBytes = 1024 * 1024;

    /// <inheritdoc />
    public override async Task CreateBackup(CreateBackupRequest request, IServerStreamWriter<BackupPart> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var backups = Backups();
        using var command = exclusive.TryEnter("create_backup")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        var folder = backups.NewWorkFolder("backup");
        try
        {
            string path;
            BackupInfo info;
            try
            {
                (path, info) = await Task.Run(() => backups.Create(folder, core.Vault), CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException notSetUp)
            {
                throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, notSetUp.Message));
            }

            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BackupChunkBytes, useAsync: true))
            {
                var buffer = new byte[BackupChunkBytes];
                int read;
                while ((read = await file.ReadAsync(buffer, context.CancellationToken).ConfigureAwait(false)) > 0)
                {
                    await responseStream.WriteAsync(new BackupPart { Chunk = Google.Protobuf.ByteString.CopyFrom(buffer, 0, read) }, context.CancellationToken).ConfigureAwait(false);
                }
            }

            await responseStream.WriteAsync(new BackupPart
            {
                Summary = new BackupSummary
                {
                    BackupId = info.BackupId,
                    CreatedAtUnixMs = info.CreatedAt.ToUnixTimeMilliseconds(),
                    InstallationId = info.InstallationId,
                    InstallationName = info.InstallationName,
                    Size = info.Size,
                    Sha256 = info.Sha256,
                    Files = (uint)info.Files,
                },
            }, context.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteFolder(folder);
        }
    }

    /// <inheritdoc />
    public override async Task<RestoreBackupResponse> RestoreBackup(IAsyncStreamReader<RestoreUpload> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var backups = Backups();
        if (!core.Maintenance)
        {
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition,
                "a restore runs in maintenance mode only: stop the core and start it with --maintenance (ADR-013, rule 7)"));
        }

        using var command = exclusive.TryEnter("restore_backup")
            ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, $"another exclusive command is running: {exclusive.Running}"));
        var folder = backups.NewWorkFolder("restore");
        byte[]? key = null;
        try
        {
            var replace = false;
            var path = Path.Combine(folder, "backup.zip");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BackupChunkBytes, useAsync: true))
            {
                long total = 0;
                while (await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
                {
                    var part = requestStream.Current;
                    if (part.PartCase == RestoreUpload.PartOneofCase.Header)
                    {
                        if (key is not null || total > 0)
                        {
                            throw Invalid("the header of a restore comes once, first");
                        }

                        key = GC.AllocateUninitializedArray<byte>(part.Header.RecoveredMasterKey.Length, pinned: true);
                        part.Header.RecoveredMasterKey.Span.CopyTo(key);
                        replace = part.Header.Replace;
                    }
                    else if (part.PartCase == RestoreUpload.PartOneofCase.Chunk)
                    {
                        if (key is null)
                        {
                            throw Invalid("the bytes of a backup come after the header");
                        }

                        total += part.Chunk.Length;
                        if (total > InstallationBackups.MaxBackupBytes)
                        {
                            throw Invalid("the backup is too large");
                        }

                        await file.WriteAsync(part.Chunk.Memory, context.CancellationToken).ConfigureAwait(false);
                    }
                }

                await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (key is null)
            {
                throw Invalid("the restore has no header");
            }

            var actor = Actor(context);
            BackupInfo info;
            try
            {
                var recovered = key;
                info = await Task.Run(() => backups.Stage(path, recovered, replace, actor), CancellationToken.None).ConfigureAwait(false);
            }
            catch (BackupRefusedException refused)
            {
                throw Invalid(refused.Message);
            }
            catch (VaultException vault)
            {
                throw Invalid(vault.Message);
            }
            catch (InvalidOperationException setUp)
            {
                throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, setUp.Message));
            }

            core.Log?.Invoke($"the backup {info.BackupId} of the installation {info.InstallationId} is staged: it replaces the data folder's at the next start of the core");
            return new RestoreBackupResponse
            {
                BackupId = info.BackupId,
                CreatedAtUnixMs = info.CreatedAt.ToUnixTimeMilliseconds(),
                InstallationId = info.InstallationId,
                InstallationName = info.InstallationName,
            };
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            DeleteFolder(folder);
        }
    }

    private InstallationBackups Backups() =>
        core.Backups ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "backup and restore are not available in this process"));

    private void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception kept) when (kept is IOException or UnauthorizedAccessException)
        {
            core.Log?.Invoke($"could not delete the work folder {folder}: {kept.Message}");
        }
    }

    private static RpcException Invalid(string message) => new(new Grpc.Core.Status(StatusCode.InvalidArgument, message));

    private static RpcException Refused(AutomatRpa.Core.Catalog.Libraries.CatalogRefusedException refused) =>
        new(new Grpc.Core.Status(StatusCode.FailedPrecondition, refused.Missing.Count == 0 ? refused.Message : refused.Message + ": " + string.Join("; ", refused.Missing)));

    private static CatalogEntries Describe(IEnumerable<AutomatRpa.Core.Catalog.Libraries.CatalogEntry> entries)
    {
        var response = new CatalogEntries();
        foreach (var entry in entries)
        {
            var info = new CatalogEntryInfo
            {
                Id = entry.Id,
                Kind = entry.Kind,
                Name = entry.Name,
                Version = entry.Version,
                Sha256 = entry.Sha256,
                License = entry.License ?? string.Empty,
                SourceKind = entry.SourceKind,
                Source = entry.Source ?? string.Empty,
                ApprovedBy = entry.ApprovedBy,
                ApprovedAtUnixMs = entry.ApprovedAt.ToUnixTimeMilliseconds(),
            };
            info.DependsOn.AddRange(entry.DependsOn);
            info.Vulnerabilities.AddRange(entry.Vulnerabilities.Select(v => new CatalogVulnerabilityInfo
            {
                AdvisoryId = v.AdvisoryId,
                Severity = v.Severity,
                Summary = v.Summary ?? string.Empty,
                Source = v.Source,
            }));
            response.Entries.Add(info);
        }

        return response;
    }

    private AutomatRpa.Core.Catalog.Libraries.LibraryCatalog Catalog() =>
        core.Catalog ?? throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "the catalog is not available in this process"));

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
