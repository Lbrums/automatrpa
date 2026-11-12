using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Agent.Credentials;

/// <summary>One credential of the agent: the name of its key in the machine key store, the certificate of that key
/// and when the core said it expires. Nothing here is secret: the private key never leaves the store.</summary>
public sealed record StoredCredential(string KeyName, string Certificate, long IssuedAtUnixMs, long ExpiresAtUnixMs)
{
    /// <summary>The certificate's DER bytes.</summary>
    [JsonIgnore]
    public byte[] CertificateBytes => Convert.FromBase64String(Certificate);
}

/// <summary>What the agent knows about its enrollment (DEC-94), kept in <c>credential.json</c> in its state
/// folder: who it is, the core it trusts, its current credential and, between a renewal and the first connection
/// with it, the next one.</summary>
public sealed record CredentialState(string AgentId, string Environment, Uri Core, string CoreKeyFingerprint, StoredCredential Current, StoredCredential? Next = null);

/// <summary>Why an enrollment or a renewal did not happen.</summary>
public sealed class CredentialException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The agent's side of DEC-94: enrollment with a one-time code and a key the agent creates on its own
/// server (rules 1 to 3), and renewal with a new key and its proof of possession once a third of the validity is
/// left (rule 5). The core revokes the old credential the first time the agent connects with the new one, so the
/// agent keeps both until it has: <see cref="Promote()"/> then deletes the old key.</summary>
/// <remarks>The state file is written to a new file, flushed and renamed over the old one, so a crash leaves
/// either the old or the new state. A key created for a step that then fails is deleted.</remarks>
public sealed class AgentCredentialManager(string stateDirectory, IMachineKeyStore keys, TimeProvider clock)
{
    private const string StateFile = "credential.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly string path = Path.Combine(stateDirectory, StateFile);
    private readonly Lock gate = new();

    /// <summary>The saved state, or null before the enrollment.</summary>
    public CredentialState? State
    {
        get
        {
            lock (gate)
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<CredentialState>(File.ReadAllBytes(path), Json) : null;
            }
        }
    }

    /// <summary>The certificate the agent connects with: the next one when a renewal is waiting for its first
    /// connection, the current one otherwise.</summary>
    /// <exception cref="CredentialException">The agent is not enrolled, or its key is gone.</exception>
    public X509Certificate2 ConnectionCertificate()
    {
        var state = State ?? throw new CredentialException("the agent is not enrolled");
        var credential = state.Next ?? state.Current;
        return keys.Open(credential.KeyName, credential.CertificateBytes)
            ?? throw new CredentialException($"the agent's key '{credential.KeyName}' is missing from the machine key store");
    }

    /// <summary>Enrolls this agent with <paramref name="token"/>, the text the administrator copied from the core's
    /// server (DEC-94, rule 1): a new key is created, the core is reached only if its key has the token's
    /// fingerprint, and the code becomes this agent.</summary>
    /// <param name="core">The core's agent endpoint.</param>
    /// <param name="token">The enrollment token. A secret until it is used: never logged, never an argument.</param>
    /// <param name="name">The agent's name in its environment.</param>
    /// <param name="agentVersion">This build's version.</param>
    /// <param name="cancellation">Cancels the call.</param>
    /// <exception cref="CredentialException">Already enrolled, a malformed token, or the core refused.</exception>
    public async Task<CredentialState> EnrollAsync(Uri core, string token, string name, string agentVersion, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (State is not null)
        {
            throw new CredentialException("the agent is already enrolled");
        }

        if (!EnrollmentTokens.TryParse(token, out var code, out var pinnedCore))
        {
            throw new CredentialException("the enrollment token is not valid");
        }

        var keyName = NewKeyName();
        var certificate = keys.Create(keyName, name);
        try
        {
            using (certificate)
            {
                var response = await Call(core, pinnedCore, certificate, client =>
                    client.EnrollAsync(new EnrollRequest { Code = code, Name = name, AgentVersion = agentVersion }, cancellationToken: cancellation).ResponseAsync,
                    "the core refused the enrollment (the code may be unknown, used or expired, or the name taken)").ConfigureAwait(false);
                var state = new CredentialState(response.AgentId, response.Environment, core, pinnedCore,
                    new StoredCredential(keyName, Convert.ToBase64String(certificate.RawData), clock.GetUtcNow().ToUnixTimeMilliseconds(), response.ExpiresAtUnixMs));
                Save(state);
                return state;
            }
        }
        catch
        {
            keys.Delete(keyName);
            throw;
        }
    }

    /// <summary>True when a third of the current credential's validity or less is left and no renewal is waiting
    /// (DEC-94, rule 5).</summary>
    public bool RenewalDue()
    {
        var state = State;
        if (state is null || state.Next is not null)
        {
            return false;
        }

        var validity = state.Current.ExpiresAtUnixMs - state.Current.IssuedAtUnixMs;
        return state.Current.ExpiresAtUnixMs - clock.GetUtcNow().ToUnixTimeMilliseconds() <= validity / 3;
    }

    /// <summary>Renews the credential on a connection authenticated with the current one: a new key, its
    /// certificate and its signature over <see cref="RenewalProof.Data"/>. The new credential is kept as the next
    /// one; the agent should then connect again with <see cref="ConnectionCertificate"/>.</summary>
    /// <exception cref="CredentialException">Not enrolled, a renewal already waits, or the core refused. A failed
    /// renewal is tried again later, until the credential expires.</exception>
    public async Task<CredentialState> RenewAsync(CancellationToken cancellation = default)
    {
        var state = State ?? throw new CredentialException("the agent is not enrolled");
        if (state.Next is not null)
        {
            throw new CredentialException("a renewed credential is waiting for its first connection");
        }

        using var current = keys.Open(state.Current.KeyName, state.Current.CertificateBytes)
            ?? throw new CredentialException($"the agent's key '{state.Current.KeyName}' is missing from the machine key store");
        var keyName = NewKeyName();
        var next = keys.Create(keyName, current.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
        try
        {
            using (next)
            {
                byte[] proof;
                using (var key = next.GetECDsaPrivateKey() ?? throw new CredentialException("the new key is not an ECDSA key"))
                {
                    proof = key.SignData(RenewalProof.Data(state.AgentId, CertificateFingerprints.Of(current)), HashAlgorithmName.SHA256);
                }

                var response = await Call(state.Core, state.CoreKeyFingerprint, current, client => client.RenewCredentialAsync(
                    new RenewCredentialRequest { Certificate = ByteString.CopyFrom(next.RawData), Proof = ByteString.CopyFrom(proof) },
                    cancellationToken: cancellation).ResponseAsync, "the core refused the renewal").ConfigureAwait(false);
                var renewed = state with
                {
                    Next = new StoredCredential(keyName, Convert.ToBase64String(next.RawData), clock.GetUtcNow().ToUnixTimeMilliseconds(), response.ExpiresAtUnixMs),
                };
                Save(renewed);
                return renewed;
            }
        }
        catch
        {
            keys.Delete(keyName);
            throw;
        }
    }

    /// <summary>The agent has a session opened with the next credential, so the core revoked the old one (DEC-94,
    /// rule 5): the next becomes the current and the old key is deleted. Nothing happens without a next one.</summary>
    public void Promote()
    {
        lock (gate)
        {
            var state = State;
            if (state?.Next is not { } next)
            {
                return;
            }

            Save(state with { Current = next, Next = null });
            keys.Delete(state.Current.KeyName);
        }
    }

    /// <summary>Promotes the next credential only when <paramref name="connectedWith"/>, the fingerprint of the
    /// certificate the session was opened with, is the next credential's: a session opened with the current key
    /// while a renewal was being saved proves nothing about the new one, and the old key must stay until the core
    /// accepted the new one (DEC-94, rule 5).</summary>
    /// <returns>True when the next credential became the current one.</returns>
    public bool Promote(string connectedWith)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectedWith);
        lock (gate)
        {
            if (State?.Next is not { } next)
            {
                return false;
            }

            using (var certificate = X509CertificateLoader.LoadCertificate(next.CertificateBytes))
            {
                if (CertificateFingerprints.Of(certificate) != connectedWith)
                {
                    return false;
                }
            }

            Promote();
            return true;
        }
    }

    /// <summary>Calls the core outside the session, with the agent's credential and the core's pinned key
    /// (DEC-94): the step type files, for example.</summary>
    /// <exception cref="CredentialException">The agent is not enrolled, or the core refused or did not answer.</exception>
    public Task<T> CallCoreAsync<T>(Func<AgentChannel.AgentChannelClient, Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var state = State ?? throw new CredentialException("the agent is not enrolled");
        return Call(state.Core, state.CoreKeyFingerprint, ConnectionCertificate(), call, "the core refused the agent's credential");
    }

    private static string NewKeyName() => "automatrpa-agent-" + Guid.CreateVersion7().ToString("N");

    private static async Task<T> Call<T>(Uri core, string pinnedCore, X509Certificate2 certificate, Func<AgentChannel.AgentChannelClient, Task<T>> call, string refused)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [certificate],
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, server, _, _) =>
                {
                    if (server is null)
                    {
                        return false;
                    }

                    using var presented = new X509Certificate2(server);
                    return CertificateFingerprints.Of(presented) == pinnedCore;
                },
            },
        };
        using var channel = GrpcChannel.ForAddress(core, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = false });
        try
        {
            return await call(new AgentChannel.AgentChannelClient(channel)).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.PermissionDenied)
        {
            throw new CredentialException(refused, e);
        }
        catch (RpcException e)
        {
            throw new CredentialException($"the core could not be reached or did not answer ({e.StatusCode})", e);
        }
    }

    private void Save(CredentialState state)
    {
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".new";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, state, Json);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
    }
}
