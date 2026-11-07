using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>The caller of a Unix socket connection from <c>SO_PEERCRED</c>, read by the kernel when the client
/// connected (ADR-013, rule 8). Only root counts as an administrator. Linux only, and for development only: it
/// is not a supported platform (DEC-45).</summary>
public sealed class UnixPeerCallerSource : IAdminCallerSource
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    /// <inheritdoc />
    public AdminCaller? Read(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<IConnectionSocketFeature>()?.Socket is not { AddressFamily: AddressFamily.Unix } socket || !OperatingSystem.IsLinux())
        {
            return null;
        }

        // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
        Span<byte> credentials = stackalloc byte[12];
        if (socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) != credentials.Length)
        {
            return null;
        }

        var pid = BinaryPrimitives.ReadUInt32LittleEndian(credentials);
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(credentials[4..]);
        var root = uid == 0;
        return new AdminCaller(UserName(uid), uid.ToString(CultureInfo.InvariantCulture), "peer", pid, 0, root, HighIntegrity: true, System: false, Remote: false);
    }

    /// <summary>The name of <paramref name="uid"/> in <c>/etc/passwd</c>, or the uid when it is not there.</summary>
    internal static string UserName(uint uid, string passwd = "/etc/passwd")
    {
        var text = uid.ToString(CultureInfo.InvariantCulture);
        try
        {
            foreach (var line in File.ReadLines(passwd))
            {
                var fields = line.Split(':');
                if (fields.Length > 2 && fields[2] == text)
                {
                    return fields[0];
                }
            }
        }
        catch (IOException)
        {
            // No passwd file: the uid is the name.
        }
        catch (UnauthorizedAccessException)
        {
            // Unreadable passwd file: the uid is the name.
        }

        return text;
    }
}
