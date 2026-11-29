extern alias CoreHost;

using System.Net;
using System.Net.Http.Headers;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The request limits of the public API (RF-017, P1 in the v1 by DEC-146; DEC-112 and api-security.md): five
/// logins a minute per address before any password is checked, the authenticated traffic of each identity whatever
/// credential it uses, 429 <c>rate.limited</c> with <c>Retry-After</c>, and one audit record per key and window.</summary>
public sealed partial class PublicApiTests
{
    private List<(string Actor, string Policy)> RateRefusals()
    {
        using var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_label, json_extract(detail, '$.policy') FROM audit_events WHERE action = 'rate.denied' ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1)));
        }

        return list;
    }

    private static int RetryAfter(HttpResponseMessage response) =>
        (int)Assert.IsType<TimeSpan>(response.Headers.RetryAfter?.Delta).TotalSeconds;

    [Fact]
    public async Task RF_017_an_identity_over_its_request_limit_gets_429_with_retry_after_on_every_credential_and_one_audit_record()
    {
        await Start(limits: new ApiRateLimitOptions { RequestsPerMinute = 4, LoginPerMinute = 100 });
        await Login();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "session")).Status);
        }

        var (status, body, response) = await Send(HttpMethod.Get, "session");

        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.Equal("rate.limited", (string?)body!["code"]);
        Assert.InRange(RetryAfter(response), 1, 60);
        // A token of the same person shares the window (api-security.md: per identity, not per token).
        var (issued, token, _) = await Send(HttpMethod.Post, "tokens", new { username = "root.admin", password = AdminPassword, name = "fake-cli" });
        Assert.Equal(HttpStatusCode.OK, issued);
        using var bearer = new HttpRequestMessage(HttpMethod.Get, "session");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (string)token!["token"]!);
        using var refused = await client!.SendAsync(bearer, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal([("root.admin", "requests")], RateRefusals());
    }

    [Fact]
    public async Task RF_017_five_logins_a_minute_per_address_then_429_before_any_password_is_checked()
    {
        await Start(limits: new ApiRateLimitOptions { LoginPerMinute = 5 });
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, i % 2 == 0 ? "session" : "tokens", new { username = "fake.nobody", password = "fake-wrong-0001" })).Status);
        }

        var (status, body, response) = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = AdminPassword });
        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.Equal("rate.limited", (string?)body!["code"]);
        Assert.InRange(RetryAfter(response), 1, 60);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(HttpMethod.Post, "tokens", new { username = "root.admin", password = AdminPassword })).Status);

        // The refused logins reached no password check: five failures, no success.
        var audit = Audit();
        Assert.Equal(5, audit.Count(a => a.Action == "auth.login.failed"));
        Assert.DoesNotContain(audit, a => a.Action == "auth.login");
        Assert.Equal([("anonymous", "login")], RateRefusals());
    }

    [Fact]
    public void RF_017_a_window_ends_after_a_minute_and_the_limiter_keeps_a_bounded_number_of_keys()
    {
        var clock = new SteppedClock();
        var limit = new ApiRateLimit(2, 2, clock);
        Assert.True(limit.Acquire("a").Allowed);
        Assert.True(limit.Acquire("a").Allowed);
        var refused = limit.Acquire("a");
        Assert.Equal(new RateDecision(false, 60, true), refused);
        Assert.False(limit.Acquire("a").FirstRefusal);
        Assert.True(limit.Acquire("b").Allowed);
        // Full: a third key is refused in this window, never tracked past the bound.
        Assert.False(limit.Acquire("c").Allowed);

        clock.Advance(TimeSpan.FromSeconds(45));
        Assert.Equal(15, limit.Acquire("a").RetryAfterSeconds);
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.True(limit.Acquire("a").Allowed);
        Assert.True(limit.Acquire("c").Allowed);
        Assert.True(new ApiRateLimit(0, 1, clock).Acquire("any").Allowed);
    }

    /// <summary>A monotonic clock that moves only when told.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }
}
