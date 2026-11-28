namespace AutomatRpa.Core.Identity;

/// <summary>The permission matrix of RF-019 with the permissions the API added (API specification, sections 3.1
/// and 3.2; DEC-80). A role is granted per environment and, optionally, per folder (DEC-37): a grant on a folder
/// covers only the resources of that folder, a grant without a folder the whole environment.</summary>
public static class Permissions
{
    /// <summary>Users, role grants, service accounts and tokens.</summary>
    public const string UsersManage = "users.manage";

    /// <summary>Settings, retention, folders, agents and configuration values.</summary>
    public const string SettingsManage = "settings.manage";

    /// <summary>Create and replace secrets and connections.</summary>
    public const string SecretsWrite = "secrets.write";

    /// <summary>The IDE and saving versions, in development only.</summary>
    public const string IdeUse = "ide.use";

    /// <summary>Trigger a run.</summary>
    public const string RunTrigger = "run.trigger";

    /// <summary>Cancel and resume runs.</summary>
    public const string RunControl = "run.control";

    /// <summary>Request a promotion.</summary>
    public const string PromotionRequest = "promotion.request";

    /// <summary>Approve a promotion and roll a version back.</summary>
    public const string PromotionApprove = "promotion.approve";

    /// <summary>Schedules.</summary>
    public const string ScheduleManage = "schedule.manage";

    /// <summary>Status and history of runs, the queue, agents and flow metadata.</summary>
    public const string HistoryView = "history.view";

    /// <summary>Logs, inputs, outputs and artifacts.</summary>
    public const string DataView = "data.view";

    /// <summary>Read and export the audit trail.</summary>
    public const string AuditRead = "audit.read";

    /// <summary>Read the text of flow and step type versions.</summary>
    public const string DefinitionRead = "definition.read";

    /// <summary>Metadata of secrets and connections, never the value.</summary>
    public const string SecretsRead = "secrets.read";

    /// <summary>Read the library catalog.</summary>
    public const string CatalogRead = "catalog.read";

    /// <summary>Read the settings of the environment.</summary>
    public const string ConfigRead = "config.read";

    /// <summary>Limits, overlap, maximum wait, default priority and notifications of a flow.</summary>
    public const string FlowSettingsManage = "flow.settings.manage";

    /// <summary>Calendars and holidays.</summary>
    public const string CalendarManage = "calendar.manage";

    /// <summary>Persistent state.</summary>
    public const string StateManage = "state.manage";

    /// <summary>The allowed network destinations.</summary>
    public const string NetworkManage = "network.manage";

    /// <summary>Import a promotion package.</summary>
    public const string PromotionImport = "promotion.import";

    /// <summary>Metrics and detailed health.</summary>
    public const string MetricsRead = "metrics.read";

    /// <summary>The permissions of each role, as the matrix gives them. <c>run.trigger</c>, <c>run.control</c> and
    /// <c>ide.use</c> of the Developer hold only in a development environment (<see cref="Allows"/>).</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> ByRole { get; } = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
    {
        ["administrator"] = new HashSet<string>(StringComparer.Ordinal)
        {
            UsersManage, SettingsManage, SecretsWrite, HistoryView, SecretsRead, CatalogRead, ConfigRead, FlowSettingsManage, CalendarManage, StateManage,
            NetworkManage, MetricsRead,
        },
        ["developer"] = new HashSet<string>(StringComparer.Ordinal)
        {
            IdeUse, RunTrigger, RunControl, PromotionRequest, HistoryView, DataView, DefinitionRead, SecretsRead, CatalogRead, ConfigRead,
        },
        ["approver"] = new HashSet<string>(StringComparer.Ordinal)
        {
            PromotionApprove, HistoryView, DataView, DefinitionRead, SecretsRead, CatalogRead, ConfigRead, PromotionImport,
        },
        ["operator"] = new HashSet<string>(StringComparer.Ordinal)
        {
            RunTrigger, RunControl, ScheduleManage, HistoryView, DataView, ConfigRead, FlowSettingsManage, MetricsRead,
        },
        ["reader"] = new HashSet<string>(StringComparer.Ordinal) { HistoryView },
        ["auditor"] = new HashSet<string>(StringComparer.Ordinal) { HistoryView, AuditRead },
    };

    /// <summary>The only permissions a service account's token may carry (Q-AP.6, DEC-80).</summary>
    public static IReadOnlySet<string> TokenPermissions { get; } = new HashSet<string>(StringComparer.Ordinal) { RunTrigger, HistoryView, DataView, MetricsRead };

    /// <summary>Permissions a Developer holds only in a development environment (RF-019, RF-026).</summary>
    private static readonly HashSet<string> DevelopmentOnly = new(StringComparer.Ordinal) { IdeUse, RunTrigger, RunControl };

    /// <summary>Whether <paramref name="roles"/> allow <paramref name="permission"/> on a resource of
    /// <paramref name="environmentId"/>, in <paramref name="folderId"/> when the resource belongs to a folder.</summary>
    /// <param name="roles">The caller's grants.</param>
    /// <param name="permission">One of the constants of this class.</param>
    /// <param name="environmentId">The environment of the resource.</param>
    /// <param name="folderId">The folder of the resource, or null for a resource of the environment itself.</param>
    /// <param name="triggeredByCaller">For <c>run.control</c>: whether the caller triggered the run. A Developer
    /// controls only the runs it triggered, in development (Q-AP.3).</param>
    /// <param name="flowId">The flow of the resource, when it belongs to one. A token's scope on one flow
    /// (CA-017.4) covers only a check that names that flow; a check without one never matches it.</param>
    public static bool Allows(IEnumerable<RoleGrant> roles, string permission, string environmentId, string? folderId = null, bool triggeredByCaller = false,
        string? flowId = null)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        foreach (var grant in roles)
        {
            if (grant.EnvironmentId != environmentId || (grant.FolderId is not null && grant.FolderId != folderId)
                || (grant.FlowId is not null && grant.FlowId != flowId))
            {
                continue;
            }

            // A token's scope gives its one permission (Q-AP.6, CA-019.5).
            if (grant.Role.StartsWith(RoleGrant.ScopePrefix, StringComparison.Ordinal))
            {
                if (TokenPermissions.Contains(permission) && grant.Role.AsSpan(RoleGrant.ScopePrefix.Length).SequenceEqual(permission))
                {
                    return true;
                }

                continue;
            }

            if (!ByRole.TryGetValue(grant.Role, out var granted) || !granted.Contains(permission))
            {
                continue;
            }

            if (grant.Role == "developer" && DevelopmentOnly.Contains(permission)
                && (grant.EnvironmentKind != "development" || (permission == RunControl && !triggeredByCaller)))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Whether the caller sees anything of <paramref name="environmentId"/> in <paramref name="folderId"/>:
    /// a resource outside the caller's reach answers 404, not 403 (API specification, section 2.4).</summary>
    /// <param name="roles">The caller's grants.</param>
    /// <param name="environmentId">The environment of the resource.</param>
    /// <param name="folderId">The folder of the resource.</param>
    /// <param name="flowId">The flow of the resource: a token scoped to one flow sees that flow with any of its
    /// permissions, so a token that only triggers it is told 403, not 404, for what it may not read.</param>
    public static bool Sees(IEnumerable<RoleGrant> roles, string environmentId, string? folderId = null, string? flowId = null)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return Allows(roles, HistoryView, environmentId, folderId, flowId: flowId)
            || roles.Any(g => g.Role.StartsWith(RoleGrant.ScopePrefix, StringComparison.Ordinal) && Allows([g], g.Role[RoleGrant.ScopePrefix.Length..], environmentId, folderId, flowId: flowId));
    }
}
