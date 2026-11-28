namespace AutomatRpa.Core.Host.Api;

/// <summary>The permission of every product route, as <c>x-permission</c> in the OpenAPI document, keyed by
/// <c>METHOD /path</c> (CA-017.1, CA-019.1), with the permissions a route also accepts. On a write that names no
/// resource in its path (a creation, a validation, a setting), the public API refuses a caller that holds none of
/// them in any environment before the route reads the body (DEC-138, provisional), as the user routes did already
/// (API specification, section 4.1): such a caller learns nothing of the validation rules. A list filters what the
/// caller sees, and a route of one resource looks it up first and keeps rule 4 of section 2.4 (404 out of reach,
/// then 403).</summary>
public static class OperationPermissions
{
    /// <summary>Each operation with the permissions that let a caller reach it.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> All { get; } = Build();

    private static Dictionary<string, IReadOnlyList<string>> Build()
    {
        var all = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var routes in new[]
        {
            AuditRoutes.Permissions, CalendarRoutes.Permissions, CatalogRoutes.Permissions, ConfigRoutes.Permissions, FlowRoutes.Permissions,
            MonitoringRoutes.Permissions, RunRoutes.Permissions, ScheduleRoutes.Permissions, ServiceAccountRoutes.Permissions, StateRoutes.Permissions,
            UserRoutes.Permissions, SecretRoutes.Permissions, PromotionRoutes.Permissions, PromotionPackageRoutes.Permissions, NetworkRoutes.Permissions,
        })
        {
            foreach (var (operation, permission) in routes)
            {
                all.Add(operation, [permission]);
            }
        }

        // Reading a calendar also accepts schedule.manage (API specification, section 3.2).
        foreach (var read in new[] { "GET /calendars", "GET /calendars/{calendarId}", "GET /calendars/{calendarId}/holidays" })
        {
            all[read] = [.. all[read], Identity.Permissions.ScheduleManage];
        }

        return all;
    }
}
