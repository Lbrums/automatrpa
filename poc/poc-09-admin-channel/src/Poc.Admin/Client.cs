using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Poc.Admin.Protocol;

namespace Poc.Admin;

/// <summary>The CLI side. Before sending anything it checks that the process serving the pipe is the core's
/// service (the PID the SCM reports for it), so a process that squats the pipe name while the core is down
/// receives nothing. It connects at the identification impersonation level: the core can read the caller's
/// token, but no server can act as the administrator.</summary>
public static class Client
{
    public record Options(string Endpoint, string? Host, string Service, bool VerifyServer, TokenImpersonationLevel Level, int TimeoutMs);

    public sealed record ServerCheck(uint PipeServerPid, uint ServicePid, string ServerUserSid, string Verdict);

    public static GrpcChannel Channel(Options o, Action<ServerCheck> onConnect) =>
        GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(o.TimeoutMs),
                ConnectCallback = async (_, ct) =>
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var pipe = new NamedPipeClientStream(o.Host ?? ".", o.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous, o.Level);
                        try
                        {
                            await pipe.ConnectAsync(o.TimeoutMs, ct);
                            var check = Check(pipe, o);
                            onConnect(check);
                            if (o.VerifyServer && check.Verdict != "core")
                                throw new InvalidOperationException($"the pipe is not served by the {o.Service} service ({check.Verdict}); nothing was sent");
                            return pipe;
                        }
                        catch { await pipe.DisposeAsync(); throw; }
                    }
                    var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await s.ConnectAsync(new UnixDomainSocketEndPoint(o.Endpoint), ct);
                    onConnect(new ServerCheck(0, 0, "", "not checked (Linux)"));
                    return new NetworkStream(s, ownsSocket: true);
                },
            },
        });

    static ServerCheck Check(NamedPipeClientStream pipe, Options o)
    {
        var serverPid = Win32.ServerPid(pipe.SafePipeHandle);
        uint servicePid; try { servicePid = Win32.ServicePid(o.Service); } catch { servicePid = 0; }
        var sid = Win32.ProcessUserSid(serverPid);
        string expected;
        try { expected = new NTAccount($@"NT SERVICE\{o.Service}").Translate(typeof(SecurityIdentifier)).Value; } catch { expected = "?"; }
        var verdict = o.Host != null ? "remote (not checkable)"
            : servicePid == 0 ? "service not running"
            : serverPid != servicePid ? $"other process (pid {serverPid}, service pid {servicePid})"
            : "core";
        return new ServerCheck(serverPid, servicePid, sid == expected ? $"{sid} (= NT SERVICE\\{o.Service})" : sid, verdict);
    }

    public static async Task<int> Run(Options o, string command, TextWriter w)
    {
        ServerCheck? check = null;
        var sw = Stopwatch.StartNew();
        object? result = null; string? error = null; string status = "OK";
        try
        {
            using var ch = Channel(o, c => check = c);
            var cli = new LocalAdmin.LocalAdminClient(ch);
            var deadline = DateTime.UtcNow.AddMilliseconds(o.TimeoutMs * 4L);
            switch (command)
            {
                case "whoami":
                    result = await cli.WhoAmIAsync(new Empty(), deadline: deadline);
                    break;
                case "rotate":
                {
                    var notes = new List<string>();
                    using var call = cli.Rotate(new RotateRequest { Steps = 5, StepMs = 400 }, deadline: DateTime.UtcNow.AddSeconds(30));
                    await foreach (var p in call.ResponseStream.ReadAllAsync()) notes.Add($"{p.Done}/{p.Total} at {sw.ElapsedMilliseconds} ms");
                    result = notes;
                    break;
                }
                case "submit":
                {
                    // The fake value arrives on stdin, never on the command line (RF-018).
                    var text = Console.In.ReadLine() ?? "";
                    result = await cli.SubmitAsync(new SubmitRequest { Secret = ByteString.CopyFromUtf8(text) }, deadline: deadline);
                    break;
                }
                case "bench":
                {
                    // Connection plus one call, as each CLI command does, then calls on one connection.
                    var lat = new List<double>();
                    for (var i = 0; i < 100; i++)
                    {
                        var t = Stopwatch.StartNew();
                        using var c2 = Channel(o, _ => { });
                        await new LocalAdmin.LocalAdminClient(c2).WhoAmIAsync(new Empty(), deadline: DateTime.UtcNow.AddSeconds(10));
                        lat.Add(t.Elapsed.TotalMilliseconds);
                    }
                    var warm = new List<double>();
                    for (var i = 0; i < 500; i++)
                    {
                        var t = Stopwatch.StartNew();
                        await cli.WhoAmIAsync(new Empty(), deadline: DateTime.UtcNow.AddSeconds(10));
                        warm.Add(t.Elapsed.TotalMilliseconds);
                    }
                    result = new { connect_and_call_ms = Pct(lat), call_on_open_connection_ms = Pct(warm) };
                    break;
                }
                default: throw new ArgumentException($"unknown command {command}");
            }
        }
        catch (RpcException e) when (check == null && e.Status.DebugException is { } dx && RootOf(dx) is UnauthorizedAccessException)
        {
            // The operating system refused to open the pipe (DACL or integrity label): the core never saw it.
            status = "OsRefused"; error = Root(dx);
        }
        catch (RpcException e) when (check == null && e.StatusCode is StatusCode.Unavailable or StatusCode.Cancelled or StatusCode.DeadlineExceeded
                                     && (e.Status.DebugException is null || RootOf(e.Status.DebugException) is not InvalidOperationException))
        {
            // Nothing answered on the endpoint: the core is not running.
            status = "CoreUnreachable"; error = e.Status.DebugException != null ? Root(e.Status.DebugException) : e.Status.Detail;
        }
        catch (RpcException e) when (check != null && check.Verdict != "core" && e.Status.DebugException is { } dx2 && RootOf(dx2) is InvalidOperationException)
        {
            status = "ServerNotVerified"; error = Root(dx2);
        }
        catch (RpcException e) { status = e.StatusCode.ToString(); error = e.Status.Detail + (e.Status.DebugException != null ? $" | {Root(e.Status.DebugException)}" : ""); }
        catch (Exception e) { status = "ClientError"; error = Root(e); }
        w.WriteLine(JsonSerializer.Serialize(new { command, status, error, server = check, elapsed_ms = sw.ElapsedMilliseconds, result },
            new JsonSerializerOptions { WriteIndented = true }));
        return status == "OK" ? 0 : 2;
    }

    static Exception RootOf(Exception e) { while (e.InnerException != null) e = e.InnerException; return e; }
    static string Root(Exception e) { e = RootOf(e); return $"{e.GetType().Name}: {e.Message}"; }

    static object Pct(List<double> v)
    {
        v.Sort();
        double P(double q) => Math.Round(v[(int)Math.Min(v.Count - 1, Math.Floor(q * v.Count))], 3);
        return new { n = v.Count, p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = Math.Round(v[^1], 3) };
    }
}
