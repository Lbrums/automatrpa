using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Vault;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The optional second factor of local accounts (RF-019, CA-019.3, DEC-144) in the identity component, with
/// the secrets kept in memory: the vault itself is checked in <c>SecondFactorVaultTests</c>.</summary>
public sealed class LocalAuthenticationSecondFactorTests : IDisposable
{
    private const string Password = "fake-local-password-0002";
    private readonly string folder = Directory.CreateTempSubdirectory("arp-auth-2f-").FullName;
    private readonly ManualClock clock = new();
    private readonly Microsoft.Data.Sqlite.SqliteConnection connection;
    private readonly LocalAuthentication auth;
    private readonly MemorySecrets secrets = new();
    private readonly string userId = Guid.NewGuid().ToString();

    public LocalAuthenticationSecondFactorTests()
    {
        var path = Path.Combine(folder, "platform.db");
        new Core.Persistence.Migrations.Migrator(clock).Migrate(path, Core.Persistence.Migrations.PlatformMigrations.All);
        connection = Core.Persistence.PlatformDatabase.Open(path);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, 'fake.user', 'Fake User', 'local', @hash, 0);
                INSERT INTO users (id, username, display_name, kind, directory_sid, created_at) VALUES ('directory-1', 'FAKE\dir.user', 'Dir User', 'directory', 'S-1-5-21-0-0-0-1001', 0);
                """;
            command.Parameters.AddWithValue("@id", userId);
            command.Parameters.AddWithValue("@hash", PasswordHasher.Hash(Password));
            command.ExecuteNonQuery();
        }

        auth = new(connection, new RequestTrail(new AuditTrail(connection, clock)), clock) { SecondFactors = secrets };
    }

    public void Dispose()
    {
        connection.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    private static AuditActor Admin { get; } = new("user", "admin-1", "fake.admin", "api");

    private string Code(int offset = 0) =>
        SecondFactorVault.Code(secrets.Values[userId], SecondFactorVault.Step(clock.GetUtcNow()) + offset);

    // A code of none of the three steps the window accepts.
    private string Wrong()
    {
        var accepted = new[] { Code(-1), Code(), Code(1) };
        return Enumerable.Range(0, 4).Select(i => new string((char)('0' + i), 6)).First(code => !accepted.Contains(code));
    }

    private byte[] Enable()
    {
        var (secret, error) = auth.StartSecondFactor(userId, Password);
        Assert.Null(error);
        Assert.Null(auth.ConfirmSecondFactor(userId, Code()));
        clock.Advance(TimeSpan.FromSeconds(SecondFactorVault.StepSeconds));
        return secret!;
    }

    [Fact]
    public void RF_019_enrollment_keeps_the_secret_in_the_vault_and_turns_on_only_with_a_right_code()
    {
        Assert.Equal("none", auth.SecondFactorState(userId));
        Assert.Null(auth.SecondFactorState("directory-1"));
        Assert.Equal("auth.invalid_credentials", auth.StartSecondFactor(userId, "wrong").Error);
        Assert.Equal("auth.local_user_required", auth.StartSecondFactor("directory-1", Password).Error);
        Assert.Equal("auth.second_factor_not_pending", auth.ConfirmSecondFactor(userId, "123456"));

        var (secret, error) = auth.StartSecondFactor(userId, Password);

        Assert.Null(error);
        Assert.Equal(20, secret!.Length);
        Assert.Equal(secret, secrets.Values[userId]);
        Assert.Equal("pending", auth.SecondFactorState(userId));
        // The platform database keeps no copy of the secret (DEC-144).
        Assert.Equal(DBNull.Value, Scalar("SELECT second_factor_secret FROM users WHERE id = @id"));
        // While pending, the login does not ask for a code.
        Assert.Null(auth.Login("fake.user", Password).Error);

        var wrong = Wrong();
        Assert.Equal("auth.second_factor_invalid", auth.ConfirmSecondFactor(userId, wrong));
        Assert.Equal("pending", auth.SecondFactorState(userId));
        Assert.Null(auth.ConfirmSecondFactor(userId, Code()));
        Assert.Equal("active", auth.SecondFactorState(userId));
        Assert.Equal("auth.second_factor_active", auth.StartSecondFactor(userId, Password).Error);

        Assert.Equal(["auth.second_factor.start:allowed", "auth.second_factor.enable:denied", "auth.second_factor.enable:allowed"],
            Audit("auth.second_factor.%"));
    }

    [Fact]
    public void RF_019_without_the_vault_no_one_enables_and_a_person_with_a_second_factor_cannot_log_in()
    {
        Enable();
        auth.SecondFactors = null;

        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password, code: Code()).Error);
        auth.SecondFactors = secrets;
        Assert.Null(auth.DisableSecondFactor(userId, Password, Code(1)));
        auth.SecondFactors = null;
        Assert.Equal("auth.second_factor_unavailable", auth.StartSecondFactor(userId, Password).Error);
    }

    [Fact]
    public void CA_019_3_the_login_asks_for_the_code_and_a_wrong_or_reused_code_counts_as_a_failure()
    {
        Enable();

        var missing = auth.Login("fake.user", Password);
        Assert.Equal("auth.second_factor_required", missing.Error);
        Assert.Null(missing.Credential);
        // Asking for the code is not a failure: the password was right.
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM auth_login_failures"));
        // A wrong password never reaches the question of the code.
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", "wrong", code: Code()).Error);

        var code = Code();
        var login = auth.Login("fake.user", Password, code: code);
        Assert.Null(login.Error);
        Assert.NotNull(login.Credential);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM auth_login_failures"));

        // The same code, or one of an earlier step, does not open a second session (RFC 6238, section 5.2).
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password, code: code).Error);
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password, code: Code(-1)).Error);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM auth_login_failures"));
        Assert.Null(auth.Login("fake.user", Password, personToken: true, code: Code(1)).Error);
    }

    [Fact]
    public void CA_019_3_wrong_codes_lock_the_account_like_wrong_passwords()
    {
        Enable();
        var wrong = Wrong();

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password, code: wrong).Error);
        }

        Assert.Equal("auth.account_locked", auth.Login("fake.user", Password, code: wrong).Error);
        Assert.Equal("auth.account_locked", auth.Login("fake.user", Password, code: Code()).Error);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'auth.account.locked'"));
        Assert.Equal(5L, Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'auth.login.failed' AND detail LIKE '%secondFactor%'"));
    }

    [Fact]
    public void RF_019_the_person_turns_it_off_with_the_password_and_a_new_code()
    {
        Assert.Equal("auth.second_factor_not_set", auth.DisableSecondFactor(userId, Password, null));
        Enable();
        Assert.Equal("auth.invalid_credentials", auth.DisableSecondFactor(userId, "wrong", Code()));
        Assert.Equal("auth.second_factor_invalid", auth.DisableSecondFactor(userId, Password, null));
        // The code that turned it on was of an earlier step, so it is spent.
        Assert.Equal("auth.second_factor_invalid", auth.DisableSecondFactor(userId, Password, Code(-1)));
        Assert.Equal("active", auth.SecondFactorState(userId));

        Assert.Null(auth.DisableSecondFactor(userId, Password, Code()));

        Assert.Equal("none", auth.SecondFactorState(userId));
        Assert.False(secrets.Values.ContainsKey(userId));
        Assert.Null(auth.Login("fake.user", Password).Error);
        Assert.Equal(["auth.second_factor.disable:denied", "auth.second_factor.disable:denied", "auth.second_factor.disable:allowed"],
            Audit("auth.second_factor.disable"));
    }

    [Fact]
    public void RF_019_a_pending_second_factor_is_dropped_with_the_password_alone()
    {
        Assert.Null(auth.StartSecondFactor(userId, Password).Error);

        Assert.Null(auth.DisableSecondFactor(userId, Password, null));

        Assert.Equal("none", auth.SecondFactorState(userId));
        Assert.Empty(secrets.Values);
    }

    [Fact]
    public void RF_020_an_administrator_resets_a_lost_second_factor_and_is_the_actor_of_the_record()
    {
        Assert.False(auth.ResetSecondFactor(userId, Admin));
        Assert.False(auth.ResetSecondFactor("directory-1", Admin));
        Enable();

        Assert.True(auth.ResetSecondFactor(userId, Admin));

        Assert.Equal("none", auth.SecondFactorState(userId));
        Assert.Empty(secrets.Values);
        Assert.Null(auth.Login("fake.user", Password).Error);
        Assert.Equal("admin-1|fake.user|allowed",
            Scalar("SELECT actor_id || '|' || target_label || '|' || result FROM audit_events WHERE action = 'user.second_factor_reset'"));
    }

    [Fact]
    public void RNF_003_the_secret_and_the_codes_never_enter_the_audit_trail()
    {
        var secret = Enable();
        var code = Code();
        Assert.Null(auth.Login("fake.user", Password, code: code).Error);

        var details = string.Join('\n', Rows("SELECT detail FROM audit_events"));
        Assert.DoesNotContain(code, details, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(secret), details, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(secret), details, StringComparison.Ordinal);
    }

    private object Scalar(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@id", userId);
        return command.ExecuteScalar()!;
    }

    private List<string> Rows(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(rows.GetString(0));
        }

        return list;
    }

    private List<string> Audit(string action)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action || ':' || result FROM audit_events WHERE action LIKE @action ORDER BY id";
        command.Parameters.AddWithValue("@action", action);
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(rows.GetString(0));
        }

        return list;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan interval) => now += interval;
    }

    /// <summary>The trail as the public API's requests write to it (RF-020, CA-020.1).</summary>
    private sealed class RequestTrail(IAuditTrail inner) : IAuditTrail
    {
        public long Append(AuditEntry entry)
        {
            using (AuditOrigin.Enter(new AuditOrigin("api", "127.0.0.1", CorrelationId: "fake-request-0002")))
            {
                return inner.Append(entry);
            }
        }
    }

    /// <summary>The secrets in memory, matched like the vault's: the step and one step each side.</summary>
    private sealed class MemorySecrets : ISecondFactorSecrets
    {
        public Dictionary<string, byte[]> Values { get; } = [];

        public void Store(string userId, ReadOnlySpan<byte> secret) => Values[userId] = secret.ToArray();

        public long? Match(string userId, string code, DateTimeOffset at)
        {
            if (!Values.TryGetValue(userId, out var secret))
            {
                return null;
            }

            var step = SecondFactorVault.Step(at);
            for (var candidate = step - 1; candidate <= step + 1; candidate++)
            {
                if (SecondFactorVault.Code(secret, candidate) == code)
                {
                    return candidate;
                }
            }

            return null;
        }

        public bool Remove(string userId) => Values.Remove(userId);
    }
}
