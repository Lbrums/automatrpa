using AutomatRpa.Platform.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Agent.Admin;

/// <summary>The host of the agent's local administration channel (ADR-013, item 9): a Kestrel server of its own
/// in the agent's process, HTTP/2 only, serving only the <c>AgentAdmin</c> service.</summary>
public static class AgentAdminHost
{
    /// <summary>The agent's pipe on Windows. One agent per server (DEC-49), so the name is fixed; it does not start
    /// with <see cref="AdminPipe.NamePrefix"/>, so the core's CLI never takes it for the core's pipe.</summary>
    public const string PipeName = "automatrpa-agent-admin";

    /// <summary>Serves the channel on a Unix socket, for development on Linux (ADR-013, rule 8): the socket's
    /// directory gets mode 0700 and only root is accepted.</summary>
    /// <param name="socketPath">The socket file; a stale one is replaced.</param>
    /// <param name="options">What the commands work on.</param>
    /// <param name="audit">Where the audit records go.</param>
    /// <param name="callers">Overrides the caller source; tests only.</param>
    /// <param name="cancellation">Cancels the start.</param>
    public static async Task<WebApplication> StartUnixSocketAsync(
        string socketPath, AgentAdminOptions options, IAgentAdminAudit audit, IAgentAdminCallerSource? callers = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("on Windows the agent's administration channel is a named pipe (ADR-013)");
        }

        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var directory = Path.GetDirectoryName(Path.GetFullPath(socketPath))!;
        Directory.CreateDirectory(directory, owner);
        File.SetUnixFileMode(directory, owner);
        File.Delete(socketPath);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http2));
        return await StartAsync(builder, options, audit, callers ?? new UnixPeerAgentCallerSource(), cancellation).ConfigureAwait(false);
    }

    /// <summary>Serves the channel on the named pipe <paramref name="pipeName"/>, with the security of the core's
    /// pipe (<see cref="AdminPipe.Security"/>: full control for the agent's account and SYSTEM, read and write for
    /// Administrators, the default integrity label that keeps the slots' Low integrity processes out, remote
    /// clients refused).</summary>
    public static async Task<WebApplication> StartNamedPipeAsync(
        AgentAdminOptions options, IAgentAdminAudit audit, string pipeName = PipeName, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("the named pipe is Windows only; Linux uses the Unix socket (ADR-013)");
        }

        var security = AdminPipe.Security();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseNamedPipes(pipes =>
        {
            pipes.CurrentUserOnly = false;
            pipes.PipeSecurity = security;
        });
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipeName, listen => listen.Protocols = HttpProtocols.Http2));
        return await StartAsync(builder, options, audit, new NamedPipeAgentCallerSource(), cancellation).ConfigureAwait(false);
    }

    private static async Task<WebApplication> StartAsync(
        WebApplicationBuilder builder, AgentAdminOptions options, IAgentAdminAudit audit, IAgentAdminCallerSource callers, CancellationToken cancellation)
    {
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(callers);
        builder.Services.AddSingleton(audit);
        builder.Services.AddSingleton<AgentAdminAuthorization>();
        builder.Services.AddGrpc(grpc => grpc.Interceptors.Add<AgentAdminAuthorization>());
        var app = builder.Build();
        app.MapGrpcService<AgentAdminService>();
        await app.StartAsync(cancellation).ConfigureAwait(false);
        return app;
    }
}
