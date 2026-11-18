namespace AutomatRpa.Core.Identity;

/// <summary>Configurable local authentication defaults (RF-019, RNF-002, provisional DEC-112).</summary>
public sealed record AuthenticationPolicy
{
    /// <summary>Maximum idle time of a browser session.</summary>
    public TimeSpan SessionIdle { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Absolute lifetime of a CLI person token.</summary>
    public TimeSpan PersonTokenLifetime { get; init; } = TimeSpan.FromHours(12);

    /// <summary>Consecutive failed logins needed for lockout.</summary>
    public int FailureLimit { get; init; } = 5;

    /// <summary>Window in which consecutive failures accumulate.</summary>
    public TimeSpan FailureWindow { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Lockout duration, not extended by requests while locked.</summary>
    public TimeSpan Lockout { get; init; } = TimeSpan.FromMinutes(15);

    internal void Validate()
    {
        if (SessionIdle <= TimeSpan.Zero || PersonTokenLifetime <= TimeSpan.Zero || FailureWindow <= TimeSpan.Zero
            || Lockout <= TimeSpan.Zero || FailureLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(AuthenticationPolicy), "authentication limits must be positive");
        }
    }
}

/// <summary>The local user authenticated by a session or person token. Permissions are resolved anew per request.</summary>
/// <param name="Id">User id.</param>
/// <param name="Username">Login name.</param>
/// <param name="DisplayName">Display name.</param>
public sealed record AuthenticatedUser(string Id, string Username, string DisplayName);

/// <summary>A successful login or an error code; never log or persist the raw credential.</summary>
/// <param name="User">Authenticated user, null on refusal.</param>
/// <param name="Credential">The cookie value or the complete person token, returned once.</param>
/// <param name="CsrfToken">CSRF synchronizer for a browser session; null for bearer.</param>
/// <param name="ExpiresAt">Expiry, null on refusal.</param>
/// <param name="Error">Stable error code on refusal.</param>
public sealed record LoginResult(AuthenticatedUser? User, string? Credential, string? CsrfToken, DateTimeOffset? ExpiresAt, string? Error)
{
    /// <inheritdoc />
    public override string ToString() => nameof(LoginResult);
}

/// <summary>A valid session or person credential, without its secret.</summary>
/// <param name="User">User identity.</param>
/// <param name="ExpiresAt">Current expiry.</param>
/// <param name="CsrfToken">Session synchronizer, null for bearer.</param>
public sealed record AuthenticatedCredential(AuthenticatedUser User, DateTimeOffset ExpiresAt, string? CsrfToken)
{
    /// <inheritdoc />
    public override string ToString() => nameof(AuthenticatedCredential);
}
