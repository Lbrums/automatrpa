using AutomatRpa.Abstractions.Audit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>The host of the local administration channel (ADR-013, rule 1): a Kestrel server of its own in the
/// core's process, HTTP/2 only, serving only the <c>LocalAdmin</c> service. No route of the public API exists on
/// it, and none of its routes exists on the API's listeners.</summary>
public static class AdminChannelHost
{
    /// <summary>Serves the channel on a Unix socket, for development on Linux (ADR-013, rule 8). The socket's
    /// directory is created with mode 0700, so only the core's account reaches the socket, and the caller comes
    /// from <c>SO_PEERCRED</c>; only root is accepted.</summary>
    /// <param name="socketPath">The socket file. A stale socket left by a previous run is replaced.</param>
    /// <param name="core">What the commands work on.</param>
    /// <param name="connection">The platform database, for the audit trail.</param>
    /// <param name="trail">The audit trail.</param>
    /// <param name="callers">Overrides the caller source; tests only.</param>
    /// <param name="cancellation">Cancels the start.</param>
    /// <returns>The started server; dispose it to stop.</returns>
    public static async Task<WebApplication> StartUnixSocketAsync(
        string socketPath, LocalAdminContext core, SqliteConnection connection, IAuditTrail trail, IAdminCallerSource? callers = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("on Windows the administration channel is a named pipe (ADR-013)");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(socketPath))!;
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // CreateDirectory leaves an existing directory as it was.
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Delete(socketPath);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddSingleton(core);
        builder.Services.AddSingleton(new ExclusiveCommands());
        builder.Services.AddSingleton(callers ?? new UnixPeerCallerSource());
        builder.Services.AddSingleton(new AdminAudit(connection, trail));
        builder.Services.AddSingleton<AdminAuthorization>();
        builder.Services.AddGrpc(grpc => grpc.Interceptors.Add<AdminAuthorization>());
        var app = builder.Build();
        app.MapGrpcService<LocalAdminService>();
        await app.StartAsync(cancellation).ConfigureAwait(false);
        return app;
    }
}
