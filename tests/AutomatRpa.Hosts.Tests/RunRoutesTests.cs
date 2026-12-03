extern alias AgentHost;
extern alias CliHost;
extern alias CoreHost;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentHost::AutomatRpa.Agent.Connection;
using AgentHost::AutomatRpa.Agent.Credentials;
using AgentHost::AutomatRpa.Agent.Hosting;
using AgentHost::AutomatRpa.Agent.Steps;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using AgentProgram = AgentHost::AutomatRpa.Agent.Program;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The run, log and event routes of the public API on the real core host (RF-008, RF-015, RF-017,
/// RF-019, ADR-009; API specification, sections 4.4, 4.9 and 5): history with filters and keyset pages, the
/// trigger with parameter checks and idempotency, cancel and resume, step runs and attempts, logs as JSON text,
/// and the Server-Sent Events channel with per-event authorization, resumption and reset. Flows that must run
/// do so on the product's own agent, as in <see cref="ProductEndToEndTests"/>.</summary>
public sealed partial class RunRoutesTests : IAsyncDisposable
{
    private const string AdminPassword = "fake-Admin-pass-0001";
    private const string UserPassword = "fake-User-pass-0001";

    private const string Echo = """
        {"manifest_version":1,"name":"test.echo","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"message":{"type":"string","required":true}},
         "outputs":{"echo":{"type":"string"},"length":{"type":"int"}}}
        """;

    private const string Add = """
        {"manifest_version":1,"name":"test.add","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"a":{"type":"decimal","required":true},"b":{"type":"decimal","required":true}},
         "outputs":{"total":{"type":"decimal"}}}
        """;

    private static readonly string Python = new[] { "python3", "python" }.First(name =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, name)) || File.Exists(Path.Combine(d, name + ".exe"))));

    private static readonly AuditActor Tester = new("os_user", "S-1-5-21-1-2-3-500", "FAKE\\core-admin", "cli");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-runs-").FullName;
    private readonly CancellationTokenSource stop = new();
    private readonly List<HttpClient> clients = [];
    private readonly MemoryKeys keys = new();
    private CoreRuntime? core;
    private RunEventHub? hub;
    private SqliteConnection? routeConnection;
    private Task<AgentStop>? agent;
    private Task? flushing;
    private AgentService? service;
    private string? pinned;
    private string environmentId = string.Empty;

    private string Data => Path.Combine(directory, "core");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    private string AgentState => Path.Combine(directory, "agent");

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        foreach (var client in clients)
        {
            client.Dispose();
        }

        if (agent is not null)
        {
            try
            {
                await agent;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (flushing is not null)
        {
            await flushing;
        }

        service?.Dispose();
        if (core is not null)
        {
            await core.DisposeAsync();
        }

        if (hub is not null)
        {
            await hub.DisposeAsync();
        }

        routeConnection?.Dispose();
        keys.Dispose();
        stop.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A step process may still hold its directory for a moment.
        }

        Assert.Empty(leaks);
    }

    // ----- set-up -----

    /// <summary>Starts the core with the run routes, sets it up, publishes the step types and creates folders A and B.</summary>
    private async Task Start(string mode = "development", TimeSpan? scheduling = null, RunEventOptions? events = null, bool monitoring = false,
        AutomatRpa.Core.Scheduling.Notifications.SmtpClientOptions? smtp = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        core = await CoreRuntime.StartAsync(new CoreOptions(Data, "1.2.3-test")
        {
            // These tests log in a person per role and walk every route: the request limits have tests of their own.
            RateLimits = new() { LoginPerMinute = 0, RequestsPerMinute = 0 },
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\core-admin", "S-1-5-21-1-2-3-500", "interactive", 70, 1, true, true, false, false)),
            SchedulingInterval = scheduling ?? TimeSpan.FromMilliseconds(100),
            Sessions = new AutomatRpa.Core.Scheduling.Agents.AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 5000, LostAfterMs = 8000 },
            Smtp = smtp,
            NotificationInterval = TimeSpan.FromMilliseconds(200),
        }, cancellation: TestContext.Current.CancellationToken);
        var runtime = core;
        hub = RunEventHub.Start(core.DatabasePath, () => runtime.Setup.Current(), options: events ?? new RunEventOptions
        {
            Heartbeat = TimeSpan.FromMilliseconds(500),
            Revalidate = TimeSpan.FromMilliseconds(300),
        });
        routeConnection = PlatformDatabase.Open(core.DatabasePath);
        var services = new RunRouteServices(routeConnection, Data, hub, TimeProvider.System);
        core.ApiRoutes = api =>
        {
            RunRoutes.Map(api, services);
            if (monitoring)
            {
                MonitoringMap(api);
            }
        };
        var setup = Run("setup", "--name", "Fake Corp", "--mode", mode, "--admin", "root.admin", "--tls-self-signed", "localhost,127.0.0.1",
            "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", Socket);
        Assert.True(setup.Code == Cli.Ok, setup.Err);
        pinned = core.Setup.TlsKeyFingerprint();
        environmentId = core.Setup.Current()!.Environments.Single().Id;
        var step = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), TestContext.Current.CancellationToken);
        var files = new Dictionary<string, byte[]> { ["main.py"] = step };
        core.StepTypes!.Publish(environmentId, Echo, files, "custom", Tester);
        core.StepTypes.Publish(environmentId, Add, files, "custom", Tester);
        Execute("INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-a', @e, 'A', 0), ('folder-b', @e, 'B', 0);");
    }

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var input = new StringReader($"{AdminPassword}\nfake recovery passphrase 0001\n");
        return (Cli.Run(args, input, output, error), output.ToString(), error.ToString());
    }

    private void Execute(string sql)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@e", environmentId);
        command.ExecuteNonQuery();
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<T>();
        while (rows.Read())
        {
            list.Add(read(rows));
        }

        return list;
    }

    /// <summary>A local user with one role, on the whole environment or on one folder.</summary>
    private void User(string username, string role, string? folder = null)
    {
        var id = Guid.CreateVersion7().ToString();
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, @name, @name, 'local', @hash, 0);
            INSERT INTO role_grants (id, user_id, role, environment_id, folder_id, granted_by, granted_at) VALUES (@grant, @id, @role, @e, @folder, 'test', 0);
            """;
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@name", username);
        command.Parameters.AddWithValue("@hash", PasswordHasher.Hash(UserPassword));
        command.Parameters.AddWithValue("@grant", Guid.CreateVersion7().ToString());
        command.Parameters.AddWithValue("@role", role);
        command.Parameters.AddWithValue("@e", environmentId);
        command.Parameters.AddWithValue("@folder", (object?)folder ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>Publishes the test flow as <paramref name="key"/> in <paramref name="folder"/> and activates the version.</summary>
    private string Flow(string key, string folder)
    {
        var text = $$$"""
            schema: automatrpa/flow/v1
            id: {{{key}}}
            params:
              name: { type: string, required: true }
              amount: { type: decimal, required: true }
              note: { type: string, default: "fake note" }
            steps:
              - id: greet
                uses: test.echo@1.0.0
                with:
                  message: ${{ params.name }}
              - id: sum
                uses: test.add@1.0.0
                with:
                  a: ${{ params.amount }}
                  b: ${{ decimal(steps.greet.outputs.length) }}
            outputs:
              total: ${{ steps.sum.outputs.total }}
            """.ReplaceLineEndings("\n");
        var published = core!.PublishFlow(new FlowPublishRequest(environmentId, folder, key + ".flow.yaml", Encoding.UTF8.GetBytes(text), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.Code)));
        // The activation route belongs to the flow routes; a test sets the active version directly.
        Execute($"UPDATE flows SET active_version_id = '{published.VersionId}' WHERE id = '{published.FlowId}';");
        return published.FlowId!;
    }

    private async Task StartAgent(uint slots = 2)
    {
        var code = Run("agent", "enrollment-code", "--environment", core!.Setup.Current()!.Environments.Single().Name, "--admin-socket", Socket);
        Assert.True(code.Code == Cli.Ok, code.Err);
        var credentials = new AgentCredentialManager(AgentState, keys, TimeProvider.System);
        await credentials.EnrollAsync(new Uri($"https://localhost:{core.AgentAddress!.Port}"), code.Out.Trim(), "agent-runs", "9.8.7-test", TestContext.Current.CancellationToken);
        var logs = new AttemptLogShipper(TimeProvider.System);
        var work = AgentProgram.Attempts(AgentState, slots, [], Python, credentials, logs, TimeProvider.System, TextWriter.Null, null);
        flushing = logs.RunAsync(TimeSpan.FromMilliseconds(100), stop.Token);
        service = new AgentService(credentials, work, new AgentServiceOptions("9.8.7-test", slots, []), TextWriter.Null, TimeProvider.System);
        agent = service.RunAsync(stop.Token);
    }

    /// <summary>A client that trusts only the core's key and keeps its own cookies: one person.</summary>
    private HttpClient Client()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && CertificateFingerprints.Of(new X509Certificate2(certificate)) == pinned,
            },
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri(core!.ApiAddress!, "/api/v1/"), Timeout = Timeout.InfiniteTimeSpan };
        clients.Add(client);
        return client;
    }

    private sealed record Person(HttpClient Http, string Csrf);

    private async Task<Person> Login(string username, string? password = null)
    {
        var http = Client();
        var response = await http.PostAsJsonAsync("session", new { username, password = password ?? UserPassword }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
        return new Person(http, (string)body!["csrfToken"]!);
    }

    private static async Task<(HttpStatusCode Status, JsonObject? Body, HttpResponseMessage Response)> Send(
        Person person, HttpMethod method, string path, object? body = null, string? idempotencyKey = null, bool csrf = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = body is string raw ? new StringContent(raw, Encoding.UTF8, "application/json") : JsonContent.Create(body);
        }

        if (csrf && method != HttpMethod.Get)
        {
            request.Headers.Add(PublicApi.CsrfHeader, person.Csrf);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        var response = await person.Http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text) as JsonObject : null, response);
    }

    private static object RunBody(string flowId, string name = "Ana", object? amount = null, string? priority = null) => new
    {
        flow = new { id = flowId },
        parameters = new Dictionary<string, object> { ["name"] = name, ["amount"] = amount ?? "10.50" },
        priority = priority ?? "normal",
    };

    private static async Task<string> Trigger(Person person, string flowId, string name = "Ana", string? priority = null)
    {
        var (status, body, _) = await Send(person, HttpMethod.Post, "runs", RunBody(flowId, name, priority: priority));
        Assert.True(status == HttpStatusCode.Created, body?.ToJsonString());
        return (string)body!["id"]!;
    }

    private static async Task<T> Eventually<T>(Func<T> read, Func<T, bool> done, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private string State(string runId) => Query($"SELECT state FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();

    // ----- SSE client -----

    private sealed record Received(string? Id, string Event, string Data, DateTimeOffset At)
    {
        public JsonObject Json => (JsonObject)JsonNode.Parse(Data)!;
    }

    /// <summary>Reads a Server-Sent Events stream in the background, as a browser would.</summary>
    private sealed class EventStream : IDisposable
    {
        private readonly CancellationTokenSource closing = new();

        private EventStream(HttpResponseMessage response) => Response = response;

        public HttpResponseMessage Response { get; }

        public ConcurrentQueue<Received> Events { get; } = new();

        public ConcurrentQueue<string> Lines { get; } = new();

        public Task? Reading { get; private set; }

        public static async Task<EventStream> Open(HttpClient http, string path, string? lastEventId = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (lastEventId is not null)
            {
                request.Headers.Add("Last-Event-ID", lastEventId);
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            var stream = new EventStream(response);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                stream.Reading = stream.ReadAsync();
            }

            return stream;
        }

        private async Task ReadAsync()
        {
            try
            {
                using var reader = new StreamReader(await Response.Content.ReadAsStreamAsync(closing.Token));
                string? id = null, type = null, data = null;
                while (await reader.ReadLineAsync(closing.Token) is { } line)
                {
                    Lines.Enqueue(line);
                    if (line.Length == 0)
                    {
                        if (type is not null)
                        {
                            Events.Enqueue(new Received(id, type, data ?? string.Empty, DateTimeOffset.UtcNow));
                        }

                        (id, type, data) = (null, null, null);
                    }
                    else if (line.StartsWith("id: ", StringComparison.Ordinal))
                    {
                        id = line[4..];
                    }
                    else if (line.StartsWith("event: ", StringComparison.Ordinal))
                    {
                        type = line[7..];
                    }
                    else if (line.StartsWith("data: ", StringComparison.Ordinal))
                    {
                        // A second data line would be joined by a browser: the test keeps it visible.
                        data = data is null ? line[6..] : data + "\n" + line[6..];
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException)
            {
            }
        }

        public async Task<Received> WaitFor(Func<Received, bool> match, int seconds = 30)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                if (Events.FirstOrDefault(match) is { } found)
                {
                    return found;
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            throw new TimeoutException("the expected event did not arrive; got: " + string.Join(" | ", Events.Select(e => e.Event + " " + e.Data)));
        }

        public void Dispose()
        {
            closing.Cancel();
            Response.Dispose();
            closing.Dispose();
        }
    }

    // ----- tests: events -----

    /// <summary>Runs one flow on the agent with an /events client open, and returns what it received and the run.</summary>
    private async Task<(EventStream Stream, string RunId)> RunWithEvents()
    {
        await Start();
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        await StartAgent();
        var ops = await Login("ops");
        var events = await EventStream.Open(ops.Http, "events");
        Assert.Equal(HttpStatusCode.OK, events.Response.StatusCode);
        Assert.Equal("text/event-stream", events.Response.Content.Headers.ContentType?.MediaType);
        var runId = await Trigger(ops, flowId);
        await events.WaitFor(e => e.Event == "run.state" && e.Json["id"]?.GetValue<string>() == runId && e.Json["to"]?.GetValue<string>() is "succeeded" or "failed", 90);
        // The run's last rows are committed: wait until every one of them arrived.
        var count = Query($"SELECT count(*) FROM state_transitions WHERE run_id = '{runId}';", r => r.GetInt64(0)).Single();
        await Eventually(() => events.Events.Count(e => e.Json["runId"]?.GetValue<string>() == runId), n => n >= count, 10);
        return (events, runId);
    }

    [Fact]
    public async Task CA_015_1_a_state_change_reaches_an_events_client_within_5_seconds()
    {
        var (events, runId) = await RunWithEvents();
        using (events)
        {
            Assert.Equal("succeeded", State(runId));
            var notices = events.Events.Where(e => e.Json["runId"]?.GetValue<string>() == runId).ToList();
            Assert.NotEmpty(notices);
            // From the commit (the row's time) to the client: far below 5 s on one machine.
            var worst = notices.Max(n => n.At - DateTimeOffset.Parse((string)n.Json["at"]!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(worst < TimeSpan.FromSeconds(5), $"slowest notice took {worst}");
        }
    }

    [Fact]
    public async Task CA_015_1_under_the_reference_load_95_percent_of_the_transitions_reach_the_clients_within_5_seconds()
    {
        static bool IsTransition(Received e) => e.Event is "run.state" or "step.state" or "attempt.state";

        // Reference load on one machine (RNF-014, DEC-49): 40 runs queued at once on an agent with 10 slots, watched
        // by 5 people at the same time. Every notice of a run is timed from its commit (the row's time) to each client.
        const int Runs = 40, Watchers = 5;
        await Start();
        User("ops", "operator");
        var flowId = Flow("load", "folder-a");
        await StartAgent(slots: 10);
        var ops = await Login("ops");
        var streams = new List<EventStream>();
        for (var i = 0; i < Watchers; i++)
        {
            User($"watcher{i}", "reader");
            streams.Add(await EventStream.Open((await Login($"watcher{i}")).Http, "events"));
        }

        try
        {
            var runs = await Task.WhenAll(Enumerable.Range(0, Runs).Select(_ => Trigger(ops, flowId)));
            foreach (var run in runs)
            {
                await streams[0].WaitFor(e => e.Event == "run.state" && (string?)e.Json["id"] == run && (string?)e.Json["to"] is "succeeded" or "failed", 300);
            }

            var expected = Query("SELECT count(*) FROM state_transitions WHERE run_id IS NOT NULL;", r => r.GetInt64(0)).Single();
            foreach (var stream in streams)
            {
                await Eventually(() => stream.Events.Count(IsTransition), n => n >= expected, 30);
            }

            Assert.All(runs, r => Assert.Equal("succeeded", State(r)));
            var delays = streams.SelectMany(s => s.Events.Where(IsTransition))
                .Select(n => n.At - DateTimeOffset.Parse((string)n.Json["at"]!, System.Globalization.CultureInfo.InvariantCulture))
                .Order().ToList();
            Assert.True(expected * Watchers == delays.Count, "per stream: " + string.Join(", ", streams.Select(st => st.Events.Count(IsTransition))) + $" of {expected}");
            var p95 = delays[(int)Math.Ceiling(delays.Count * 0.95) - 1];
            TestContext.Current.SendDiagnosticMessage($"CA-015.1: {delays.Count} notices, p50 {delays[delays.Count / 2].TotalMilliseconds:0} ms, p95 {p95.TotalMilliseconds:0} ms, max {delays[^1].TotalMilliseconds:0} ms");
            Assert.True(p95 <= TimeSpan.FromSeconds(5), $"the 95th percentile took {p95}");
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }
        }
    }

    [Fact]
    public async Task CA_023_2_every_transition_of_a_run_its_step_runs_and_attempts_is_a_notice_with_from_to_and_at()
    {
        var (events, runId) = await RunWithEvents();
        using (events)
        {
            var history = Query($"SELECT entity_kind, entity_id, coalesce(from_state, ''), to_state, resource_version FROM state_transitions WHERE run_id = '{runId}' ORDER BY id;",
                r => (Kind: r.GetString(0), Id: r.GetString(1), From: r.GetString(2), To: r.GetString(3), Version: r.GetInt64(4)));
            var received = events.Events.Where(e => e.Json["runId"]?.GetValue<string>() == runId).Select(e =>
                (Kind: e.Event switch { "run.state" => "run", "step.state" => "step_run", _ => "attempt" }, Id: (string)e.Json["id"]!,
                    From: (string?)e.Json["from"] ?? string.Empty, To: (string)e.Json["to"]!, Version: (long)e.Json["version"]!)).ToList();

            Assert.Equal(history, received);
            Assert.Contains(history, h => h.Kind == "attempt");
            Assert.Contains(history, h => h.Kind == "step_run");
            Assert.All(events.Events.Where(e => e.Json["runId"] is not null), e =>
            {
                Assert.NotNull(e.Json["at"]);
                Assert.Matches("^[0-9a-f]{12}-[0-9]+$", e.Id!);
                Assert.Equal("development", (string?)e.Json["environment"]);
                Assert.Equal("folder-a", (string?)e.Json["folderId"]);
            });
            // Ids increase; notices carry no outputs or parameters (ADR-009).
            var sequence = events.Events.Where(e => e.Id is not null).Select(e => long.Parse(e.Id!.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture)).ToList();
            Assert.Equal(sequence.Order(), sequence);
            Assert.DoesNotContain(events.Events, e => e.Data.Contains("Ana", StringComparison.Ordinal) || e.Data.Contains("13.50", StringComparison.Ordinal));
            Assert.Contains(events.Events, e => e.Event == "queue.changed");
        }
    }

    [Fact]
    public async Task CA_015_4_a_user_without_a_role_in_a_folder_receives_no_notice_of_it()
    {
        await Start();
        User("ops", "operator");
        User("reader.a", "reader", "folder-a");
        User("nobody.here", "reader", "folder-b");
        var flowA = Flow("flow_a", "folder-a");
        var flowB = Flow("flow_b", "folder-b");
        var ops = await Login("ops");
        var readerA = await Login("reader.a");
        using var all = await EventStream.Open(ops.Http, "events");
        using var onlyA = await EventStream.Open(readerA.Http, "events");

        var runB = await Trigger(ops, flowB);
        var runA = await Trigger(ops, flowA);

        // Both runs leave the queue; the operator sees both.
        await all.WaitFor(e => e.Event == "run.state" && (string?)e.Json["id"] == runB && (string?)e.Json["to"] == "running");
        await all.WaitFor(e => e.Event == "run.state" && (string?)e.Json["id"] == runA && (string?)e.Json["to"] == "running");
        await onlyA.WaitFor(e => e.Event == "run.state" && (string?)e.Json["id"] == runA && (string?)e.Json["to"] == "running");
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Contains(all.Events, e => (string?)e.Json["runId"] == runB);
        Assert.DoesNotContain(onlyA.Events, e => (string?)e.Json["runId"] == runB || (string?)e.Json["folderId"] == "folder-b");
        Assert.Contains(onlyA.Events, e => e.Event == "step.state" && (string?)e.Json["runId"] == runA);
        // The same rule holds for the read routes (CA-019.7).
        var (status, _, _) = await Send(readerA, HttpMethod.Get, $"runs/{runB}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task ADR_009_a_reconnection_resumes_from_its_last_event_id_and_an_unknown_epoch_gets_reset()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        var ops = await Login("ops");
        var (_, page, _) = await Send(ops, HttpMethod.Get, "runs");
        var position = (string)page!["position"]!;

        // Two runs are triggered while no stream is open.
        var first = await Trigger(ops, flowId, "Ana");
        var second = await Trigger(ops, flowId, "Bia");
        await Eventually(() => hub!.Position, p => p != position, 10);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        using var resumed = await EventStream.Open(ops.Http, $"events?lastEventId={Uri.EscapeDataString(position)}");
        await resumed.WaitFor(e => (string?)e.Json["id"] == second);
        Assert.Equal([first, second], resumed.Events.Where(e => e.Event == "run.state").Select(e => (string)e.Json["id"]!));
        Assert.DoesNotContain(resumed.Events, e => e.Event == "reset");

        // From the last id it has, a client gets nothing twice.
        var last = resumed.Events.Last(e => e.Id is not null).Id!;
        using var again = await EventStream.Open(ops.Http, "events", lastEventId: last);
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(again.Events, e => e.Event == "run.state");
        Assert.Contains(again.Lines, l => l == ": heartbeat");

        // An id of another epoch (a restarted core) gets reset with the current position.
        using var stale = await EventStream.Open(ops.Http, "events", lastEventId: "000000000000-5");
        var reset = await stale.WaitFor(e => e.Event == "reset");
        Assert.Equal(hub!.Position, reset.Id);
    }

    [Fact]
    public async Task ADR_009_a_slow_client_is_removed_and_told_to_reset_and_old_events_leave_the_buffer()
    {
        await Start(events: new RunEventOptions { ClientQueue = 3, BufferCapacity = 5 });
        var subscription = hub!.Subscribe(null);
        for (var i = 0; i < 4; i++)
        {
            hub.Publish("queue.changed", environmentId, null, null, null, new JsonObject { ["type"] = "queue.changed" });
        }

        // The queue held three; the fourth removed the client, whose stream then ends with reset.
        Assert.True(subscription.Overflowed);
        var queued = 0;
        while (subscription.Reader.TryRead(out _))
        {
            queued++;
        }

        Assert.Equal(3, queued);
        Assert.False(await subscription.Reader.WaitToReadAsync(TestContext.Current.CancellationToken));
        for (var i = 0; i < 6; i++)
        {
            hub.Publish("queue.changed", environmentId, null, null, null, new JsonObject { ["type"] = "queue.changed" });
        }

        // Only the last five stay: an id before them gets reset, one inside them its successors.
        Assert.True(hub.Subscribe(hub.Id(2)).Reset);
        var inside = hub.Subscribe(hub.Id(8));
        Assert.False(inside.Reset);
        Assert.Equal([9L, 10L], inside.Replay.Select(n => n.Seq));
        subscription.Dispose();
        inside.Dispose();
    }

    [Fact]
    public async Task ADR_009_a_closed_session_ends_its_stream_with_session_expired_and_streams_are_limited()
    {
        await Start();
        User("ops", "operator");
        var ops = await Login("ops");
        using var events = await EventStream.Open(ops.Http, "events");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        var before = Query("SELECT last_activity_at FROM sessions;", r => r.GetInt64(0)).Single();

        // Three streams per identity (DEC-112): the fourth is refused.
        using var second = await EventStream.Open(ops.Http, "events");
        using var third = await EventStream.Open(ops.Http, "events");
        using var fourth = await EventStream.Open(ops.Http, "events");
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.Response.StatusCode);
        Assert.Contains("stream.limit", await fourth.Response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.True(fourth.Response.Headers.RetryAfter is not null);

        // The stream does not renew the session (ADR-009).
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.Equal(before, Query("SELECT last_activity_at FROM sessions;", r => r.GetInt64(0)).Single());

        var (status, _, _) = await Send(ops, HttpMethod.Delete, "session");
        Assert.Equal(HttpStatusCode.NoContent, status);
        await events.WaitFor(e => e.Event == "session-expired", 5);
        await events.Reading!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    // ----- tests: logs -----

    [Fact]
    public async Task T_09_log_lines_leave_only_as_json_text_and_cannot_forge_an_event()
    {
        await Start();
        User("ops", "operator");
        User("reader", "reader");
        User("reader.b", "operator", "folder-b");
        var flowId = Flow("greet", "folder-a");
        await StartAgent();
        var ops = await Login("ops");
        var runId = await Trigger(ops, flowId);
        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed", 90));
        var attempt = Query($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND s.node_id = 'greet';",
            r => r.GetString(0)).Single();
        await Eventually(() => Logs(runId, attempt).Count, n => n >= 1, 10);
        // The agent ships its lines in batches: wait until the count holds still before appending after them.
        for (var (before, stable) = (-1, 0); stable < 3;)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            var now = Logs(runId, attempt).Count;
            (before, stable) = (now, now == before ? stable + 1 : 0);
        }

        var hostile = new[] { "event: run.state", "data: {\"type\":\"reset\"}", "line\nevent: reset\n\nid: 1", "<script>alert(1)</script>", "cr\r\rid: x", "u2028\u2028end" };
        var existing = Logs(runId, attempt).Count;
        AppendLogs(runId, attempt, hostile.Select((m, i) => new RunLogLine(existing + i + 1, DateTimeOffset.UtcNow, i == 3 ? "error" : "info", "step", m, false)).ToList());

        var (status, page, response) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}/logs?limit=200");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(hostile, page!["items"]!.AsArray().Skip(existing).Select(l => (string)l!["message"]!));
        Assert.Equal(existing + hostile.Length, (long)page["position"]!);
        // Paging, the level filter and the text search.
        var (_, paged, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}/logs?after={existing}&limit=2");
        Assert.Equal([existing + 1L, existing + 2L], paged!["items"]!.AsArray().Select(l => (long)l!["seq"]!));
        var (_, errors, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}/logs?level=error");
        Assert.Equal("<script>alert(1)</script>", (string)errors!["items"]!.AsArray().Single()!["message"]!);
        var (_, found, _) = await Send(ops, HttpMethod.Get, "attempts/" + attempt + "/logs?q=alert");
        Assert.Equal("<script>alert(1)</script>", (string)found!["items"]!.AsArray().Single()!["message"]!);
        // Search text is a phrase, never full-text syntax: quotes and operators find nothing and break nothing.
        var (quoted, none, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}/logs?q={Uri.EscapeDataString("\"x\" OR NEAR(")}");
        Assert.Equal(HttpStatusCode.OK, quoted);
        Assert.Empty(none!["items"]!.AsArray());
        var (_, echoing, _) = await Send(ops, HttpMethod.Get, "attempts/" + attempt + "/logs?q=echoing");
        Assert.Equal("echoing", (string)echoing!["items"]!.AsArray().Single()!["message"]!);

        // The live stream: only log events, one JSON line each, then the end of the finished attempt.
        using var stream = await EventStream.Open(ops.Http, $"attempts/{attempt}/logs/stream?after=0");
        await stream.WaitFor(e => e.Event == "end", 10);
        Assert.Equal(existing + hostile.Length, stream.Events.Count(e => e.Event == "log"));
        Assert.Equal(["log", "end"], stream.Events.Select(e => e.Event).Distinct());
        Assert.Equal(hostile, stream.Events.Where(e => e.Event == "log").Skip(existing).Select(e => (string)e.Json["message"]!));
        Assert.All(stream.Events, e => Assert.DoesNotContain('\n', e.Data));

        // Resumed by position (Last-Event-ID), not by the event buffer.
        using var resumed = await EventStream.Open(ops.Http, $"attempts/{attempt}/logs/stream", lastEventId: (existing + 4).ToString(System.Globalization.CultureInfo.InvariantCulture));
        await resumed.WaitFor(e => e.Event == "end", 10);
        Assert.Equal([existing + 5L, existing + 6L], resumed.Events.Where(e => e.Event == "log").Select(e => (long)e.Json["seq"]!));

        // data.view: a reader sees the run but not its logs; outside the folder, nothing.
        var reader = await Login("reader");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, $"attempts/{attempt}/logs")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(reader, HttpMethod.Get, $"attempts/{attempt}")).Status);
        var outsider = await Login("reader.b");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(outsider, HttpMethod.Get, $"attempts/{attempt}/logs")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(outsider, HttpMethod.Get, $"attempts/{attempt}")).Status);
        using var refused = await EventStream.Open(reader.Http, $"attempts/{attempt}/logs/stream");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Response.StatusCode);

        // The step runs and an attempt, with the agent's name and the step type (DEC-44).
        var (_, steps, _) = await Send(ops, HttpMethod.Get, $"runs/{runId}/step-runs");
        Assert.Equal(["greet", "sum"], steps!["items"]!.AsArray().Select(s => (string)s!["nodeId"]!));
        Assert.All(steps["items"]!.AsArray(), s => Assert.Equal("succeeded", (string?)s!["state"]));
        Assert.Equal("test.echo", (string?)steps["items"]![0]!["stepType"]!["name"]);
        Assert.Equal("agent-runs", (string?)steps["items"]![0]!["attempts"]![0]!["agent"]);
        Assert.NotNull(steps["position"]);
        var stepRunId = (string)steps["items"]![0]!["id"]!;
        var (stepStatus, step, _) = await Send(ops, HttpMethod.Get, $"step-runs/{stepRunId}");
        Assert.Equal((HttpStatusCode.OK, attempt), (stepStatus, (string)step!["attempts"]![0]!["id"]!));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(outsider, HttpMethod.Get, $"step-runs/{stepRunId}")).Status);
        var (_, run, _) = await Send(ops, HttpMethod.Get, $"runs/{runId}");
        Assert.Equal(("succeeded", "manual", "ops"), ((string)run!["state"]!, (string)run["triggerKind"]!, (string)run["triggeredBy"]!));
    }

    [Fact]
    public async Task DEC_161_an_attempt_shows_its_masked_error_only_to_who_may_read_the_runs_data()
    {
        await Start();
        User("ops", "operator");
        User("reader", "reader");
        var flowId = Flow("greet", "folder-a");
        await StartAgent();
        var ops = await Login("ops");
        var runId = await Trigger(ops, flowId);
        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed", 90));
        var attempt = Query($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND s.node_id = 'greet';",
            r => r.GetString(0)).Single();

        // No error recorded: null.
        var (status, none, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(none!.AsObject().ContainsKey("error"));
        Assert.Null(none["error"]);

        // What the core records for a failed attempt (already masked, CA-003.6), untrusted text served as JSON (T-09).
        var path = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using (var store = RunStore.Open(Path.Combine(Data, path)))
        {
            store.WriteAttemptError(attempt, new AttemptError("permanent", "driver exited: <b>no module</b> ***", "{\"exitCode\":1}"), DateTimeOffset.UtcNow);
        }

        var (_, shown, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}");
        Assert.Equal("permanent", (string?)shown!["error"]!["category"]);
        Assert.Equal("driver exited: <b>no module</b> ***", (string?)shown["error"]!["message"]);
        Assert.False(shown["error"]!.AsObject().ContainsKey("details"));

        // A reader sees the attempt but not its data (data.view): no error.
        var reader = await Login("reader");
        var (readerStatus, hidden, _) = await Send(reader, HttpMethod.Get, $"attempts/{attempt}");
        Assert.Equal(HttpStatusCode.OK, readerStatus);
        Assert.Null(hidden!["error"]);

        // A run without its store (Data model, section 8.2) still serves the attempt, with no error.
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Path.Combine(Data, path), RunStore.FileName + "*"))
        {
            File.Delete(file);
        }

        var (lostStatus, lost, _) = await Send(ops, HttpMethod.Get, $"attempts/{attempt}");
        Assert.Equal(HttpStatusCode.OK, lostStatus);
        Assert.Null(lost!["error"]);
    }

    private List<RunLogLine> Logs(string runId, string attempt)
    {
        var path = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(Path.Combine(Data, path));
        return [.. store.Logs(attempt)];
    }

    /// <summary>Stands for the agent sending more lines: the core's own store writes them.</summary>
    [Fact]
    public async Task CA_013_3_a_failure_screenshot_is_listed_with_the_run_and_shown_inline_only_when_it_is_a_png()
    {
        await Start();
        User("ops", "operator");
        User("reader", "reader");
        User("ops.b", "operator", "folder-b");
        var flowId = Flow("greet", "folder-a");
        await StartAgent();
        var ops = await Login("ops");
        var runId = await Trigger(ops, flowId);
        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed", 90));
        var (stepRun, attempt) = Query($"SELECT s.id, a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND s.node_id = 'greet';",
            r => (r.GetString(0), r.GetString(1))).Single();
        // What the core stores for a failed browser step (the end-to-end path is CA_013_3 of the integration tests):
        // a PNG screenshot, a "screenshot" whose bytes are no PNG, and a trace.
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var html = "<html><script>alert(1)</script></html>"u8.ToArray();
        var runDirectory = Path.Combine(Data, Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single());
        var stored = new[]
        {
            (Id: Guid.NewGuid().ToString(), Name: "screenshot", Kind: "screenshot", Media: "image/png", Bytes: png),
            (Id: Guid.NewGuid().ToString(), Name: "page\"; x=1.png", Kind: "screenshot", Media: "image/png", Bytes: html),
            (Id: Guid.NewGuid().ToString(), Name: "trace-1.zip", Kind: "trace", Media: "application/zip", Bytes: "PK fake"u8.ToArray()),
        };
        using (var store = RunStore.Open(runDirectory))
        {
            store.WriteOutputs(stepRun, [], [], [.. stored.Select(a => new StoredArtifact(a.Id, stepRun, attempt, a.Name, a.Kind, a.Media, a.Bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(a.Bytes))))], DateTimeOffset.UtcNow);
        }

        foreach (var a in stored)
        {
            Directory.CreateDirectory(Path.Combine(runDirectory, "artifacts"));
            File.WriteAllBytes(Path.Combine(runDirectory, "artifacts", a.Id), a.Bytes);
            Execute($"INSERT INTO artifact_locations (artifact_id, run_id) VALUES ('{a.Id}', '{runId}');");
        }

        var (listed, list, _) = await Send(ops, HttpMethod.Get, $"runs/{runId}/artifacts");
        var (_, one, _) = await Send(ops, HttpMethod.Get, $"artifacts/{stored[0].Id}");
        var (shown, _, image) = await Send(ops, HttpMethod.Get, $"artifacts/{stored[0].Id}/content");
        var (_, _, forged) = await Send(ops, HttpMethod.Get, $"artifacts/{stored[1].Id}/content");
        var (_, _, trace) = await Send(ops, HttpMethod.Get, $"artifacts/{stored[2].Id}/content");

        Assert.Equal(HttpStatusCode.OK, listed);
        Assert.Equal(stored.Select(a => a.Id).Order(StringComparer.Ordinal), list!["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal));
        Assert.Equal(("screenshot", "screenshot", attempt, runId, 11L), ((string)one!["name"]!, (string)one["kind"]!, (string)one["attemptId"]!, (string)one["runId"]!, (long)one["sizeBytes"]!));
        Assert.Equal(HttpStatusCode.OK, shown);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", image.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(png, await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        foreach (var response in new[] { image, forged, trace })
        {
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("sandbox", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }

        // A screenshot whose bytes are not a PNG, and any other file, are attachments the browser does not interpret.
        Assert.Equal(("application/octet-stream", "attachment"), (forged.Content.Headers.ContentType?.MediaType, forged.Content.Headers.ContentDisposition?.DispositionType));
        Assert.DoesNotContain(";", forged.Content.Headers.ContentDisposition!.FileName!.Trim('"'), StringComparison.Ordinal);
        Assert.Equal(("application/octet-stream", "attachment"), (trace.Content.Headers.ContentType?.MediaType, trace.Content.Headers.ContentDisposition?.DispositionType));
        // Every download is audited (RNF-016); the content never.
        Assert.Equal(3, Query($"SELECT COUNT(*) FROM audit_events WHERE action = 'artifact.download' AND target_id IN ('{stored[0].Id}', '{stored[1].Id}', '{stored[2].Id}');", r => r.GetInt64(0)).Single());

        // data.view is needed; another folder sees nothing; an unknown id is not found.
        var reader = await Login("reader");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, $"runs/{runId}/artifacts")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, $"artifacts/{stored[0].Id}/content")).Status);
        Assert.Equal(["GET /artifacts/{artifactId}/content", "GET /runs/{runId}/artifacts"],
            Query("SELECT json_extract(detail, '$.operation') FROM audit_events WHERE action = 'authorization.denied' AND actor_label = 'reader' ORDER BY 1;", r => r.GetString(0)));
        var other = await Login("ops.b");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(other, HttpMethod.Get, $"artifacts/{stored[0].Id}/content")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(other, HttpMethod.Get, $"runs/{runId}/artifacts")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(ops, HttpMethod.Get, $"artifacts/{Guid.NewGuid()}")).Status);
        // A file gone with the purge answers 410.
        File.Delete(Path.Combine(runDirectory, "artifacts", stored[2].Id));
        Assert.Equal(HttpStatusCode.Gone, (await Send(ops, HttpMethod.Get, $"artifacts/{stored[2].Id}/content")).Status);
    }

    private void AppendLogs(string runId, string attempt, IReadOnlyList<RunLogLine> lines)
    {
        var path = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(Path.Combine(Data, path));
        store.AppendLogs(attempt, lines);
    }

    // ----- tests: trigger, history, control -----

    [Fact]
    public async Task CA_017_2_two_triggers_with_the_same_idempotency_key_create_one_run()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        var ops = await Login("ops");

        var first = await Send(ops, HttpMethod.Post, "runs", RunBody(flowId), idempotencyKey: "fake-key-0001");
        var second = await Send(ops, HttpMethod.Post, "runs", RunBody(flowId), idempotencyKey: "fake-key-0001");
        var other = await Send(ops, HttpMethod.Post, "runs", RunBody(flowId, "Bia"), idempotencyKey: "fake-key-0001");

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal($"/api/v1/runs/{first.Body!["id"]}", first.Response.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal("true", second.Response.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal((string?)first.Body["id"], (string?)second.Body!["id"]);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "idempotency_key_reused"), (other.Status, (string?)other.Body!["code"]));
        Assert.Equal(1L, Query("SELECT count(*) FROM runs;", r => r.GetInt64(0)).Single());
        // Audited once, in the run's transaction (RF-020).
        Assert.Equal(1L, Query("SELECT count(*) FROM audit_events WHERE action = 'run.create' AND result = 'allowed';", r => r.GetInt64(0)).Single());
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"),
            ((await Send(ops, HttpMethod.Post, "runs", RunBody(flowId), idempotencyKey: "short")).Status, "validation.failed"));
    }

    [Fact]
    public async Task CA_010_1_a_parameter_of_the_wrong_type_is_refused_before_the_queue()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        var ops = await Login("ops");

        var wrongType = await Send(ops, HttpMethod.Post, "runs", RunBody(flowId, amount: 10.5));
        var missing = await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = flowId }, parameters = new { name = "Ana" } });
        var unknown = await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = flowId }, parameters = new { name = "Ana", amount = "1", extra = 1 } });

        foreach (var (status, body, _) in new[] { wrongType, missing, unknown })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "params.invalid"), (status, (string?)body!["code"]));
        }

        Assert.Equal("parameters.amount", (string?)wrongType.Body!["errors"]![0]!["path"]);
        Assert.Equal("parameters.extra", (string?)unknown.Body!["errors"]![0]!["path"]);
        Assert.Equal(0L, Query("SELECT count(*) FROM runs;", r => r.GetInt64(0)).Single());

        // A valid trigger stores the parameters with the declared default.
        var runId = await Trigger(ops, flowId);
        var path = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(Path.Combine(Data, path));
        Assert.Equal(["amount", "name", "note"], store.Parameters().Keys.Order(StringComparer.Ordinal));
        Assert.Equal("\"fake note\"", store.Parameters()["note"].ValueJson);
    }

    [Fact]
    public async Task CA_015_3_each_history_filter_returns_the_expected_runs_and_CA_015_2_a_queued_run_shows_its_position()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowA = Flow("flow_a", "folder-a");
        var flowB = Flow("flow_b", "folder-b");
        var ops = await Login("ops");
        var a1 = await Trigger(ops, flowA, "A1", "low");
        var b1 = await Trigger(ops, flowB, "B1");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var middle = DateTimeOffset.UtcNow;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var a2 = await Trigger(ops, flowA, "A2", "high");
        var b2 = await Trigger(ops, flowB, "B2");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(ops, HttpMethod.Post, $"runs/{b2}/cancel")).Status);

        async Task<List<string>> Ids(string query) =>
            [.. (await Send(ops, HttpMethod.Get, "runs" + query)).Body!["items"]!.AsArray().Select(r => (string)r!["id"]!)];

        Assert.Equal([b2, a2, b1, a1], await Ids(string.Empty));
        Assert.Equal([a2, a1], await Ids($"?flow={flowA}"));
        Assert.Equal([b2, b1], await Ids("?folder=folder-b"));
        Assert.Equal([b2], await Ids("?state=cancelled"));
        Assert.Equal([a2, b1, a1], await Ids("?state=queued,running"));
        Assert.Equal([b2, a2, b1, a1], await Ids("?trigger=manual"));
        Assert.Empty(await Ids("?trigger=schedule"));
        var cut = Uri.EscapeDataString(middle.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal([b2, a2], await Ids($"?requestedFrom={cut}"));
        Assert.Equal([b1, a1], await Ids($"?requestedTo={cut}"));
        // The queue in dispatch order: priority, then arrival (CA-008.1), with the position and the reason.
        Assert.Equal([a2, b1, a1], await Ids("?sort=queue"));
        var (_, run, response) = await Send(ops, HttpMethod.Get, $"runs/{a1}");
        Assert.Equal((3L, "waiting_global_limit"), ((long)run!["queue"]!["position"]!, (string)run["queue"]!["reason"]!));
        Assert.Equal($"\"{run["version"]}\"", response.Headers.ETag?.Tag);
        Assert.Null(run["cancelRequestedAt"]?.GetValue<string>());

        // Keyset pages: stable, no total, one cursor per page (Q-AP.7).
        var page1 = (await Send(ops, HttpMethod.Get, "runs?limit=3")).Body!;
        var cursor = (string)page1["page"]!["nextCursor"]!;
        Assert.Equal(3, page1["items"]!.AsArray().Count);
        var page2 = (await Send(ops, HttpMethod.Get, $"runs?limit=3&cursor={cursor}")).Body!;
        Assert.Equal([a1], page2["items"]!.AsArray().Select(r => (string)r!["id"]!));
        Assert.Null(page2["page"]!["nextCursor"]?.GetValue<string>());
        var queuePage = (await Send(ops, HttpMethod.Get, "runs?sort=queue&limit=1")).Body!;
        Assert.Equal([b1], await Ids($"?sort=queue&limit=1&cursor={queuePage["page"]!["nextCursor"]}"));
        Assert.Matches("^[0-9a-f]{12}-[0-9]+$", (string)page1["position"]!);
        foreach (var bad in new[] { "?state=nope", "?trigger=nope", "?limit=0", "?limit=201", "?sort=name", "?cursor=nope", $"?sort=queue&cursor={cursor}", "?requestedFrom=yesterday" })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), ((await Send(ops, HttpMethod.Get, "runs" + bad)).Status, "validation.failed"));
        }
    }

    [Fact]
    public async Task RF_008_a_running_run_is_asked_to_stop_and_ends_cancelled_and_a_run_that_did_not_fail_is_not_resumable()
    {
        await Start();
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        var ops = await Login("ops");
        // Without an agent the run leaves the queue and waits running for a slot.
        var running = await Trigger(ops, flowId);
        Assert.Equal("running", await Eventually(() => State(running), s => s == "running", 10));

        // DEC-21: only a failed run is resumed; a running one is a conflict.
        var resume = await Send(ops, HttpMethod.Post, $"runs/{running}/resume");
        Assert.Equal((HttpStatusCode.Conflict, "run.not_resumable"), (resume.Status, (string?)resume.Body!["code"]));
        Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), ((await Send(ops, HttpMethod.Post, $"runs/{running}/cancel", csrf: false)).Status, "csrf.invalid"));

        // RF-008: the cancel of a running run is accepted, and the engine cancels its steps and ends it.
        var cancel = await Send(ops, HttpMethod.Post, $"runs/{running}/cancel");
        Assert.Equal(HttpStatusCode.Accepted, cancel.Status);
        Assert.Equal("cancelled", await Eventually(() => State(running), s => s == "cancelled", 10));

        var again = await Send(ops, HttpMethod.Post, $"runs/{running}/cancel");
        Assert.Equal((HttpStatusCode.Conflict, "run.not_cancellable"), (again.Status, (string?)again.Body!["code"]));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(ops, HttpMethod.Post, $"runs/{Guid.CreateVersion7()}/cancel")).Status);
    }

    [Fact]
    public async Task CA_017_3_errors_carry_a_code_and_the_correlation_id_and_never_a_stack_trace_or_an_internal_path()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowId = Flow("greet", "folder-a");
        var ops = await Login("ops");
        var cases = new List<(HttpStatusCode, JsonObject?, HttpResponseMessage)>
        {
            await Send(ops, HttpMethod.Post, "runs", "{not json"),
            await Send(ops, HttpMethod.Post, "runs", "[1]"),
            await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = Guid.CreateVersion7().ToString() } }),
            await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = flowId }, version = 1 }),
            await Send(ops, HttpMethod.Post, "runs", new { flow = new { key = "greet" }, parameters = new { name = 5, amount = "1" } }),
            await Send(ops, HttpMethod.Get, $"runs/{Guid.CreateVersion7()}"),
            await Send(ops, HttpMethod.Get, $"runs/{Guid.CreateVersion7()}/step-runs"),
            await Send(ops, HttpMethod.Get, $"attempts/{Guid.CreateVersion7()}/logs"),
            await Send(ops, HttpMethod.Get, "runs?cursor=%00%01"),
        };

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.NotFound, HttpStatusCode.UnprocessableEntity,
            HttpStatusCode.UnprocessableEntity, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.UnprocessableEntity],
            cases.Select(c => c.Item1));
        foreach (var (_, body, response) in cases)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.False(string.IsNullOrEmpty((string?)body!["code"]));
            Assert.Equal(response.Headers.GetValues(PublicApi.CorrelationHeader).Single(), (string?)body["correlationId"]);
            var text = body.ToJsonString();
            Assert.DoesNotContain(" at ", text, StringComparison.Ordinal);
            Assert.DoesNotContain(directory, text, StringComparison.Ordinal);
            Assert.DoesNotContain(".cs", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Exception", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CA_017_1_every_run_log_and_event_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        var specified = Operations().Where(o => o.Tags.Overlaps(["Runs", "Logs and artifacts", "Events"]))
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        // What the routes map, read from their endpoints.
        var app = WebApplication.CreateSlimBuilder().Build();
        RunRoutes.Map(app.MapGroup(string.Empty), new RunRouteServices(routeConnection!, Data, hub!, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), RunRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    internal sealed record Operation(string Method, string Path, HashSet<string> Tags, string Permission);

    /// <summary>The operations of docs/api/openapi.yaml with their tags and x-permission, read line by line.</summary>
    internal static List<Operation> Operations()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AutomatRpa.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var result = new List<Operation>();
        string? path = null, method = null;
        HashSet<string> tags = [];
        foreach (var line in File.ReadLines(Path.Combine(root, "docs", "api", "openapi.yaml")))
        {
            if (line == "components:")
            {
                break;
            }

            if (Regex.Match(line, "^  (/[^:]*):$") is { Success: true } p)
            {
                path = p.Groups[1].Value;
            }
            else if (Regex.Match(line, "^    (get|post|put|delete|patch):$") is { Success: true } m)
            {
                (method, tags) = (m.Groups[1].Value.ToUpperInvariant(), []);
            }
            else if (Regex.Match(line, @"^      tags: \[(.*)\]$") is { Success: true } t)
            {
                tags = [.. t.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)];
            }
            else if (Regex.Match(line, "^      x-permission: (.*)$") is { Success: true } x && path is not null && method is not null)
            {
                result.Add(new Operation(method, path, tags, x.Groups[1].Value.Trim()));
            }
        }

        return result;
    }

    [Fact]
    public async Task CA_019_1_the_run_and_event_routes_allow_and_refuse_by_the_permission_matrix()
    {
        // Production: the Developer holds run.trigger and run.control only in development (RF-019).
        await Start(mode: "production", scheduling: TimeSpan.FromHours(1));
        var roles = new[] { "administrator", "developer", "approver", "operator", "reader", "auditor" };
        foreach (var role in roles.Where(r => r != "administrator"))
        {
            User(role + ".user", role);
        }

        var flowId = Flow("greet", "folder-a");
        var people = new Dictionary<string, Person>(StringComparer.Ordinal) { ["administrator"] = await Login("root.admin", AdminPassword) };
        foreach (var role in roles.Where(r => r != "administrator"))
        {
            people[role] = await Login(role + ".user");
        }

        var operatorRun = await Trigger(people["operator"], flowId);
        foreach (var role in roles)
        {
            var person = people[role];
            var mayTrigger = role == "operator";
            Assert.Equal(HttpStatusCode.OK, (await Send(person, HttpMethod.Get, "runs")).Status);
            Assert.Equal(HttpStatusCode.OK, (await Send(person, HttpMethod.Get, $"runs/{operatorRun}")).Status);
            Assert.Equal(HttpStatusCode.OK, (await Send(person, HttpMethod.Get, $"runs/{operatorRun}/step-runs")).Status);
            var trigger = await Send(person, HttpMethod.Post, "runs", RunBody(flowId));
            Assert.Equal(mayTrigger ? HttpStatusCode.Created : HttpStatusCode.Forbidden, trigger.Status);
            if (!mayTrigger)
            {
                Assert.Equal("permission.denied", (string?)trigger.Body!["code"]);
            }

            var target = mayTrigger ? (string)trigger.Body!["id"]! : operatorRun;
            Assert.Equal(mayTrigger ? HttpStatusCode.Accepted : HttpStatusCode.Forbidden, (await Send(person, HttpMethod.Post, $"runs/{target}/cancel")).Status);
            Assert.Equal(mayTrigger ? HttpStatusCode.Conflict : HttpStatusCode.Forbidden, (await Send(person, HttpMethod.Post, $"runs/{target}/resume")).Status);
            using var events = await EventStream.Open(person.Http, "events");
            Assert.Equal(HttpStatusCode.OK, events.Response.StatusCode);
        }

        Assert.Equal("queued", State(operatorRun));
        Assert.Equal(1L, Query("SELECT count(*) FROM audit_events WHERE action = 'run.cancel';", r => r.GetInt64(0)).Single());
        // CA-020.4: every refusal is recorded once, with the operation, though the run routes record none of their own.
        var refusals = Query("SELECT json_extract(detail, '$.operation') FROM audit_events WHERE action = 'authorization.denied' AND result = 'denied' AND correlation_id IS NOT NULL;",
            r => r.GetString(0));
        foreach (var operation in new[] { "POST /runs", "POST /runs/{runId}/cancel", "POST /runs/{runId}/resume" })
        {
            Assert.Equal(roles.Length - 1, refusals.Count(o => o == operation));
        }
    }

    [Fact]
    public async Task CA_019_7_an_operator_of_folder_a_neither_lists_nor_triggers_nor_sees_the_runs_of_folder_b()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        User("ops.a", "operator", "folder-a");
        var flowA = Flow("flow_a", "folder-a");
        var flowB = Flow("flow_b", "folder-b");
        var ops = await Login("ops");
        var opsA = await Login("ops.a");
        var runB = await Trigger(ops, flowB);
        var runA = await Trigger(opsA, flowA);

        var list = (await Send(opsA, HttpMethod.Get, "runs")).Body!["items"]!.AsArray().Select(r => (string)r!["id"]!);
        Assert.Equal([runA], list);
        Assert.Empty((await Send(opsA, HttpMethod.Get, "runs?folder=folder-b")).Body!["items"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(opsA, HttpMethod.Get, $"runs/{runB}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(opsA, HttpMethod.Get, $"runs/{runB}/step-runs")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(opsA, HttpMethod.Post, $"runs/{runB}/cancel")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(opsA, HttpMethod.Post, "runs", RunBody(flowB))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(opsA, HttpMethod.Post, "runs", new
        {
            flow = new { key = "flow_b" },
            parameters = new { name = "Ana", amount = "1" },
        })).Status);
        Assert.Equal(1L, Query($"SELECT count(*) FROM runs WHERE flow_id = '{flowB}';", r => r.GetInt64(0)).Single());
    }

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }

    /// <summary>An in-memory key store standing for the CNG machine keys, which exist only on Windows.</summary>
    private sealed class MemoryKeys : IMachineKeyStore, IDisposable
    {
        private readonly Dictionary<string, ECDsa> stored = new(StringComparer.Ordinal);

        public X509Certificate2 Create(string name, string subject)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            lock (stored)
            {
                stored.Add(name, key);
            }

            var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(400));
            return Open(name, created.RawData)!;
        }

        public X509Certificate2? Open(string name, byte[] certificate)
        {
            lock (stored)
            {
                if (!stored.TryGetValue(name, out var key))
                {
                    return null;
                }

                using var publicOnly = X509CertificateLoader.LoadCertificate(certificate);
                using var withKey = publicOnly.CopyWithPrivateKey(key);
                return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
            }
        }

        public void Delete(string name)
        {
            lock (stored)
            {
                if (stored.Remove(name, out var key))
                {
                    key.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (stored)
            {
                foreach (var key in stored.Values)
                {
                    key.Dispose();
                }

                stored.Clear();
            }
        }
    }
}
