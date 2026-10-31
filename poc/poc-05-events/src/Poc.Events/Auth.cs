using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;

namespace Poc.Events;

/// <summary>Who holds a stream: a user session (cookie) or a token restricted to one flow (CA-017.4).</summary>
public sealed record Identity(string Kind, string Name, string? SessionId, string? FlowScope)
{
    public string Key => $"{Kind}:{Name}";
}

/// <summary>
/// In-memory copy of the folder roles (ADR-009, rule "Autorização por evento"). A change replaces the
/// user's entry atomically, so the next check on any stream already sees it.
/// </summary>
public sealed class Permissions
{
    public static readonly string[] Folders = ["fin", "ops", "hr"];
    readonly ConcurrentDictionary<string, ImmutableHashSet<string>> _roles = new();
    public long Version;

    public Permissions()
    {
        // Obviously fake users. ana sees fin and ops, bia only ops, caio nothing; u01..u40 are load users.
        Set("ana", ["fin", "ops"]);
        Set("bia", ["ops"]);
        Set("caio", []);
        for (var i = 1; i <= 40; i++) Set($"u{i:00}", Folders);
    }

    public bool Exists(string user) => _roles.ContainsKey(user);
    public ImmutableHashSet<string> Of(string user) => _roles.TryGetValue(user, out var r) ? r : [];

    public void Set(string user, IEnumerable<string> folders)
    {
        _roles[user] = folders.ToImmutableHashSet();
        Interlocked.Increment(ref Version);
    }

    /// <summary>Folder-less events (agent state) are visible to any user with at least one role.</summary>
    public bool CanSee(Identity id, string? folder, string? flow)
    {
        if (id.Kind == "token") return flow is not null && flow == id.FlowScope;
        var roles = Of(id.Name);
        return folder is null ? roles.Count > 0 : roles.Contains(folder);
    }
}

public sealed class Session(string user)
{
    public string User { get; } = user;
    public long LastActivityTicks = DateTime.UtcNow.Ticks;
}

/// <summary>
/// Cookie sessions with inactivity expiry (RNF-002). Streams and background refetches do not renew the
/// session (Q-09.5); expiry closes every stream of the session with "session-expired".
/// </summary>
public sealed class Sessions(Options options)
{
    public const string Cookie = "arp_sid";
    readonly ConcurrentDictionary<string, Session> _sessions = new();

    // Fake tokens restricted to one flow; the values are placeholders, not secrets.
    public static readonly IReadOnlyDictionary<string, string> Tokens = new Dictionary<string, string>
    {
        ["poc-fake-token-flow-f01"] = "f01",
        ["poc-fake-token-flow-f15"] = "f15",
    };

    public string Create(string user)
    {
        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _sessions[sid] = new Session(user);
        return sid;
    }

    public Session? Get(string sid) => _sessions.TryGetValue(sid, out var s) ? s : null;
    public bool Remove(string sid) => _sessions.TryRemove(sid, out _);
    public IEnumerable<string> OfUser(string user) => _sessions.Where(p => p.Value.User == user).Select(p => p.Key).ToList();

    public TimeSpan Idle => TimeSpan.FromSeconds(options.SessionIdleSeconds);

    public List<string> Expire()
    {
        var limit = DateTime.UtcNow.Ticks - Idle.Ticks;
        var gone = _sessions.Where(p => Interlocked.Read(ref p.Value.LastActivityTicks) < limit).Select(p => p.Key).ToList();
        foreach (var sid in gone) _sessions.TryRemove(sid, out _);
        return gone;
    }
}

/// <summary>Resolves the caller from the session cookie or a bearer token.</summary>
public sealed class Auth(Sessions sessions)
{
    public const string BackgroundHeader = "X-Arp-Background";

    /// <param name="renew">False for streams; requests with the background header never renew (Q-09.5).</param>
    public Identity? Authenticate(HttpContext ctx, bool renew)
    {
        var authz = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (authz is not null && authz.StartsWith("Bearer ", StringComparison.Ordinal))
            return Sessions.Tokens.TryGetValue(authz[7..], out var flow) ? new Identity("token", $"flow-{flow}", null, flow) : null;
        if (!ctx.Request.Cookies.TryGetValue(Sessions.Cookie, out var sid) || sessions.Get(sid) is not { } s) return null;
        if (renew && ctx.Request.Headers[BackgroundHeader].Count == 0) Interlocked.Exchange(ref s.LastActivityTicks, DateTime.UtcNow.Ticks);
        return new Identity("user", s.User, sid, null);
    }

    /// <summary>
    /// Defense in depth: browsers send Sec-Fetch-Site; anything but same-origin (or a direct navigation) is refused.
    /// Non-browser clients do not send it.
    /// </summary>
    public static bool SameOriginOrDirect(HttpContext ctx)
    {
        var site = ctx.Request.Headers["Sec-Fetch-Site"].FirstOrDefault();
        return site is null or "same-origin" or "none";
    }
}
