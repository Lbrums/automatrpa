using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Notifications;

/// <summary>One rule: who is told when <paramref name="Event"/> happens to a flow (RF-015, DEC-43).</summary>
/// <param name="Event">What happened.</param>
/// <param name="UserId">The user told by mail.</param>
public sealed record NotificationRule(NotificationEvent Event, string UserId);

/// <summary>The notification rules of each flow (Data model <c>notification_rules</c>), owned by the queue and
/// schedule module. In v1 a rule names a user; a rule for an Active Directory group (<c>group_sid</c>) comes with the
/// directory (M7) and is neither written nor read here. Reads and writes in the caller's shared transaction; the
/// caller holds <c>PlatformDatabase.Gate</c> and audits a change in the same transaction (RF-020).</summary>
public sealed class NotificationRules(SqliteConnection connection)
{
    /// <summary>The most rules a flow can have.</summary>
    public const int MaxRules = 200;

    /// <summary>The user rules of <paramref name="flowId"/>, by event and user.</summary>
    public IReadOnlyList<NotificationRule> Of(string flowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT event, user_id FROM notification_rules WHERE flow_id = @flow AND user_id IS NOT NULL ORDER BY event, user_id;";
        command.Parameters.AddWithValue("@flow", flowId);
        using var reader = command.ExecuteReader();
        var rules = new List<NotificationRule>();
        while (reader.Read())
        {
            if (NotificationEvents.Parse(reader.GetString(0)) is { } notice)
            {
                rules.Add(new NotificationRule(notice, reader.GetString(1)));
            }
        }

        return rules;
    }

    /// <summary>Replaces the user rules of <paramref name="flowId"/> with <paramref name="rules"/>, without
    /// duplicates, in the open shared transaction.</summary>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public IReadOnlyList<NotificationRule> Replace(string flowId, IEnumerable<NotificationRule> rules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentNullException.ThrowIfNull(rules);
        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("rules are replaced inside a shared transaction");
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM notification_rules WHERE flow_id = @flow AND user_id IS NOT NULL;";
            delete.Parameters.AddWithValue("@flow", flowId);
            delete.ExecuteNonQuery();
        }

        foreach (var rule in rules.Distinct())
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO notification_rules (id, flow_id, event, user_id) VALUES (@id, @flow, @event, @user);";
            insert.Parameters.AddWithValue("@id", Guid.CreateVersion7().ToString());
            insert.Parameters.AddWithValue("@flow", flowId);
            insert.Parameters.AddWithValue("@event", NotificationEvents.Code(rule.Event));
            insert.Parameters.AddWithValue("@user", rule.UserId);
            insert.ExecuteNonQuery();
        }

        return Of(flowId);
    }
}
