extern alias CliHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Vault;
using DomainCommands = CliHost::AutomatRpa.Cli.DomainCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The optional second factor of local people through the public API and the CLI (RF-019, CA-019.3,
/// DEC-144): enrollment with the secret shown once and kept in the vault, the code at the login of the browser and
/// of the CLI, turning it off, and the administrator's reset of a lost factor, audited (RF-020).</summary>
public sealed partial class UserRoutesTests
{
    /// <summary>The code of the Base32 <paramref name="secret"/> at <paramref name="offset"/> steps from now.</summary>
    private static string Totp(string secret, int offset = 0) =>
        SecondFactorVault.Code(FromBase32(secret), SecondFactorVault.Step(DateTimeOffset.UtcNow) + offset);

    private static byte[] FromBase32(string text)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    private async Task<Reply> SecondFactorLogin(string username, string? otp)
    {
        using var client = NewClient();
        var response = await client.PostAsJsonAsync("session", new { username, password = Password, otp }, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null, text, response);
    }

    /// <summary>Turns on the second factor of <paramref name="caller"/>; returns the Base32 secret and the step of
    /// the code that confirmed it.</summary>
    private static async Task<string> EnableSecondFactor(Caller caller)
    {
        var started = await Send(caller, HttpMethod.Post, "session/second-factor", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, started.Status);
        var secret = (string)started.Body!["secret"]!;
        Assert.Equal(HttpStatusCode.NoContent, (await Send(caller, HttpMethod.Post, "session/second-factor/confirm", new { otp = Totp(secret) })).Status);
        return secret;
    }

    [Fact]
    public async Task RF_019_a_person_turns_the_second_factor_on_and_the_login_then_asks_for_the_code()
    {
        await Start("production");
        AddUser("fake.person", ("operator", production, null));
        var person = await As("fake.person");
        Assert.Equal("none", (string?)(await Send(person, HttpMethod.Get, "session")).Body!["secondFactor"]);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(person, HttpMethod.Post, "session/second-factor", new { })).Status);
        var wrong = await Send(person, HttpMethod.Post, "session/second-factor", new { password = "fake-Wrong-pass-0009" });
        Assert.Equal((HttpStatusCode.Forbidden, "auth.invalid_credentials"), (wrong.Status, (string?)wrong.Body!["code"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(person, HttpMethod.Post, "session/second-factor", new { password = Password }, csrf: false)).Status);

        var started = await Send(person, HttpMethod.Post, "session/second-factor", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, started.Status);
        var secret = (string)started.Body!["secret"]!;
        Assert.Equal(32, secret.Length);
        Assert.Equal($"otpauth://totp/AutomatRPA%3Afake.person?secret={secret}&issuer=AutomatRPA&algorithm=SHA1&digits=6&period=30",
            (string?)started.Body!["uri"]);
        Assert.Equal("no-store", started.Response.Headers.CacheControl?.ToString());
        Assert.Equal("pending", (string?)(await Send(person, HttpMethod.Get, "session")).Body!["secondFactor"]);
        // The secret is in the vault only: neither the users nor the audit trail hold it, in any encoding.
        var hex = Convert.ToHexString(FromBase32(secret));
        foreach (var table in new[] { "users", "audit_events" })
        {
            Assert.DoesNotContain(secret, Dump(table), StringComparison.Ordinal);
            Assert.DoesNotContain(hex, Dump(table), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(string.Empty, Scalar("SELECT second_factor_secret FROM users WHERE username = 'fake.person'"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(person, HttpMethod.Post, "session/second-factor/confirm", new { })).Status);
        var code = Totp(secret);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(person, HttpMethod.Post, "session/second-factor/confirm", new { otp = code })).Status);
        Assert.Equal("active", (string?)(await Send(person, HttpMethod.Get, "session")).Body!["secondFactor"]);
        var again = await Send(person, HttpMethod.Post, "session/second-factor", new { password = Password });
        Assert.Equal((HttpStatusCode.Conflict, "auth.second_factor_active"), (again.Status, (string?)again.Body!["code"]));

        var missing = await SecondFactorLogin("fake.person", null);
        Assert.Equal((HttpStatusCode.Unauthorized, "auth.second_factor_required"), (missing.Status, (string?)missing.Body!["code"]));
        Assert.False(missing.Response.Headers.Contains("Set-Cookie"));
        // The code that confirmed is spent; the next step's code opens the session.
        var replayed = await SecondFactorLogin("fake.person", code);
        Assert.Equal((HttpStatusCode.Unauthorized, "auth.invalid_credentials"), (replayed.Status, (string?)replayed.Body!["code"]));
        Assert.Equal(HttpStatusCode.OK, (await SecondFactorLogin("fake.person", Totp(secret, 1))).Status);

        Assert.Equal(["allowed", "allowed"], Audit("auth.second_factor.").Select(a => a.Result));
        Assert.Contains(Audit("auth.login"), a => a.Detail.Contains("secondFactor", StringComparison.Ordinal));
        Assert.DoesNotContain(code, string.Join('\n', Audit("auth.").Select(a => a.Detail)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_019_the_person_turns_the_second_factor_off_with_the_password_and_a_new_code()
    {
        await Start("production");
        AddUser("fake.person", ("operator", production, null));
        var person = await As("fake.person");
        var secret = await EnableSecondFactor(person);

        var noCode = await Send(person, HttpMethod.Post, "session/second-factor/disable", new { password = Password });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "auth.second_factor_invalid"), (noCode.Status, (string?)noCode.Body!["code"]));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(person, HttpMethod.Post, "session/second-factor/disable", new { password = "fake-Wrong-pass-0009", otp = Totp(secret, 1) })).Status);
        Assert.Equal(HttpStatusCode.NoContent,
            (await Send(person, HttpMethod.Post, "session/second-factor/disable", new { password = Password, otp = Totp(secret, 1) })).Status);

        Assert.Equal("none", (string?)(await Send(person, HttpMethod.Get, "session")).Body!["secondFactor"]);
        Assert.Equal(HttpStatusCode.OK, (await SecondFactorLogin("fake.person", null)).Status);
        var notSet = await Send(person, HttpMethod.Post, "session/second-factor/disable", new { password = Password });
        Assert.Equal((HttpStatusCode.Conflict, "auth.second_factor_not_set"), (notSet.Status, (string?)notSet.Body!["code"]));
        Assert.Equal(["auth.second_factor.disable:denied", "auth.second_factor.disable:allowed"],
            Audit("auth.second_factor.disable").Select(a => $"{a.Action}:{a.Result}"));
    }

    [Fact]
    public async Task RF_019_an_administrator_resets_a_lost_second_factor_only_where_it_manages_the_person()
    {
        await Start();
        var target = AddUser("fake.person", ("operator", production, null));
        AddUser("dev.admin", ("administrator", development, null));
        AddUser("plain.dev", ("developer", development, null));
        await EnableSecondFactor(await As("fake.person"));
        var admin = await As("root.admin");

        // Without users.manage, and with it in development alone for a person of production: refused and audited.
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("plain.dev"), HttpMethod.Delete, $"users/{target}/second-factor")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("dev.admin"), HttpMethod.Delete, $"users/{target}/second-factor")).Status);
        Assert.Equal(2, Audit("authorization.denied").Count(a => a.Detail.Contains("user.second_factor_reset", StringComparison.Ordinal) && a.Target == target));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, "users/not-an-id/second-factor")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, $"users/{Guid.NewGuid()}/second-factor")).Status);
        Assert.Equal("active", Scalar($"SELECT second_factor_state FROM users WHERE id = '{target}'"));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"users/{target}/second-factor")).Status);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, $"users/{target}/second-factor")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SecondFactorLogin("fake.person", null)).Status);
        var reset = Assert.Single(Audit("user.second_factor_reset"));
        Assert.Equal(("allowed", "root.admin", target), (reset.Result, reset.Actor, reset.Target));
    }

    [Fact]
    public async Task RF_018_the_cli_reads_the_code_of_the_second_factor_like_the_password_and_logs_in()
    {
        await Start("production");
        var secret = await EnableSecondFactor(await As("root.admin"));
        var profile = Path.Combine(directory, "profile");
        string[] args = ["login", "--server", core!.ApiAddress!.GetLeftPart(UriPartial.Authority), "--user", "root.admin", "--pin", pinned!];

        (int Code, string Out, string Err) Login(string input)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = DomainCommands.TryRun(args, new StringReader(input), output, error, profile) ?? -1;
            return (code, output.ToString(), error.ToString());
        }

        var wrong = Login($"{Password}\n{(Totp(secret, 1) == "000000" ? "111111" : "000000")}\n");
        Assert.NotEqual(CliHost::AutomatRpa.Cli.Program.Ok, wrong.Code);
        Assert.Contains("auth.invalid_credentials", wrong.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(DomainCommands.LoginFile(profile)));

        var code = Totp(secret, 1);
        var login = Login($"{Password}\n{code}\n");

        Assert.True(login.Code == CliHost::AutomatRpa.Cli.Program.Ok, login.Err);
        Assert.Contains("logged in", login.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(code, login.Out + login.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(code, await File.ReadAllTextAsync(DomainCommands.LoginFile(profile), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }
}
