using System.ComponentModel;
using System.IO.Pipes;
using AutomatRpa.Platform.Windows;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>The caller of a named pipe connection from the pipe client's token (ADR-013, rule 3), read by the
/// Windows platform module (AP-08). A connection that is not a pipe, or whose token cannot be read, has no caller
/// and is refused.</summary>
public sealed class NamedPipeCallerSource : IAdminCallerSource
{
    /// <inheritdoc />
    public AdminCaller? Read(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows() || context.Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe is not NamedPipeServerStream pipe)
        {
            return null;
        }

        try
        {
            var client = AdminPipe.ReadClient(pipe);
            return new AdminCaller(client.User, client.Sid, client.Logon, client.ProcessId, client.SessionId,
                client.AdministratorsEnabled, client.HighIntegrity, client.System, client.Remote);
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
