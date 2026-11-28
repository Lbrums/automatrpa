using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Identity component checks with real SQLite and transactional audit (RF-019, RNF-002, DEC-112).</summary>
public sealed class LocalAuthenticationTests : IDisposable
{
    private const string Password = "fake-local-password-0001";
    private readonly string folder = Directory.CreateTempSubdirectory("arp-auth-").FullName;
    private readonly ManualClock clock = new();
    private readonly SqliteConnection connection;
    private readonly LocalAuthentication auth;
    private readonly string userId = Guid.NewGuid().ToString();

    public LocalAuthenticationTests()
    {
        var path = Path.Combine(folder, "platform.db");
        new Migrator(clock).Migrate(path, PlatformMigrations.All);
        connection = PlatformDatabase.Open(path);
        Execute("INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, 'fake.user', 'Fake User', 'local', @hash, 0)",
            ("@id", userId), ("@hash", PasswordHasher.Hash(Password)));
        auth = new(connection, new RequestTrail(new AuditTrail(connection, clock)), clock);
    }

    public void Dispose()
    {
        connection.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void RNF_002_sessions_store_no_cookie_and_reject_missing_expired_or_revoked_credentials()
    {
        var login = auth.Login("FAKE.USER", Password);
        Assert.Null(login.Error);
        Assert.Equal(userId, login.User!.Id);
        Assert.Equal(43, login.Credential!.Length);
        Assert.DoesNotContain(login.Credential, login.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(login.CsrfToken!, auth.Session(login.Credential, false)!.ToString(), StringComparison.Ordinal);
        Assert.True(LocalAuthentication.ValidCsrf(login.Credential, login.CsrfToken!));
        Assert.False(LocalAuthentication.ValidCsrf(login.Credential, new string('x', 43)));
        Assert.False(LocalAuthentication.ValidCsrf("bad", login.CsrfToken!));
        Assert.False(LocalAuthentication.ValidCsrf(login.Credential, "bad"));
        Assert.DoesNotContain(login.Credential, Scalar("SELECT id_hash FROM sessions").ToString()!, StringComparison.Ordinal);
        Assert.DoesNotContain(login.CsrfToken!, Scalar("SELECT csrf_hash FROM sessions").ToString()!, StringComparison.Ordinal);
        Assert.Equal(login.CsrfToken, auth.Session(login.Credential, false)!.CsrfToken);
        Assert.Null(auth.Session("bad", false));
        Assert.Null(auth.Session(new string('x', 43), false));
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(auth.Session(login.Credential, true));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'auth.login'"));
    }

    [Fact]
    public void ADR_009_background_events_do_not_renew_but_foreground_activity_renews_idle_expiry()
    {
        var login = auth.Login("fake.user", Password);
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(login.ExpiresAt, auth.Session(login.Credential!, false)!.ExpiresAt);
        var renewed = auth.Session(login.Credential!, true)!;
        Assert.Equal(clock.GetUtcNow().AddMinutes(30), renewed.ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.NotNull(auth.Session(login.Credential!, false));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(auth.Session(login.Credential!, true));
    }

    [Fact]
    public void RF_019_each_login_gets_an_independent_session_and_logout_revokes_only_that_session()
    {
        var first = auth.Login("fake.user", Password);
        var second = auth.Login("fake.user", Password);
        Assert.NotEqual(first.Credential, second.Credential);
        Assert.False(LocalAuthentication.ValidCsrf(first.Credential!, second.CsrfToken!));
        Assert.True(auth.Logout(first.Credential!));
        Assert.False(auth.Logout(first.Credential!));
        Assert.False(auth.Logout("bad"));
        Assert.False(auth.Logout(new string('x', 43)));
        Assert.Null(auth.Session(first.Credential!, false));
        Assert.NotNull(auth.Session(second.Credential!, false));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'auth.logout'"));
    }

    [Fact]
    public void CA_019_3_the_durable_rolling_failure_window_locks_and_audits_without_extending_lockout()
    {
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", "wrong").Error);
        clock.Advance(TimeSpan.FromMinutes(14));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", "wrong").Error);
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", "wrong").Error);
        Assert.Equal("auth.account_locked", auth.Login("fake.user", "wrong").Error);
        var until = Scalar("SELECT locked_until FROM users");
        clock.Advance(TimeSpan.FromMinutes(1));
        var reopened = new LocalAuthentication(connection, new RequestTrail(new AuditTrail(connection, clock)), clock);
        Assert.Equal("auth.account_locked", reopened.Login("fake.user", Password).Error);
        Assert.Equal(until, Scalar("SELECT locked_until FROM users"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'auth.account.locked'"));
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Null(reopened.Login("fake.user", Password).Error);
        Assert.Equal(0L, Scalar("SELECT failed_attempts FROM users"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM auth_login_failures"));
    }

    [Fact]
    public async Task CA_019_3_concurrent_failures_are_not_lost()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => auth.Login("fake.user", "wrong"))));
        Assert.Single(results, r => r.Error == "auth.account_locked");
        Assert.Equal(5L, Scalar("SELECT failed_attempts FROM users"));
    }

    [Fact]
    public void RF_019_unknown_disabled_and_directory_users_never_receive_local_credentials()
    {
        Assert.Equal("auth.invalid_credentials", auth.Login("missing", Password).Error);
        Execute("UPDATE users SET status = 'disabled'");
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password).Error);
        Execute("UPDATE users SET status = 'active', kind = 'directory', directory_sid = 'S-FAKE', password_hash = NULL");
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password).Error);
        Assert.Equal("auth.local_user_required", auth.ChangePassword(userId, Password, "fake-replacement-password"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sessions"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM auth_login_failures"));
    }

    [Fact]
    public void RF_019_expired_lockout_starts_a_new_failure_window_and_success_resets_failures()
    {
        for (var i = 0; i < 5; i++)
        {
            auth.Login("fake.user", "wrong");
        }

        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", "wrong").Error);
        Assert.Equal(1L, Scalar("SELECT failed_attempts FROM users"));
        Assert.Null(auth.Login("fake.user", Password).Error);
        Assert.Equal(0L, Scalar("SELECT failed_attempts FROM users"));
    }

    [Fact]
    public void RF_018_person_tokens_are_single_issue_hashed_revocable_and_expire_absolutely()
    {
        var login = auth.Login("fake.user", Password, personToken: true);
        Assert.Null(login.Error);
        Assert.Null(login.CsrfToken);
        Assert.Equal(clock.GetUtcNow().AddHours(12), login.ExpiresAt);
        Assert.Equal(userId, auth.PersonToken(login.Credential!)!.User.Id);
        Assert.DoesNotContain(login.Credential!.Split('_', 3)[2], Scalar("SELECT secret_hash FROM api_tokens").ToString()!, StringComparison.Ordinal);
        Assert.Null(auth.PersonToken(login.Credential + "x"));
        Assert.Null(auth.PersonToken("arp_0000000000000000_" + new string('x', 43)));
        Assert.Null(auth.PersonToken("bad"));
        Execute("UPDATE api_tokens SET revoked_at = 1");
        Assert.Null(auth.PersonToken(login.Credential));
        Execute("UPDATE api_tokens SET revoked_at = NULL");
        clock.Advance(TimeSpan.FromHours(12));
        Assert.Null(auth.PersonToken(login.Credential));
    }

    [Fact]
    public void RF_018_base64url_underscores_do_not_split_a_token_secret()
    {
        var secret = new string('_', 43);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        Execute("""
            INSERT INTO api_tokens (id, owner_user_id, name, prefix, secret_hash, created_by, created_at, expires_at)
            VALUES ('fake-token', @user, 'fixture', '0123456789abcdef', @hash, @user, 0, @expires)
            """, ("@user", userId), ("@hash", hash), ("@expires", clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds()));
        Assert.NotNull(auth.PersonToken("arp_0123456789abcdef_" + secret));
        Assert.Null(auth.PersonToken("arp_0123456789ABCDEF_" + secret));
    }

    [Fact]
    public void RF_019_successful_login_rehashes_an_older_password_work_factor()
    {
        var salt = new byte[16];
        var hash = Rfc2898DeriveBytes.Pbkdf2(Password, salt, 1000, HashAlgorithmName.SHA256, 32);
        Execute("UPDATE users SET password_hash = @hash", ("@hash", $"pbkdf2-sha256$1000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}"));
        Assert.Null(auth.Login("fake.user", Password).Error);
        Assert.False(PasswordHasher.NeedsRehash(Scalar("SELECT password_hash FROM users").ToString()));
    }

    [Fact]
    public void RF_019_disabling_a_user_revokes_effective_session_and_token_access_immediately()
    {
        var session = auth.Login("fake.user", Password);
        var token = auth.Login("fake.user", Password, true);
        Execute("UPDATE users SET status = 'disabled'");
        Assert.Null(auth.Session(session.Credential!, false));
        Assert.Null(auth.PersonToken(token.Credential!));
        Assert.Equal("auth.local_user_required", auth.ChangePassword(userId, Password, "fake-replacement-password"));
    }

    [Fact]
    public void RF_019_password_change_revokes_all_person_credentials_and_never_audits_the_passwords()
    {
        var session = auth.Login("fake.user", Password);
        var token = auth.Login("fake.user", Password, true);
        Assert.Equal("auth.invalid_credentials", auth.ChangePassword(userId, "wrong", "fake-replacement-password"));
        Assert.Equal("auth.password_policy", auth.ChangePassword(userId, Password, "short"));
        Assert.NotNull(auth.Session(session.Credential!, false));
        Assert.Null(auth.ChangePassword(userId, Password, "fake-replacement-password"));
        Assert.Null(auth.Session(session.Credential!, false));
        Assert.Null(auth.PersonToken(token.Credential!));
        Assert.Equal("auth.invalid_credentials", auth.Login("fake.user", Password).Error);
        Assert.Null(auth.Login("fake.user", "fake-replacement-password").Error);
        Assert.DoesNotContain(Password, Scalar("SELECT group_concat(detail) FROM audit_events").ToString()!, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-replacement-password", Scalar("SELECT group_concat(detail) FROM audit_events").ToString()!, StringComparison.Ordinal);
    }

    [Fact]
    public void AP_05_audit_failure_rolls_back_the_login_and_password_change()
    {
        var failing = new LocalAuthentication(connection, new FailingAudit(), clock);
        Assert.Throws<IOException>(() => failing.Login("fake.user", Password));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sessions"));
        Assert.Throws<IOException>(() => failing.Login("fake.user", Password, true));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM api_tokens"));
        Assert.Throws<IOException>(() => failing.Login("fake.user", "wrong"));
        Assert.Equal(0L, Scalar("SELECT failed_attempts FROM users"));
        var session = auth.Login("fake.user", Password);
        Assert.Throws<IOException>(() => failing.ChangePassword(userId, Password, "fake-replacement-password"));
        Assert.NotNull(auth.Session(session.Credential!, false));
        Assert.Null(auth.Login("fake.user", Password).Error);
    }

    [Fact]
    public void DEC_112_policy_limits_must_be_positive_and_custom_timeouts_are_applied()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalAuthentication(connection, new FailingAudit(), clock, new() { FailureLimit = 0 }));
        var shorter = new LocalAuthentication(connection, new RequestTrail(new AuditTrail(connection, clock)), clock, new() { SessionIdle = TimeSpan.FromSeconds(1) });
        var login = shorter.Login("fake.user", Password);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(shorter.Session(login.Credential!, false));
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private object Scalar(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan interval) => now += interval;
    }

    /// <summary>The trail as the public API's requests write to it: each record in a request with its correlation
    /// id (RF-020, CA-020.1).</summary>
    private sealed class RequestTrail(IAuditTrail inner) : IAuditTrail
    {
        public long Append(AuditEntry entry)
        {
            using (AuditOrigin.Enter(new AuditOrigin("api", "127.0.0.1", CorrelationId: "fake-request-0001")))
            {
                return inner.Append(entry);
            }
        }
    }

    private sealed class FailingAudit : IAuditTrail
    {
        public long Append(AuditEntry entry) => throw new IOException("fake audit failure");
    }
}
