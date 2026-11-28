using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Scheduling.Notifications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the metrics and health routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate.</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Mail">The installation's mail settings, to say whether notifications can leave.</param>
/// <param name="ProductVersion">The core's version.</param>
/// <param name="Clock">The clock.</param>
public sealed record MonitoringRouteServices(SqliteConnection Connection, Func<Installation?> Installation, IMailSettings? Mail, string ProductVersion, TimeProvider Clock);

/// <summary>The metrics in an open format and the detailed health of the core (RF-015, CA-015.6, RNF-006; API
/// specification, section 4.9), both under <c>metrics.read</c>, held by the Administrator, the Operator and service
/// account tokens that carry it. The metrics use the Prometheus text exposition format (version 0.0.4) and count runs
/// with the very conditions of <c>GET /runs</c> (environment, the folders the caller reads, <c>requestedFrom</c> and
/// <c>requestedTo</c>), so they agree with the history for the same period (CA-015.6). Neither route carries a
/// parameter, an output, an address or a secret.</summary>
public static class MonitoringRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /metrics"] = Identity.Permissions.MetricsRead,
        ["GET /health"] = Identity.Permissions.MetricsRead,
    };

    /// <summary>How long the oldest pending notification may wait before the health is <c>degraded</c>.</summary>
    public static readonly TimeSpan NotificationLag = TimeSpan.FromMinutes(15);

    private static readonly string[] EndedStates = ["succeeded", "failed", "cancelled", "expired"];

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, MonitoringRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var metrics = new RunMetrics(services.Connection);
        api.MapGet("/metrics", (HttpContext http) => Metrics(http, services, metrics));
        api.MapGet("/health", (HttpContext http) => Health(http, services));
    }

    /// <summary>The environments the caller reads metrics of, each with the folders it may read (null: all of them).</summary>
    private static List<(InstallationEnvironment Environment, List<string>? Folders)> Scope(ApiPrincipal caller, Installation installation, string? only)
    {
        var scope = new List<(InstallationEnvironment, List<string>?)>();
        foreach (var environment in installation.Environments.Where(e => only is null || e.Name == only))
        {
            if (Identity.Permissions.Allows(caller.Roles, Identity.Permissions.MetricsRead, environment.Id))
            {
                scope.Add((environment, null));
                continue;
            }

            var folders = caller.Roles.Where(g => g.EnvironmentId == environment.Id && g.FolderId is not null
                && Identity.Permissions.Allows(caller.Roles, Identity.Permissions.MetricsRead, environment.Id, g.FolderId)).Select(g => g.FolderId!)
                .Distinct(StringComparer.Ordinal).ToList();
            if (folders.Count > 0)
            {
                scope.Add((environment, folders));
            }
        }

        return scope;
    }

    private static IResult Metrics(HttpContext http, MonitoringRouteServices services, RunMetrics metrics)
    {
        var caller = ApiCaller.Of(http)!;
        if (services.Installation() is not { } installation)
        {
            return PublicApi.ProblemResult(http, 503, "service.unavailable", "The installation is not set up", null);
        }

        var query = http.Request.Query;
        var only = query["environment"].ToString() is { Length: > 0 } name ? name : null;
        if (only is not null && installation.Environments.All(e => e.Name != only))
        {
            return Invalid(http, "unknown environment");
        }

        if (!TryTime(query["requestedFrom"], out var from) || !TryTime(query["requestedTo"], out var to))
        {
            return Invalid(http, "a time is RFC 3339 with an offset");
        }

        var scope = Scope(caller, installation, only);
        if (scope.Count == 0)
        {
            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", "metrics.read is required");
        }

        var runs = new StringBuilder();
        var durations = new StringBuilder();
        var ratios = new StringBuilder();
        var queue = new StringBuilder();
        var busySlots = new StringBuilder();
        var slots = new StringBuilder();
        var agents = new StringBuilder();
        foreach (var (environment, folders) in scope)
        {
            var env = Label(environment.Name);
            var counts = metrics.Runs(environment.Id, folders, from, to);
            foreach (var row in counts)
            {
                var labels = $"environment=\"{env}\",flow=\"{Label(row.FlowKey)}\",state=\"{row.State}\"";
                runs.Append("automatrpa_runs{").Append(labels).Append("} ").Append(Number(row.Count)).Append('\n');
                durations.Append("automatrpa_run_duration_seconds_sum{").Append(labels).Append("} ")
                    .Append((row.DurationMilliseconds / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
                durations.Append("automatrpa_run_duration_seconds_count{").Append(labels).Append("} ").Append(Number(row.DurationCount)).Append('\n');
            }

            foreach (var flow in counts.GroupBy(r => r.FlowKey, StringComparer.Ordinal))
            {
                var ended = flow.Where(r => EndedStates.Contains(r.State)).Sum(r => r.Count);
                if (ended > 0)
                {
                    var failed = flow.Where(r => r.State == "failed").Sum(r => r.Count);
                    ratios.Append("automatrpa_run_failure_ratio{environment=\"").Append(env).Append("\",flow=\"").Append(Label(flow.Key)).Append("\"} ")
                        .Append(((double)failed / ended).ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
                }
            }

            var (queued, busy) = metrics.Now(environment.Id, folders);
            queue.Append("automatrpa_queue_runs{environment=\"").Append(env).Append("\"} ").Append(Number(queued)).Append('\n');
            busySlots.Append("automatrpa_slots_busy{environment=\"").Append(env).Append("\"} ").Append(Number(busy)).Append('\n');
            if (folders is null)
            {
                AgentCount count;
                lock (PlatformDatabase.Gate(services.Connection))
                {
                    count = AgentCounts.Of(services.Connection, environment.Id);
                }

                slots.Append("automatrpa_slots_available{environment=\"").Append(env).Append("\"} ").Append(Number(count.Slots)).Append('\n');
                foreach (var (status, value) in new[] { ("connected", count.Connected), ("disconnected", count.Disconnected), ("lost", count.Lost) })
                {
                    agents.Append("automatrpa_agents{environment=\"").Append(env).Append("\",status=\"").Append(status).Append("\"} ").Append(Number(value)).Append('\n');
                }
            }
        }

        var text = new StringBuilder();
        Family(text, "automatrpa_runs", "gauge", "Runs requested in the period, by environment, flow and state (RF-015).", runs);
        Family(text, "automatrpa_run_duration_seconds", "summary", "Time from start to end of the runs requested in the period that started and ended.", durations);
        Family(text, "automatrpa_run_failure_ratio", "gauge", "Failed runs over ended runs requested in the period, by flow.", ratios);
        Family(text, "automatrpa_queue_runs", "gauge", "Runs waiting in the queue now.", queue);
        Family(text, "automatrpa_slots_busy", "gauge", "Agent slots held by an attempt now.", busySlots);
        Family(text, "automatrpa_slots_available", "gauge", "Slots of the connected agents that take new attempts.", slots);
        Family(text, "automatrpa_agents", "gauge", "Agents by status.", agents);
        if (scope.Any(s => s.Folders is null))
        {
            OutboxBacklog backlog;
            lock (PlatformDatabase.Gate(services.Connection))
            {
                backlog = NotificationOutbox.Backlog(services.Connection);
            }

            Family(text, "automatrpa_notifications_pending", "gauge", "Notification mails waiting to be sent.", [$"automatrpa_notifications_pending {Number(backlog.Pending)}"]);
            Family(text, "automatrpa_notifications_failed", "gauge", "Notification mails that gave up.", [$"automatrpa_notifications_failed {Number(backlog.Failed)}"]);
        }

        return Results.Text(text.ToString(), "text/plain; version=0.0.4; charset=utf-8", Encoding.UTF8);
    }

    private static IResult Health(HttpContext http, MonitoringRouteServices services)
    {
        var caller = ApiCaller.Of(http)!;
        if (services.Installation() is not { } installation)
        {
            return PublicApi.ProblemResult(http, 503, "service.unavailable", "The installation is not set up", null);
        }

        var scope = Scope(caller, installation, null);
        if (scope.Count == 0)
        {
            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", "metrics.read is required");
        }

        var database = "up";
        var environments = new JsonArray();
        OutboxBacklog? backlog = null;
        try
        {
            lock (PlatformDatabase.Gate(services.Connection))
            {
                using (var probe = services.Connection.CreateCommand())
                {
                    probe.CommandText = "SELECT count(*) FROM schema_migrations;";
                    probe.ExecuteScalar();
                }

                foreach (var (environment, folders) in scope.Where(s => s.Folders is null))
                {
                    var count = AgentCounts.Of(services.Connection, environment.Id);
                    environments.Add(new JsonObject
                    {
                        ["environment"] = environment.Name,
                        ["status"] = count.Connected - count.Draining > 0 ? "up" : "degraded",
                        ["agents"] = new JsonObject
                        {
                            ["connected"] = count.Connected,
                            ["disconnected"] = count.Disconnected,
                            ["lost"] = count.Lost,
                            ["draining"] = count.Draining,
                            ["slots"] = count.Slots,
                        },
                    });
                }

                backlog = NotificationOutbox.Backlog(services.Connection);
            }
        }
        catch (SqliteException)
        {
            database = "down";
        }

        var now = services.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var configured = services.Mail?.Current() is not null;
        var notificationsStatus = backlog is null ? "unknown"
            : backlog.Failed > 0 || (backlog.OldestPendingAt is { } oldest && now - oldest > NotificationLag.TotalMilliseconds) ? "degraded"
            : "up";
        var body = new JsonObject
        {
            ["status"] = database == "down" ? "down" : environments.Any(e => (string?)e!["status"] != "up") || notificationsStatus == "degraded" ? "degraded" : "up",
            ["version"] = services.ProductVersion,
            ["checkedAt"] = RunRoutes.Time(now),
            ["core"] = new JsonObject { ["status"] = "up" },
            ["database"] = new JsonObject { ["status"] = database },
            ["environments"] = environments,
            ["notifications"] = new JsonObject
            {
                ["status"] = notificationsStatus,
                ["mailConfigured"] = configured,
                ["pending"] = backlog?.Pending,
                ["failed"] = backlog?.Failed,
                ["oldestPendingAt"] = backlog?.OldestPendingAt is { } at ? RunRoutes.Time(at) : null,
            },
        };
        return Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, database == "down" ? 503 : 200);
    }

    private static void Family(StringBuilder text, string name, string type, string help, StringBuilder samples) =>
        Family(text, name, type, help, samples.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));

    private static void Family(StringBuilder text, string name, string type, string help, IEnumerable<string> samples)
    {
        text.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        text.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        foreach (var sample in samples.Where(s => s.Length > 0))
        {
            text.Append(sample).Append('\n');
        }
    }

    /// <summary>A label value of the exposition format: backslash, double quote and line feed escaped.</summary>
    private static string Label(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static IResult Invalid(HttpContext http, string detail) =>
        PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

    private static bool TryTime(string? text, out long? at)
    {
        at = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || !(text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 9))
        {
            return false;
        }

        at = parsed.ToUnixTimeMilliseconds();
        return true;
    }
}
