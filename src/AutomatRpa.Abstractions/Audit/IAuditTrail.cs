namespace AutomatRpa.Abstractions.Audit;

/// <summary>One record of the audit trail (RF-020; Data model, <c>audit_events</c>).</summary>
/// <param name="ActorKind"><c>user</c>, <c>service_account</c>, <c>system</c>, <c>os_user</c> or <c>agent</c>.</param>
/// <param name="ActorId">The actor's id, when it has one.</param>
/// <param name="ActorLabel">The actor's name at the time, kept after the actor is deleted.</param>
/// <param name="Action">A stable dotted code, such as <c>secret.deliver</c>.</param>
/// <param name="TargetKind">The kind of the target, such as <c>secret</c>.</param>
/// <param name="TargetId">The target's id.</param>
/// <param name="TargetLabel">The target's name at the time.</param>
/// <param name="EnvironmentId">The environment, when the action has one.</param>
/// <param name="Source"><c>ui</c>, <c>api</c>, <c>cli</c>, <c>agent</c> or <c>system</c>.</param>
/// <param name="Result"><c>allowed</c>, <c>denied</c> or <c>failed</c>.</param>
/// <param name="CorrelationId">Joins related records, such as the run of a delivery.</param>
/// <param name="DetailJson">A JSON object with the action's details. Never a secret value (RF-011).</param>
/// <param name="SourceAddress">The network address of the client; null takes the one of the current
/// <see cref="AuditOrigin"/>, if any.</param>
public sealed record AuditEntry(
    string ActorKind, string? ActorId, string ActorLabel, string Action, string? TargetKind, string? TargetId, string? TargetLabel,
    string? EnvironmentId, string Source, string Result, string? CorrelationId, string DetailJson = "{}", string? SourceAddress = null);

/// <summary>The append-only audit trail, owned by the audit module (RF-020). It joins the shared transaction of
/// the caller (<c>PlatformDatabase.BeginShared</c>), so a change and its record commit together (Data model,
/// section 6).</summary>
public interface IAuditTrail
{
    /// <summary>Appends <paramref name="entry"/>.</summary>
    /// <returns>The record's id.</returns>
    long Append(AuditEntry entry);
}

/// <summary>Who did an audited action, and from where (RF-020).</summary>
/// <param name="Kind"><c>user</c>, <c>service_account</c>, <c>system</c>, <c>os_user</c> or <c>agent</c>.</param>
/// <param name="Id">The actor's id, when it has one.</param>
/// <param name="Label">The actor's name at the time.</param>
/// <param name="Source"><c>ui</c>, <c>api</c>, <c>cli</c>, <c>agent</c> or <c>system</c>.</param>
public sealed record AuditActor(string Kind, string? Id, string Label, string Source)
{
    /// <summary>The core itself, for what it does on its own (a delivery to a dispatch, for example).</summary>
    public static AuditActor Core { get; } = new("system", null, "core", "system");
}
