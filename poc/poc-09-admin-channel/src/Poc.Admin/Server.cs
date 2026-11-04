using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Poc.Admin.Protocol;

namespace Poc.Admin;

/// <summary>The core side of the channel: a Kestrel host bound only to the admin pipe (Windows) or to a Unix
/// socket in a private directory (Linux, development only), separate from the public API host. HTTP/2 with
/// gRPC on top, like the agent protocol (ADR-007).</summary>
public static class Server
{
    public record Options(string Endpoint, string Dacl, string AuditFile, string? ReadyFile);

    public static WebApplication Build(Options o)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrpc(g => g.MaxReceiveMessageSize = 64 * 1024);
        builder.Services.AddSingleton(o);
        builder.Services.AddSingleton<Audit>();
        if (OperatingSystem.IsWindows())
        {
            builder.WebHost.UseNamedPipes(p =>
            {
                p.PipeSecurity = PipeSecurityFor(o.Dacl);
                p.CurrentUserOnly = false;
            });
            builder.WebHost.ConfigureKestrel(k => k.ListenNamedPipe(o.Endpoint, l => l.Protocols = HttpProtocols.Http2));
        }
        else
        {
            var dir = Path.GetDirectoryName(o.Endpoint)!;
            Directory.CreateDirectory(dir);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (File.Exists(o.Endpoint)) File.Delete(o.Endpoint);
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(o.Endpoint, l => l.Protocols = HttpProtocols.Http2));
        }
        var app = builder.Build();
        app.MapGrpcService<LocalAdminService>();
        app.Lifetime.ApplicationStarted.Register(() => { if (o.ReadyFile != null) File.WriteAllText(o.ReadyFile, Environment.ProcessId.ToString()); });
        return app;
    }

    /// <summary>"narrow": only Administrators and SYSTEM may open the pipe (the OS refuses everyone else, and the
    /// core never sees the attempt). "wide": any authenticated user may connect, and the core decides and audits
    /// the refusal. In both, the service account owns the pipe and the default mandatory label (medium,
    /// no-write-up) keeps Low integrity processes (slot accounts, ADR-006) out.</summary>
    static PipeSecurity PipeSecurityFor(string dacl)
    {
        var s = new PipeSecurity();
        var rw = PipeAccessRights.ReadWrite;
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), rw, AccessControlType.Allow));
        if (dacl == "wide")
            s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), rw, AccessControlType.Allow));
        return s;
    }

    /// <summary>The caller as the operating system sees it. On Windows the core impersonates the pipe client
    /// (at the identification level the CLI requests, enough to read the token) and reads the token; on Linux
    /// SO_PEERCRED gives the peer's uid.</summary>
    public static CallerIdentity Identify(ServerCallContext ctx)
    {
        var http = ctx.GetHttpContext();
        var id = new CallerIdentity { ServerBuild = Environment.Version.ToString() };
        if (OperatingSystem.IsWindows())
        {
            var pipe = http.Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe
                       ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "not a pipe connection"));
            var remote = Win32.ClientComputer(pipe.SafePipeHandle);
            id.ClientPid = Win32.ClientPid(pipe.SafePipeHandle);
            id.ClientSession = Win32.ClientSession(pipe.SafePipeHandle);
            id.ClientImage = remote ?? Win32.ProcessImage(id.ClientPid);
            try { id.PipeSddl = pipe.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner); }
            catch (Exception e) { id.PipeSddl = $"(unreadable: {e.Message})"; }
            pipe.RunAsClient(() =>
            {
                using var w = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                id.User = w.Name;
                id.Sid = w.User!.Value;
                id.ImpersonationLevel = w.ImpersonationLevel.ToString();
                var p = new WindowsPrincipal(w);
                id.AdministratorsEnabled = p.IsInRole(WindowsBuiltInRole.Administrator);
                id.IsSystem = w.IsSystem;
                id.Elevation = Win32.Elevation(w.Token);
                id.Integrity = Win32.Integrity(w.Token);
                foreach (var (sid, name) in new[] { ("S-1-5-4", "interactive"), ("S-1-5-14", "remote_interactive"), ("S-1-5-2", "network"), ("S-1-5-3", "batch"), ("S-1-5-6", "service") })
                    if (p.IsInRole(new SecurityIdentifier(sid))) id.Logon.Add(name);
            });
            // The authorization rule of the prototype: an enabled Administrators group (an elevated token) or
            // SYSTEM, and never a remote client (the transport already refuses them; this is the second check).
            id.Allowed = remote == null && (id.AdministratorsEnabled || id.IsSystem) && id.Integrity is "high" or "system";
        }
        else
        {
            var sock = http.Features.Get<IConnectionSocketFeature>()?.Socket
                       ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "not a socket connection"));
            var cred = new byte[12];
            sock.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred);
            var pid = BitConverter.ToUInt32(cred, 0); var uid = BitConverter.ToUInt32(cred, 4);
            id.ClientPid = pid; id.Sid = $"uid:{uid}"; id.User = uid == 0 ? "root" : $"uid {uid}";
            id.ClientImage = File.Exists($"/proc/{pid}/exe") ? new FileInfo($"/proc/{pid}/exe").LinkTarget ?? "" : "";
            id.Elevation = "n/a"; id.Integrity = "n/a"; id.ImpersonationLevel = "n/a";
            id.AdministratorsEnabled = uid == 0;
            id.Allowed = uid == 0;
        }
        return id;
    }
}

/// <summary>Append-only JSON lines, the stand-in for the audit trail (RF-020, CA-020.5): the OS user, its SID,
/// the logon kind, the client process and the outcome. Payloads are never written.</summary>
public sealed class Audit(Server.Options o)
{
    readonly Lock _gate = new();
    public void Write(string action, CallerIdentity c, string outcome)
    {
        var line = JsonSerializer.Serialize(new
        {
            at = DateTime.UtcNow.ToString("O"), action, outcome, user = c.User, sid = c.Sid, logon = c.Logon.ToArray(),
            elevation = c.Elevation, integrity = c.Integrity, pid = c.ClientPid, session = c.ClientSession, image = c.ClientImage,
        });
        lock (_gate) File.AppendAllText(o.AuditFile, line + "\n");
    }
}

public sealed class LocalAdminService(Audit audit) : LocalAdmin.LocalAdminBase
{
    static readonly SemaphoreSlim Exclusive = new(1, 1);

    CallerIdentity Authorize(ServerCallContext ctx, string action, bool require = true)
    {
        var c = Server.Identify(ctx);
        audit.Write(action, c, c.Allowed ? "allowed" : "refused");
        if (require && !c.Allowed) throw new RpcException(new Status(StatusCode.PermissionDenied, "local administration requires an elevated administrator on this server"));
        return c;
    }

    public override Task<CallerIdentity> WhoAmI(Empty request, ServerCallContext ctx) => Task.FromResult(Authorize(ctx, "whoami", require: false));

    public override async Task Rotate(RotateRequest r, IServerStreamWriter<Progress> stream, ServerCallContext ctx)
    {
        Authorize(ctx, "rotate");
        if (!await Exclusive.WaitAsync(0)) throw new RpcException(new Status(StatusCode.FailedPrecondition, "another exclusive command is running"));
        try
        {
            for (var i = 1; i <= r.Steps; i++)
            {
                await Task.Delay(r.StepMs, ctx.CancellationToken);
                await stream.WriteAsync(new Progress { Done = i, Total = r.Steps, Note = "re-wrapping data keys" });
            }
        }
        finally { Exclusive.Release(); }
    }

    public override Task<SubmitReply> Submit(SubmitRequest r, ServerCallContext ctx)
    {
        Authorize(ctx, "submit");
        var bytes = r.Secret.ToByteArray();
        try { return Task.FromResult(new SubmitReply { Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Length = bytes.Length }); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
