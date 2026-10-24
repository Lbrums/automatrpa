using System.Security.Cryptography.X509Certificates;
using Automatos.Poc.Common;
using Automatos.Poc.Protocol.V1;
using Grpc.Core;

namespace Automatos.Poc.Core;

public sealed class AgentChannelService(Engine engine) : AgentChannel.AgentChannelBase
{
    public override async Task Connect(IAsyncStreamReader<AgentMessage> requests, IServerStreamWriter<CoreMessage> responses, ServerCallContext ctx)
    {
        var cert = ctx.GetHttpContext().Connection.ClientCertificate;
        var identity = cert is null ? null : TestCertificates.CommonName(cert);
        if (!await requests.MoveNext(ctx.CancellationToken)) return;
        if (requests.Current.BodyCase != AgentMessage.BodyOneofCase.Hello)
        {
            await responses.WriteAsync(new CoreMessage { Reject = new Reject { Reason = "first message must be Hello" } });
            return;
        }
        var hello = requests.Current.Hello;
        // The agent identity is the mTLS client certificate (AP-03, T-01).
        if (identity is null || hello.AgentId != identity)
        {
            await responses.WriteAsync(new CoreMessage { Reject = new Reject { Reason = "agent id does not match client certificate" } });
            return;
        }

        var session = new AgentSession(hello.AgentId, hello.IncarnationId, (int)hello.Slots);
        var rejection = await engine.HelloAsync(session, hello);
        if (rejection is not null)
        {
            Log.Warn("agent_rejected", new { agent = hello.AgentId, reason = rejection });
            await responses.WriteAsync(new CoreMessage { Reject = new Reject { Reason = rejection } });
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, session.Closing.Token);
        var writer = Task.Run(async () =>
        {
            await foreach (var m in session.Outgoing.Reader.ReadAllAsync(cts.Token))
                await responses.WriteAsync(m, cts.Token);
        });
        try
        {
            while (await requests.MoveNext(cts.Token))
            {
                var m = requests.Current;
                switch (m.BodyCase)
                {
                    case AgentMessage.BodyOneofCase.Heartbeat:
                        session.OnAlive(Clock.NowMs(), m.Heartbeat.InFlight, m.Heartbeat.LastDispatchSeq);
                        session.Send(new CoreMessage { HeartbeatAck = new HeartbeatAck { CoreTimeUnixMs = Clock.NowMs(), EchoSentAtAgentMs = m.Heartbeat.SentAtAgentMs } });
                        break;
                    case AgentMessage.BodyOneofCase.Refused:
                        session.OnRefused(m.Refused.Attempt, m.Refused.Reason);
                        break;
                    case AgentMessage.BodyOneofCase.Result:
                        engine.OnResult(session, m.Result);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or RpcException or InvalidOperationException)
        {
            // Stream broken or session closed by the engine.
        }
        finally
        {
            session.Close();
            engine.OnClosed(session);
            cts.Cancel();
            try { await writer; } catch { /* writer stops with the stream */ }
        }
    }
}

// PoC-only service used by the harness; not a product API proposal.
public sealed class PocAdminService(Engine engine) : PocAdmin.PocAdminBase
{
    private static void Authorize(ServerCallContext ctx)
    {
        var cert = ctx.GetHttpContext().Connection.ClientCertificate;
        if (cert is null || TestCertificates.CommonName(cert) != "harness")
            throw new RpcException(new Status(StatusCode.PermissionDenied, "harness certificate required"));
    }

    public override async Task<SubmitRunReply> SubmitRun(SubmitRunRequest request, ServerCallContext ctx)
    {
        Authorize(ctx);
        try { return await engine.SubmitAsync(request); }
        catch (ArgumentException ex) { throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message)); }
        catch (Exception ex) { throw new RpcException(new Status(StatusCode.Unavailable, ex.Message)); }
    }

    public override async Task<CancelRunReply> CancelRun(CancelRunRequest request, ServerCallContext ctx)
    {
        Authorize(ctx);
        try { return await engine.CancelAsync(request.RunId); }
        catch (Exception ex) { throw new RpcException(new Status(StatusCode.Unavailable, ex.Message)); }
    }

    public override Task<StatusReply> GetStatus(StatusRequest request, ServerCallContext ctx)
    {
        Authorize(ctx);
        return Task.FromResult(engine.Status());
    }
}
