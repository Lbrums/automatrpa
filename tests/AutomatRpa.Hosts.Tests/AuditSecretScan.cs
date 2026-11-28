using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AutomatRpa.Core.Identity;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The scan of the audit trail for secret values (CA-020.3, RF-011, RNF-003): every field of every record,
/// the hash chain aside, against the values a test handed to the core as secrets and against the shapes of the
/// credentials the core issues, so a value nobody listed is still caught. The tests of the installations run it on
/// their trail before they delete it.</summary>
internal static partial class AuditSecretScan
{
    /// <summary>The records of every platform database under <paramref name="directory"/> that hold a secret, for the
    /// tests to check before they delete the folder.</summary>
    public static List<string> Under(string directory, params string[] secrets) =>
        !Directory.Exists(directory) ? [] :
        [.. Directory.EnumerateFiles(directory, "platform.db", SearchOption.AllDirectories).SelectMany(path => Findings(path, secrets))];

    /// <summary>The records of the trail in <paramref name="databasePath"/> that hold one of <paramref name="secrets"/>
    /// or a credential the core issues, each as the record's id and what it holds.</summary>
    public static List<string> Findings(string databasePath, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var values = secrets.Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToList();
        var findings = new List<string>();
        if (!File.Exists(databasePath))
        {
            return findings;
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, actor_kind, actor_id, actor_label, action, target_kind, target_id, target_label, environment_id, source,
                   source_address, result, correlation_id, detail
            FROM audit_events ORDER BY id;
            """;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var text = new StringBuilder();
            for (var i = 1; i < rows.FieldCount; i++)
            {
                text.Append(rows.IsDBNull(i) ? string.Empty : rows.GetString(i)).Append('\u001f');
            }

            findings.AddRange(Check(rows.GetInt64(0), text.ToString(), values));
        }

        return findings;
    }

    /// <summary>What <paramref name="record"/> holds of <paramref name="secrets"/> or of a credential's shape.</summary>
    public static IEnumerable<string> Check(long id, string record, IReadOnlyCollection<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(secrets);
        foreach (var secret in secrets.Where(s => record.Contains(s, StringComparison.Ordinal)))
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"record {id} holds a secret value given by the test ({secret.Length} characters)");
        }

        foreach (var (name, shape) in Shapes)
        {
            if (shape.IsMatch(record))
            {
                yield return string.Create(CultureInfo.InvariantCulture, $"record {id} holds {name}");
            }
        }
    }

    private static readonly (string Name, Regex Shape)[] Shapes =
    [
        ("an API token", ApiToken()),
        ("an agent enrollment code", EnrollmentCode()),
        ("a session or token secret", RandomSecret()),
        ("a password hash", new Regex(Regex.Escape(PasswordHasher.Algorithm) + @"\$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("a PEM key or certificate", PemBlock()),
        ("a secret of the tests", TestSecret()),
        ("a vault blob", new Regex(Regex.Escape("arp-vault/"), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
    ];

    // A personal or service account token: arp_<16 hex>_<32 random bytes in base64url> (LocalAuthentication, ServiceAccounts).
    [GeneratedRegex("arp_[0-9a-f]{16}_[A-Za-z0-9_-]{43}", RegexOptions.CultureInvariant)]
    private static partial Regex ApiToken();

    // Eight groups of four Crockford base32 characters (AgentCredentials).
    [GeneratedRegex("(?<![0-9A-Z])[0-9A-HJKMNP-TV-Z]{4}(?:-[0-9A-HJKMNP-TV-Z]{4}){7}(?![0-9A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex EnrollmentCode();

    // 32 random bytes in base64url, alone (a session cookie or a token's secret part): upper and lower case letters,
    // which a hexadecimal hash, a digest or an id never has together.
    [GeneratedRegex("(?<![A-Za-z0-9_-])(?=[A-Za-z0-9_-]{0,42}[A-Z])(?=[A-Za-z0-9_-]{0,42}[a-z])[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex RandomSecret();

    // The tests' fake secrets: fake-User-pass-0001, fake recovery passphrase 0001, fake-secret-value-0000...
    [GeneratedRegex(@"fake[- ](?:[A-Za-z]+[- ])*(?:pass|password|passphrase|secret|token|private)(?:[- ][A-Za-z]+)*[- ][0-9]{4}", RegexOptions.CultureInvariant)]
    private static partial Regex TestSecret();

    [GeneratedRegex("-----BEGIN [A-Z ]+-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemBlock();
}
