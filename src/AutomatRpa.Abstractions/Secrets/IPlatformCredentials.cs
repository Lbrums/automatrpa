namespace AutomatRpa.Abstractions.Secrets;

/// <summary>Releases a secret to the core itself, for a connection the platform makes on its own (the SMTP server of
/// the notifications, RF-015), owned by the vault module (RF-011). Every release and refusal is audited without the
/// value (CA-011.6). The value never leaves the core: the caller uses it for the connection and zeroes it.</summary>
public interface IPlatformCredentials
{
    /// <summary>The value of the secret <paramref name="secretName"/> of <paramref name="environmentId"/> when it is
    /// of <paramref name="kind"/>; null when it does not exist, is of another kind or cannot be read.</summary>
    /// <param name="environmentId">The secret's environment.</param>
    /// <param name="secretName">Its vault name.</param>
    /// <param name="kind">The secret type the caller needs, such as <c>username_password</c>.</param>
    /// <param name="purpose">Why, for the audit record: a stable code such as <c>notification.smtp</c>.</param>
    DeliveredCredential? Release(string environmentId, string secretName, string kind, string purpose);
}
