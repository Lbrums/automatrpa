using System.Text;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>Authorizes and audits every call of the administration channel (ADR-013, rules 3 and 4): the caller
/// comes from the transport, never from the message; a caller the policy refuses gets PERMISSION_DENIED before
/// the method runs; every call leaves one audit record with its outcome (CA-018.1, CA-020.5).</summary>
/// <para>A failure that is not an answer of the method (not an <see cref="RpcException"/>) reaches the client only as
/// "Exception was thrown by handler", so it goes to the core's log with the action, never with the request, which
/// can hold secrets (RF-011, RNF-006).</para>
public sealed class AdminAuthorization(IAdminCallerSource callers, AdminAudit audit, LocalAdminContext core) : Interceptor
{
    /// <summary>The key under which the authorized caller is kept in the call's <c>HttpContext.Items</c>.</summary>
    public const string CallerKey = "automatrpa.admin.caller";

    /// <inheritdoc />
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        var (caller, action) = Authorize(context);
        try
        {
            var response = await continuation(request, context).ConfigureAwait(false);
            audit.Record(caller, action, "allowed");
            return response;
        }
        catch (Exception error)
        {
            audit.Record(caller, action, "failed", Code(error));
            Unexpected(action, error);
            throw;
        }
    }

    /// <inheritdoc />
    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        var (caller, action) = Authorize(context);
        try
        {
            await continuation(request, responseStream, context).ConfigureAwait(false);
            audit.Record(caller, action, "allowed");
        }
        catch (Exception error)
        {
            audit.Record(caller, action, "failed", Code(error));
            Unexpected(action, error);
            throw;
        }
    }

    /// <inheritdoc />
    public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        var (caller, action) = Authorize(context);
        try
        {
            var response = await continuation(requestStream, context).ConfigureAwait(false);
            audit.Record(caller, action, "allowed");
            return response;
        }
        catch (Exception error)
        {
            audit.Record(caller, action, "failed", Code(error));
            Unexpected(action, error);
            throw;
        }
    }

    /// <inheritdoc />
    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation) =>
        // No method of the channel is duplex: one that appears is refused rather than run unauthorized.
        throw new RpcException(new Grpc.Core.Status(StatusCode.Unimplemented, "duplex calls are not served"));

    /// <summary>admin. and the method name in snake case: <c>RotateMasterKey</c> becomes
    /// <c>admin.rotate_master_key</c>.</summary>
    public static string Action(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var name = method[(method.LastIndexOf('/') + 1)..];
        var text = new StringBuilder("admin.");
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

    private (AdminCaller Caller, string Action) Authorize(ServerCallContext context)
    {
        var action = Action(context.Method);
        var http = context.GetHttpContext();
        var caller = callers.Read(http);
        if (caller is null || !caller.Allowed)
        {
            audit.Record(caller, action, "denied");
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                "local administration needs an administrator of this server with an elevated token, or SYSTEM (run the terminal as administrator)"));
        }

        http.Items[CallerKey] = caller;
        return (caller, action);
    }

    private void Unexpected(string action, Exception error)
    {
        if (error is not RpcException)
        {
            core.Log?.Invoke($"{action} failed on an unexpected error: {error}");
        }
    }

    private static string Code(Exception error) => error is RpcException rpc ? rpc.StatusCode.ToString() : "internal";
}
