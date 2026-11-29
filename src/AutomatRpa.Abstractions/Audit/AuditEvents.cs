using System.Collections.Frozen;

namespace AutomatRpa.Abstractions.Audit;

/// <summary>An action the audit trail records: the event type of RF-020 it belongs to, the kinds its target may
/// have and whether it happens in an environment.</summary>
/// <param name="Type">One of <see cref="AuditEvents.Types"/>.</param>
/// <param name="Targets">The kinds of the target; empty for an action whose target is the installation's
/// administration channel itself (its method is the action).</param>
/// <param name="InEnvironment">Whether an allowed record of it names its environment.</param>
public sealed record AuditAction(string Type, IReadOnlyList<string> Targets, bool InEnvironment);

/// <summary>The catalog of the audit trail (RF-020, CA-020.1): every action the core records, by the event type of
/// RF-020 it belongs to, and the fields each record must have. The trail refuses a record of an action not listed
/// here or without one of its fields, so a new action enters the catalog, and a test of its record, before it is
/// recorded.</summary>
public static class AuditEvents
{
    /// <summary>The refusal of a permission, of any route or command (CA-020.4).</summary>
    public const string Denied = "authorization.denied";

    /// <summary>The prefix of the calls of the core's local administration channel (CA-020.5): the rest is the
    /// method's name in snake case.</summary>
    public const string LocalAdministration = "admin.";

    /// <summary>The prefix of the calls of an agent's administration channel, recorded by the core (CA-020.5).</summary>
    public const string AgentAdministration = "agent_admin.";

    /// <summary>The event types of RF-020, in the order of its list, and the four the core records besides: its
    /// agents, the local administration channels, the reading of the trail and the connections the slot rule
    /// blocked (RF-029, CA-029.1).</summary>
    public static IReadOnlyList<string> Types { get; } =
    [
        "authentication", "identity", "configuration", "secrets", "vault_keys", "slot_passwords", "library_catalog", "mode",
        "promotion_key", "promotion_origins", "promotion_imports", "versions", "schedules", "runs", "artifact_downloads", "denied_permissions",
        "agents", "local_administration", "audit_trail", "network_egress",
    ];

    /// <summary>The actions of the local administration channels whose event type is not
    /// <c>local_administration</c>: a key, the mode, the catalog or a slot password changed from the CLI.</summary>
    public static IReadOnlyDictionary<string, string> AdministrationTypes { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["admin.rotate_master_key"] = "vault_keys",
        ["admin.restore_backup"] = "vault_keys",
        ["admin.change_mode"] = "mode",
        ["admin.approve_catalog_packages"] = "library_catalog",
        ["admin.remove_catalog_entry"] = "library_catalog",
        ["admin.import_catalog_vulnerabilities"] = "library_catalog",
        ["admin.create_promotion_key"] = "promotion_key",
        ["admin.pin_promotion_origin"] = "promotion_origins",
        ["admin.unpin_promotion_key"] = "promotion_origins",
        ["agent_admin.stage_slot_password"] = "slot_passwords",
        ["agent_admin.commit_slot_password"] = "slot_passwords",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every action the core records by name, the calls of the administration channels aside.</summary>
    public static IReadOnlyDictionary<string, AuditAction> Actions { get; } = Catalog().ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly string[] Sources = ["ui", "api", "cli", "agent", "system"];

    // The kinds of target there is one of, or whose only name is a secret: the trail, the library catalog and an
    // enrollment code. Their records name the kind only.
    private static readonly string[] Unnamed = ["audit_trail", "catalog", "agent_enrollment"];

    /// <summary>The action <paramref name="action"/>, or null when the core does not record it.</summary>
    public static AuditAction? Find(string? action)
    {
        if (action is null)
        {
            return null;
        }

        if (Actions.TryGetValue(action, out var known))
        {
            return known;
        }

        foreach (var prefix in new[] { LocalAdministration, AgentAdministration })
        {
            if (action.StartsWith(prefix, StringComparison.Ordinal) && action.Length > prefix.Length && action[prefix.Length..].All(c => c is (>= 'a' and <= 'z') or '_'))
            {
                return new AuditAction(AdministrationTypes.GetValueOrDefault(action, "local_administration"), [], prefix == AgentAdministration);
            }
        }

        return null;
    }

    /// <summary>What <paramref name="entry"/> lacks to be a complete record of RF-020 (the moment is the trail's),
    /// or null: an action of the catalog; the identity; the target of the kinds the action has, when allowed; the
    /// environment of an action in one, when allowed; a known origin; and the correlation id of a request of the
    /// interface or the API.</summary>
    public static string? Problem(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Find(entry.Action) is not { } action)
        {
            return $"the action {entry.Action} is not in the catalog of the audit trail";
        }

        if (string.IsNullOrWhiteSpace(entry.ActorLabel))
        {
            return $"a record of {entry.Action} names its actor";
        }

        if (!Sources.Contains(entry.Source, StringComparer.Ordinal))
        {
            return $"the origin {entry.Source} of {entry.Action} is unknown";
        }

        var allowed = entry.Result == "allowed";
        if (action.Targets.Count > 0 && (entry.TargetKind is not null || allowed) && !action.Targets.Contains(entry.TargetKind ?? string.Empty, StringComparer.Ordinal))
        {
            return $"a record of {entry.Action} has a target of the kinds {string.Join(", ", action.Targets)}";
        }

        if (action.Targets.Count > 0 && allowed && entry.TargetId is null && entry.TargetLabel is null && !Unnamed.Contains(entry.TargetKind, StringComparer.Ordinal))
        {
            return $"an allowed record of {entry.Action} names its target";
        }

        if (action.InEnvironment && allowed && entry.EnvironmentId is null)
        {
            return $"an allowed record of {entry.Action} names its environment";
        }

        return entry.Source is "ui" or "api" && entry.CorrelationId is null ? $"a record of {entry.Action} from a request has its correlation id" : null;
    }

    private static IEnumerable<KeyValuePair<string, AuditAction>> Catalog()
    {
        static IEnumerable<KeyValuePair<string, AuditAction>> Of(string type, string[] targets, bool inEnvironment, params string[] actions) =>
            actions.Select(a => KeyValuePair.Create(a, new AuditAction(type, targets, inEnvironment)));

        string[] user = ["user"];
        return
        [
            .. Of("authentication", user, false, "auth.login", "auth.login.failed", "auth.logout", "auth.account.locked", "auth.token.issue", "auth.password.change",
                "auth.second_factor.start", "auth.second_factor.enable", "auth.second_factor.disable"),
            .. Of("authentication", ["user", "service_account"], false, "auth.token.revoke"),
            .. Of("identity", user, false, "user.create", "user.create_first_administrator", "user.directory_create",
                "user.second_factor_reset", "user.update", "user.erase"),
            .. Of("identity", ["role_grant"], false, "role_grant.create", "role_grant.delete"),
            .. Of("identity", ["service_account"], false, "service_account.create", "service_account.update", "service_account.delete", "service_account.token_create"),
            .. Of("configuration", ["config"], true, "config.update", "config.delete", "settings.update", "settings.delete"),
            .. Of("configuration", ["calendar"], true, "calendar.create", "calendar.update", "calendar.delete", "calendar.holidays.replace", "calendar.holidays.import", "calendar.seed"),
            .. Of("configuration", ["network_allowlist"], true, "network.allowlist.replace"),
            .. Of("configuration", ["flow"], true, "flow.settings.update", "flow.notifications.update"),
            .. Of("configuration", ["state_variable"], true, "state.variable.declare", "state.variable.correct", "state.variable.clear"),
            .. Of("configuration", ["installation"], false, "installation.setup", "tls.set_certificate", "audit.retention_set", "promotion.self_approval_set", "directory.set"),
            .. Of("configuration", ["audit_trail"], false, "audit.purge"),
            .. Of("configuration", ["run"], true, "run.data_purged", "run.detail_purged", "run.summary_purged"),
            .. Of("secrets", ["secret"], true, "secret.create", "secret.replace", "secret.delete", "secret.deliver", "secret.authorize_flow", "secret.unauthorize_flow"),
            .. Of("vault_keys", ["vault"], false, "vault.create"),
            .. Of("library_catalog", ["catalog_entry"], false, "catalog.add", "catalog.remove"),
            .. Of("library_catalog", ["catalog"], false, "catalog.vulnerabilities_import"),
            .. Of("library_catalog", ["step_type_version"], true, "step_type.publish"),
            .. Of("mode", ["installation"], false, "installation.mode_change"),
            .. Of("promotion_key", ["promotion_key"], false, "promotion.key_create", "promotion.key_delete"),
            .. Of("promotion_origins", ["promotion_origin"], false, "promotion.origin_pin", "promotion.origin_unpin"),
            .. Of("promotion_imports", ["promotion_package"], true, "promotion.import"),
            .. Of("versions", ["flow"], true, "flow.create", "flow.version.activate", "flow.version.revert"),
            .. Of("versions", ["flow_version"], true, "flow.version.create", "flow.version.download", "promotion.export"),
            .. Of("versions", ["promotion_request"], true, "promotion.request", "promotion.approve", "promotion.reject", "promotion.withdraw"),
            .. Of("schedules", ["schedule"], true, "schedule.create", "schedule.update", "schedule.delete", "schedule.pause", "schedule.resume"),
            .. Of("runs", ["run"], true, "run.create", "run.cancel", "run.resume"),
            .. Of("runs", ["flow"], true, "run.dropped"),
            .. Of("artifact_downloads", ["artifact"], true, "artifact.download"),
            .. Of("denied_permissions", [], false, Denied, "rate.denied"),
            .. Of("agents", ["agent"], true, "agent.enroll", "agent.credential_renew", "agent.credential_revoke", "agent.drain", "agent.undrain"),
            .. Of("agents", ["agent_enrollment"], true, "agent.enrollment_create"),
            .. Of("audit_trail", ["audit_trail"], false, "audit.export"),
            .. Of("network_egress", ["attempt"], true, "network.connection_blocked"),
        ];
    }
}
