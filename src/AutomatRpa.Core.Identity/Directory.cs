namespace AutomatRpa.Core.Identity;

/// <summary>What a directory answered for a login (DEC-36, DEC-137).</summary>
public enum DirectoryOutcome
{
    /// <summary>The directory accepted the name and the password.</summary>
    Authenticated,

    /// <summary>The directory refused them, or the account is not one of the directory.</summary>
    InvalidCredentials,

    /// <summary>The directory could not be reached or did not answer in time.</summary>
    Unavailable,
}

/// <summary>A group of the directory the person belongs to.</summary>
/// <param name="Sid">The group's security identifier, what a role grant names.</param>
/// <param name="Name">The group's name at the login.</param>
public sealed record DirectoryGroup(string Sid, string Name);

/// <summary>A login through the directory.</summary>
/// <param name="Outcome">What the directory answered.</param>
/// <param name="Sid">The person's security identifier, when authenticated.</param>
/// <param name="Username">The person's login name as the directory gives it, when authenticated.</param>
/// <param name="DisplayName">The person's name, when authenticated.</param>
/// <param name="Groups">Every group the person belongs to, nested ones included, when authenticated.</param>
public sealed record DirectoryLogin(DirectoryOutcome Outcome, string? Sid = null, string? Username = null, string? DisplayName = null,
    IReadOnlyList<DirectoryGroup>? Groups = null)
{
    /// <summary>A refusal.</summary>
    public static DirectoryLogin Invalid { get; } = new(DirectoryOutcome.InvalidCredentials);

    /// <summary>An unreachable directory.</summary>
    public static DirectoryLogin Down { get; } = new(DirectoryOutcome.Unavailable);
}

/// <summary>The corporate directory people log in with (RF-019, DEC-36): Active Directory over LDAPS in v1. The
/// core binds as the person, with the name and password the person gave, and reads its groups; it keeps no
/// directory credential of its own (DEC-137). The call goes over the network and never runs under the database
/// gate.</summary>
public interface IDirectory
{
    /// <summary>Whether a directory is configured; when not, every login is local.</summary>
    bool Configured { get; }

    /// <summary>Authenticates <paramref name="username"/> with <paramref name="password"/> and reads its groups.
    /// Never throws for a refusal or an outage: it answers them.</summary>
    DirectoryLogin Authenticate(string username, ReadOnlySpan<char> password);
}
