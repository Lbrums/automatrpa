using System.Data.Common;
using AutomatRpa.Abstractions.Notifications;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>The mail addresses of users for the notification outbox (RF-015, DEC-43): the identity module owns
/// <c>users</c>, so the queue and schedule module reads addresses only through this class (RNF-020). A disabled user,
/// or one without an address, gets nothing.</summary>
public sealed class UserMailAddresses : IMailRecipients
{
    /// <inheritdoc />
    public IReadOnlyList<string> Addresses(DbTransaction transaction, IReadOnlyCollection<string> userIds)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(userIds);
        var tx = (SqliteTransaction)transaction;
        var result = new List<string>();
        foreach (var id in userIds.Distinct(StringComparer.Ordinal))
        {
            using var command = tx.Connection!.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT email FROM users WHERE id = @id AND status = 'active' AND email IS NOT NULL;";
            command.Parameters.AddWithValue("@id", id);
            if (command.ExecuteScalar() is string email && LocalUsers.ValidEmail(email) && !result.Contains(email, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(email);
            }
        }

        return result;
    }
}
