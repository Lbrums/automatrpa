using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary>The installation's mail settings for notifications (RF-015, DEC-43) over <c>settings</c>, under the
/// installation's scope and the key <see cref="Key"/> (Data model 6.1: settings are per environment or of the
/// installation). The value never holds a password: it names a <c>username_password</c> secret of the vault
/// (RF-011). Only TLS modes exist (RNF-002, T-13). Reads and writes in the caller's shared transaction when one is
/// open; the caller audits a write in that transaction.</summary>
public sealed partial class MailSettingsStore(SqliteConnection connection, Func<string?> installationId, TimeProvider clock) : IMailSettings
{
    /// <summary>The settings key.</summary>
    public const string Key = "notifications.mail";

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+/=?^_`{|}~.-]{1,64}@[A-Za-z0-9.-]{1,189}\z")]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,127}\z")]
    private static partial Regex SecretPattern();

    /// <summary>Why <paramref name="settings"/> cannot be stored, or null when it can.</summary>
    public static string? Problem(MailSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Host.Length > 253 || !HostPattern().IsMatch(settings.Host))
        {
            return "host is a DNS name";
        }

        if (settings.Port is < 1 or > 65535)
        {
            return "port is from 1 to 65535";
        }

        if (!Enum.IsDefined(settings.Tls))
        {
            return "tls is starttls or implicit";
        }

        if (!AddressPattern().IsMatch(settings.Sender) || settings.Sender.Contains("..", StringComparison.Ordinal))
        {
            return "sender is a plain mail address";
        }

        if (!Uri.TryCreate(settings.RunLinkBase, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(link.Query)
            || !string.IsNullOrEmpty(link.Fragment) || !string.IsNullOrEmpty(link.UserInfo))
        {
            return "runLinkBase is an https address without query, fragment or user";
        }

        if ((settings.CredentialSecret is null) != (settings.CredentialEnvironmentId is null)
            || (settings.CredentialSecret is not null && !SecretPattern().IsMatch(settings.CredentialSecret)))
        {
            return "a credential names both its environment and its secret";
        }

        return null;
    }

    /// <inheritdoc />
    public MailSettings? Current()
    {
        if (installationId() is not { } scope)
        {
            return null;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = "SELECT value FROM settings WHERE scope_id = @scope AND key = @key;";
            command.Parameters.AddWithValue("@scope", scope);
            command.Parameters.AddWithValue("@key", Key);
            return command.ExecuteScalar() is string text ? Parse(text) : null;
        }
    }

    /// <summary>Stores <paramref name="settings"/>, or removes them when null.</summary>
    /// <exception cref="ArgumentException">The settings have a <see cref="Problem"/>.</exception>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public void Write(MailSettings? settings, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(by);
        if (settings is not null && Problem(settings) is { } problem)
        {
            throw new ArgumentException(problem, nameof(settings));
        }

        var scope = installationId() ?? throw new InvalidOperationException("the installation is not set up");
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = settings is null
                ? "DELETE FROM settings WHERE scope_id = @scope AND key = @key;"
                : """
                  INSERT INTO settings (scope_id, key, value, updated_by, updated_at) VALUES (@scope, @key, @value, @by, @at)
                  ON CONFLICT (scope_id, key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
                    version = version + 1;
                  """;
            command.Parameters.AddWithValue("@scope", scope);
            command.Parameters.AddWithValue("@key", Key);
            command.Parameters.AddWithValue("@value", settings is null ? string.Empty : Json(settings).ToJsonString());
            command.Parameters.AddWithValue("@by", by);
            command.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The stored form of <paramref name="settings"/>: no password, only the secret's name.</summary>
    public static JsonObject Json(MailSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new JsonObject
        {
            ["host"] = settings.Host,
            ["port"] = settings.Port,
            ["tls"] = settings.Tls == MailTlsMode.Implicit ? "implicit" : "starttls",
            ["sender"] = settings.Sender,
            ["runLinkBase"] = settings.RunLinkBase,
            ["credential"] = settings.CredentialSecret is null ? null
                : new JsonObject { ["environmentId"] = settings.CredentialEnvironmentId, ["secret"] = settings.CredentialSecret },
        };
    }

    private static MailSettings? Parse(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o)
            {
                return null;
            }

            var tls = (string?)o["tls"] switch { "implicit" => MailTlsMode.Implicit, "starttls" => MailTlsMode.StartTls, _ => (MailTlsMode?)null };
            var credential = o["credential"] as JsonObject;
            if (tls is null || (string?)o["host"] is not { } host || (string?)o["sender"] is not { } sender || (string?)o["runLinkBase"] is not { } link
                || o["port"] is not JsonValue port || !port.TryGetValue<int>(out var number))
            {
                return null;
            }

            var settings = new MailSettings(host, number, tls.Value, sender, link, (string?)credential?["environmentId"], (string?)credential?["secret"]);
            return Problem(settings) is null ? settings : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
