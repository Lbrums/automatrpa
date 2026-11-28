using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Credentials;

namespace AutomatRpa.Agent.Hosting;

/// <summary>What the agent service offers and how often it looks at its credential.</summary>
/// <param name="AgentVersion">This build's version, declared in the Hello (CA-012.2).</param>
/// <param name="Slots">How many attempts the agent runs at once.</param>
/// <param name="Capabilities">What the agent offers (RF-008).</param>
public sealed record AgentServiceOptions(string AgentVersion, uint Slots, IReadOnlyList<string> Capabilities)
{
    /// <summary>How often the service checks whether the credential is due for renewal (DEC-94, rule 5). With a
    /// validity of 90 days and a renewal from the last third on, an hour leaves weeks of retries.</summary>
    public TimeSpan RenewalCheckInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>First wait before reconnecting to the core (ADR-007 Part 1, rule 10).</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Where the allowed network destinations of each Welcome go (RF-029), or null.</summary>
    public AutomatRpa.Agent.Connection.NetworkAllowlistCache? Network { get; init; }
}

/// <summary>The long-running agent: one connection to the core with the enrolled credential (AP-03, RF-012), and
/// the renewal of that credential while it runs (DEC-94, rule 5). Each check (at start, on every new session and
/// periodically) that finds the renewal due creates
/// the new key, has the core sign it off and restarts the session, so the next TLS connection uses the new
/// certificate; the core's Welcome on that session promotes it and deletes the old key. A failed renewal is
/// logged and tried again at the next check; the session goes on with the current credential.</summary>
/// <remarks>The log gets no secret: the credential's private key never leaves the machine key store and the
/// messages name only the agent and its key.</remarks>
public sealed class AgentService(AgentCredentialManager credentials, IAgentWork work, AgentServiceOptions options, TextWriter log, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim sessionStarted = new(0, 1);
    private string? connectingWith;

    /// <summary>The connection while <see cref="RunAsync"/> runs, or null.</summary>
    public AgentConnection? Connection { get; private set; }

    /// <inheritdoc />
    public void Dispose() => sessionStarted.Dispose();

    /// <summary>Connects and renews until <paramref name="cancellation"/> or a Reject from the core stops it.</summary>
    /// <exception cref="CredentialException">The agent is not enrolled, or its key is missing.</exception>
    public async Task<AgentStop> RunAsync(CancellationToken cancellation)
    {
        var state = credentials.State ?? throw new CredentialException("the agent is not enrolled");
        var connection = new AgentConnection(new AgentConnectionOptions(state.Core, credentials.ConnectionCertificate(), state.CoreKeyFingerprint,
            options.AgentVersion, options.Slots, options.Capabilities)
        {
            ReconnectDelay = options.ReconnectDelay,
            ClientCertificateSource = Certificate,
            Welcomed = _ => OnWelcome(),
            Network = options.Network,
        }, work, clock);
        Connection = connection;
        Write($"agent {state.AgentId} connecting to {state.Core}");
        using var renewing = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var renewal = RenewLoopAsync(connection, renewing.Token);
        try
        {
            var stop = await connection.RunAsync(cancellation).ConfigureAwait(false);
            Write($"agent stopped: {stop.Reason} {stop.Detail}".TrimEnd());
            return stop;
        }
        finally
        {
            await renewing.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Connection = null;
        }
    }

    /// <summary>Renews the credential if it is due and restarts the session with the new one. True when it renewed.</summary>
    public async Task<bool> RenewIfDueAsync(AgentConnection connection, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!credentials.RenewalDue())
        {
            return false;
        }

        try
        {
            var renewed = await credentials.RenewAsync(cancellation).ConfigureAwait(false);
            Write($"credential renewed; reconnecting with key {renewed.Next!.KeyName}");
            connection.RestartSession();
            return true;
        }
        catch (Exception e) when (e is CredentialException or System.Security.Cryptography.CryptographicException or IOException)
        {
            Write($"credential renewal failed, trying again later: {e.Message}");
            return false;
        }
    }

    /// <summary>Checks at start, on every new session (a renewal that failed is tried again on the next one) and
    /// at <see cref="AgentServiceOptions.RenewalCheckInterval"/>, since a session can outlast the renewal window.</summary>
    private async Task RenewLoopAsync(AgentConnection connection, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            await RenewIfDueAsync(connection, cancellation).ConfigureAwait(false);
            await sessionStarted.WaitAsync(options.RenewalCheckInterval, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>The certificate of a new session, remembered so that its Welcome promotes only the key it was
    /// opened with. Sessions are opened one after another, so the last one taken is the session's.</summary>
    private System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate()
    {
        var certificate = credentials.ConnectionCertificate();
        Volatile.Write(ref connectingWith, AutomatRpa.Abstractions.CertificateFingerprints.Of(certificate));
        return certificate;
    }

    private void OnWelcome()
    {
        var waiting = credentials.State?.Next;
        if (waiting is not null && Volatile.Read(ref connectingWith) is { } used && credentials.Promote(used))
        {
            Write($"the core accepted key {waiting.KeyName}; the previous key was deleted");
        }

        if (sessionStarted.CurrentCount == 0)
        {
            sessionStarted.Release();
        }
    }

    private void Write(string message)
    {
        lock (log)
        {
            log.WriteLine($"{clock.GetUtcNow():O} {message}");
        }
    }
}
