using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using AutomatRpa.Abstractions;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Agent.Connection;

/// <summary>How the agent reaches the core (ADR-007 Part 1, AP-03).</summary>
/// <param name="Core">The core's agent endpoint, <c>https://host:port</c>.</param>
/// <param name="ClientCertificate">The agent's machine credential, with its private key (mutual TLS).</param>
/// <param name="CoreKeyFingerprint">The fingerprint of the core's public key the agent trusts
/// (<see cref="CertificateFingerprints"/>). The enrollment of M2 (RF-012, T-01) sets how the agent learns it.</param>
/// <param name="AgentVersion">This build's version, declared in the Hello (CA-012.2).</param>
/// <param name="Slots">How many attempts the agent runs at once.</param>
/// <param name="Capabilities">What the agent offers, for example <c>python-3.12</c> (RF-008).</param>
public sealed record AgentConnectionOptions(
    Uri Core, X509Certificate2 ClientCertificate, string CoreKeyFingerprint, string AgentVersion, uint Slots, IReadOnlyList<string> Capabilities)
{
    /// <summary>Connection timeout per attempt, well above 2 s (rule 10: a refused connection takes about 2 s on
    /// Windows Server 2022 and 2025).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>First wait before reconnecting; it doubles up to <see cref="MaxReconnectDelay"/>.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait between reconnections.</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>HTTP/2 keepalive ping, to notice a silent connection loss (rule 5).</summary>
    public TimeSpan KeepAlivePing { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the lease is checked, independently of the connection (rule 3).</summary>
    public TimeSpan LeaseCheckInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Gives the certificate of each new connection, in place of <see cref="ClientCertificate"/>: after a
    /// renewal (DEC-94, rule 5) the next connection uses the new credential.</summary>
    public Func<X509Certificate2>? ClientCertificateSource { get; init; }

    /// <summary>Called when a session opens, with its Welcome: the core accepted the certificate it was opened
    /// with.</summary>
    public Action<Welcome>? Welcomed { get; init; }

    /// <summary>Where the allowed network destinations of each Welcome go (RF-029), or null.</summary>
    public NetworkAllowlistCache? Network { get; init; }
}

/// <summary>What the agent does with the core's work. The step runner (ADR-007 Part 2) implements it; until then
/// <see cref="RefusingWork"/> refuses every dispatch.</summary>
public interface IAgentWork
{
    /// <summary>The attempts the agent owns, for the Hello and each heartbeat (rule 8).</summary>
    IReadOnlyList<AttemptRef> InFlight { get; }

    /// <summary>Highest dispatch sequence processed (registered or refused) (rule 8, DEC-62).</summary>
    ulong LastDispatchSeq { get; }

    /// <summary>A dispatch arrived. <paramref name="leaseValid"/> says whether the lease allows starting it (rule 3);
    /// the work sends what it has to through <paramref name="send"/> (AttemptStarted, logs, result or refusal).</summary>
    Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation);

    /// <summary>A cancel arrived (requested, sibling failed, run timeout or reconciliation).</summary>
    Task OnCancelAsync(Cancel cancel, CancellationToken cancellation);

    /// <summary>The core answered a result: the work can drop it from its outbox (rule 7).</summary>
    Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation);

    /// <summary>A session started (after the Welcome): <paramref name="send"/> writes on it until
    /// <see cref="OnSessionEnded"/>. The work sends again every result its outbox still holds (rule 7).</summary>
    Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation);

    /// <summary>The session ended; nothing can be sent until the next one.</summary>
    void OnSessionEnded();

    /// <summary>The lease expired (rule 3): the work stops its attempts and starts none until the lease is back.</summary>
    Task OnLeaseLostAsync(CancellationToken cancellation);

    /// <summary>The core recorded an audit record of the agent's administration channel (DEC-97): the work can
    /// drop it from its outbox. Work that sends no audit records ignores it.</summary>
    Task OnAdminAuditAckAsync(AdminAuditAck ack, CancellationToken cancellation) => Task.CompletedTask;

    /// <summary>The core stored log lines of an attempt: the work can drop them from its buffer. Work that sends
    /// no logs ignores it.</summary>
    Task OnLogAckAsync(LogAck ack, CancellationToken cancellation) => Task.CompletedTask;

    /// <summary>The core recorded a blocked connection of an attempt (DEC-143): the work can drop it from its
    /// outbox. Work that reports none ignores it.</summary>
    Task OnConnectionBlockedAckAsync(ConnectionBlockedAck ack, CancellationToken cancellation) => Task.CompletedTask;
}

/// <summary>An agent that runs no step yet: every dispatch is refused before any process starts (rule 9).</summary>
public sealed class RefusingWork : IAgentWork
{
    private ulong last;

    /// <inheritdoc />
    public IReadOnlyList<AttemptRef> InFlight => [];

    /// <inheritdoc />
    public ulong LastDispatchSeq => Interlocked.Read(ref last);

    /// <inheritdoc />
    public async Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(send);
        await send(new AgentMessage
        {
            Refused = new DispatchRefused
            {
                Attempt = dispatch.Attempt,
                Reason = leaseValid ? RefusalReason.StartFailed : RefusalReason.LeaseExpired,
                Detail = leaseValid ? "this agent build runs no steps yet" : "the lease expired",
            },
        }).ConfigureAwait(false);
        InterlockedMax(ref last, dispatch.Attempt.DispatchSeq);
    }

    /// <inheritdoc />
    public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation) => Task.CompletedTask;

    /// <inheritdoc />
    public void OnSessionEnded()
    {
    }

    /// <inheritdoc />
    public Task OnLeaseLostAsync(CancellationToken cancellation) => Task.CompletedTask;

    private static void InterlockedMax(ref ulong target, ulong value)
    {
        for (var current = Interlocked.Read(ref target); value > current; current = Interlocked.Read(ref target))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }
}

/// <summary>Why <see cref="AgentConnection.RunAsync"/> stopped.</summary>
/// <param name="Reason">The core's reason, or unspecified when the agent was asked to stop.</param>
/// <param name="Detail">The core's message.</param>
public sealed record AgentStop(RejectReason Reason, string Detail);

/// <summary>The agent's side of the session (ADR-007 Part 1). The agent always opens the connection (AP-03): it
/// listens on no port (CA-012.3). It sends the Hello with what it owns, heartbeats at the interval the core sets,
/// keeps the lease from the send time of the last acknowledged heartbeat on its monotonic clock (rule 3), and
/// reconnects after a loss with a growing delay. A Reject other than a network loss stops it.</summary>
public sealed class AgentConnection(AgentConnectionOptions options, IAgentWork work, TimeProvider clock)
{
    private readonly string incarnation = Guid.NewGuid().ToString();
    private CancellationTokenSource? current;
    private long lastAckedSentAt = long.MinValue;
    private uint leaseMs;

    /// <summary>The Welcome of the current session, or null.</summary>
    public Welcome? Session { get; private set; }

    /// <summary>Ends the current session, if any, so that the agent connects again at once, with a new TLS
    /// connection and the certificate <see cref="AgentConnectionOptions.ClientCertificateSource"/> gives then (a
    /// renewed credential, DEC-94 rule 5). The attempts keep running; the next Hello reports them (rule 8).</summary>
    public void RestartSession() => Volatile.Read(ref current)?.Cancel();

    /// <summary>Whether the lease allows starting or keeping attempts now (rule 3).</summary>
    public bool LeaseValid
    {
        get
        {
            var acked = Interlocked.Read(ref lastAckedSentAt);
            return acked != long.MinValue && NowMs() - acked < leaseMs;
        }
    }

    /// <summary>Connects, runs sessions and reconnects until <paramref name="cancellation"/> or a Reject stops it.</summary>
    public async Task<AgentStop> RunAsync(CancellationToken cancellation)
    {
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var lease = MonitorLeaseAsync(monitoring.Token);
        try
        {
            return await ConnectLoopAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            await monitoring.CancelAsync().ConfigureAwait(false);
            await lease.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Tells the work when the lease is lost, on its own timer: a lost connection sends no more heartbeats,
    /// and that is exactly when the lease must run out (rule 3).</summary>
    private async Task MonitorLeaseAsync(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(options.LeaseCheckInterval, clock);
        var valid = false;
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
        {
            var now = LeaseValid;
            if (valid && !now)
            {
                await work.OnLeaseLostAsync(cancellation).ConfigureAwait(false);
            }

            valid = now;
        }
    }

    private async Task<AgentStop> ConnectLoopAsync(CancellationToken cancellation)
    {
        var delay = options.ReconnectDelay;
        while (!cancellation.IsCancellationRequested)
        {
            // A channel per session: each one opens its own TLS connection with the certificate of that moment.
            using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            Volatile.Write(ref current, session);
            var restarted = false;
            using (var channel = GrpcChannel.ForAddress(options.Core, new GrpcChannelOptions { HttpHandler = Handler() }))
            {
                try
                {
                    if (await SessionAsync(new AgentChannel.AgentChannelClient(channel), session.Token).ConfigureAwait(false) is { } stop)
                    {
                        return stop;
                    }

                    delay = options.ReconnectDelay;
                }
                catch (Exception e) when (e is RpcException or IOException or HttpRequestException && !cancellation.IsCancellationRequested)
                {
                    // The core is unreachable or the stream broke: retry after a growing delay. A write on a stream
                    // whose connection was reset fails with the transport's own IOException, not an RpcException
                    // (seen on Windows when the core is killed, CA-009.1). A restart asked for ends the same way.
                    restarted = session.IsCancellationRequested;
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    restarted = true;
                }
                catch (Exception e) when (e is OperationCanceledException or RpcException && cancellation.IsCancellationRequested)
                {
                    // Asked to stop: the gRPC call reports it as a cancelled call.
                    break;
                }
            }

            Session = null;
            if (restarted)
            {
                delay = options.ReconnectDelay;
                continue;
            }

            try
            {
                await Task.Delay(delay, clock, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.MaxReconnectDelay.Ticks));
        }

        return new AgentStop(RejectReason.Unspecified, "stopped");
    }

    /// <summary>One session. Returns the stop when the core rejected the agent, null when the stream ended and
    /// the agent should reconnect.</summary>
    private async Task<AgentStop?> SessionAsync(AgentChannel.AgentChannelClient client, CancellationToken cancellation)
    {
        using var call = client.Connect(cancellationToken: cancellation);
        using var writing = new SemaphoreSlim(1, 1);
        async Task Send(AgentMessage message)
        {
            await writing.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                await call.RequestStream.WriteAsync(message, cancellation).ConfigureAwait(false);
            }
            finally
            {
                writing.Release();
            }
        }

        var hello = new Hello
        {
            ProtocolVersion = 1,
            AgentVersion = options.AgentVersion,
            IncarnationId = incarnation,
            Slots = options.Slots,
            LastDispatchSeq = work.LastDispatchSeq,
        };
        hello.Capabilities.AddRange(options.Capabilities);
        hello.InFlight.AddRange(work.InFlight);
        await Send(new AgentMessage { Hello = hello }).ConfigureAwait(false);

        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // The work runs in order on a worker of its own, so that a slow dispatch (a process start under load) never
        // holds back the heartbeat acknowledgements behind it: the lease follows the core's answers, not the
        // agent's own backlog (ADR-007 rule 3, DEC-155).
        var queue = Channel.CreateBounded<CoreMessage>(new BoundedChannelOptions(WorkQueueLength) { SingleReader = true, SingleWriter = true });
        var worker = WorkAsync(queue.Reader, Send, ended, cancellation);
        Task? heartbeats = null;
        try
        {
            try
            {
                while (await call.ResponseStream.MoveNext(ended.Token).ConfigureAwait(false))
                {
                    var message = call.ResponseStream.Current;
                    switch (message.BodyCase)
                    {
                        case CoreMessage.BodyOneofCase.Reject:
                            // What the core sent before the Reject is still done, in order.
                            queue.Writer.TryComplete();
                            await worker.ConfigureAwait(false);
                            return new AgentStop(message.Reject.Reason, message.Reject.Detail);
                        case CoreMessage.BodyOneofCase.Welcome:
                            Session = message.Welcome;
                            options.Network?.Update(message.Welcome.NetworkAllowlist);
                            options.Welcomed?.Invoke(message.Welcome);
                            leaseMs = message.Welcome.LeaseMs;
                            heartbeats = HeartbeatsAsync(Send, TimeSpan.FromMilliseconds(message.Welcome.HeartbeatIntervalMs), ended.Token);
                            await queue.Writer.WriteAsync(message, ended.Token).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.HeartbeatAck:
                            InterlockedMax(ref lastAckedSentAt, message.HeartbeatAck.EchoSentAtAgentMs);
                            break;
                        default:
                            await queue.Writer.WriteAsync(message, ended.Token).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled }
                && ended.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                // Only the worker ends the read this way, when it failed: awaiting it below throws its exception. The
                // read of a cancelled call fails with the Cancelled status of gRPC, not with the worker's error.
            }

            queue.Writer.TryComplete();
            await worker.ConfigureAwait(false);
            return null;
        }
        finally
        {
            queue.Writer.TryComplete();
            await ended.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            work.OnSessionEnded();
            if (heartbeats is not null)
            {
                await heartbeats.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>How many messages of the core may wait for the work; a full queue pauses the read.</summary>
    private const int WorkQueueLength = 1024;

    /// <summary>Hands the core's messages to the work in the order they came. A failure ends the session's read,
    /// and the session ends with that failure.</summary>
    private async Task WorkAsync(ChannelReader<CoreMessage> queue, Func<AgentMessage, Task> send, CancellationTokenSource ended, CancellationToken cancellation)
    {
        await Task.Yield();
        try
        {
            while (await queue.WaitToReadAsync(ended.Token).ConfigureAwait(false))
            {
                while (queue.TryRead(out var message))
                {
                    switch (message.BodyCase)
                    {
                        case CoreMessage.BodyOneofCase.Welcome:
                            await work.OnSessionAsync(send, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.Dispatch:
                            await work.OnDispatchAsync(message.Dispatch, LeaseValid, send, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.Cancel:
                            await work.OnCancelAsync(message.Cancel, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.ResultAck:
                            await work.OnResultAckAsync(message.ResultAck, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.AdminAuditAck:
                            await work.OnAdminAuditAckAsync(message.AdminAuditAck, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.LogAck:
                            await work.OnLogAckAsync(message.LogAck, cancellation).ConfigureAwait(false);
                            break;
                        case CoreMessage.BodyOneofCase.ConnectionBlockedAck:
                            await work.OnConnectionBlockedAckAsync(message.ConnectionBlockedAck, cancellation).ConfigureAwait(false);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested)
        {
            // The session ended first.
        }
        catch
        {
            await ended.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task HeartbeatsAsync(Func<AgentMessage, Task> send, TimeSpan interval, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(interval, clock);
        do
        {
            var heartbeat = new Heartbeat { SentAtAgentMs = NowMs(), LastDispatchSeq = work.LastDispatchSeq };
            heartbeat.InFlight.AddRange(work.InFlight);
            await send(new AgentMessage { Heartbeat = heartbeat }).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
    }

    /// <summary>TLS with the agent's certificate, and the core accepted only by its pinned key.</summary>
    private SocketsHttpHandler Handler() => new()
    {
        ConnectTimeout = options.ConnectTimeout,
        KeepAlivePingDelay = options.KeepAlivePing,
        KeepAlivePingTimeout = options.KeepAlivePing,
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        EnableMultipleHttp2Connections = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            ClientCertificates = [options.ClientCertificateSource?.Invoke() ?? options.ClientCertificate],
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && CertificateFingerprints.Of(new X509Certificate2(certificate)) == options.CoreKeyFingerprint,
        },
    };

    /// <summary>The agent's monotonic clock in milliseconds: never wall time, so clocks need no synchronization (rule 3).</summary>
    private long NowMs() => (long)(clock.GetTimestamp() * 1000.0 / clock.TimestampFrequency);

    private static void InterlockedMax(ref long target, long value)
    {
        for (var current = Interlocked.Read(ref target); value > current; current = Interlocked.Read(ref target))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }
}
