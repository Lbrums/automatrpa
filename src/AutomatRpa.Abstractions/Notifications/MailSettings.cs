namespace AutomatRpa.Abstractions.Notifications;

/// <summary>How the core reaches the SMTP server: always over TLS (RNF-002, T-13).</summary>
public enum MailTlsMode
{
    /// <summary>Plain TCP, then <c>STARTTLS</c> before anything else is sent; a server that does not offer it is refused.</summary>
    StartTls,

    /// <summary>TLS from the first byte (SMTPS, usually port 465).</summary>
    Implicit,
}

/// <summary>The installation's mail settings for notifications (RF-015, DEC-43). The password is never here: it is a
/// <c>username_password</c> secret of the vault, named by <see cref="CredentialSecret"/> in
/// <see cref="CredentialEnvironmentId"/>, and released to the sender only when it sends (RF-011).</summary>
/// <param name="Host">The SMTP server's host name, as its certificate names it.</param>
/// <param name="Port">The SMTP server's port.</param>
/// <param name="Tls">How TLS starts.</param>
/// <param name="Sender">The <c>From</c> address.</param>
/// <param name="RunLinkBase">The public address of the web interface (for example <c>https://rpa.example.test</c>):
/// the mail links to <c>{RunLinkBase}/runs/{id}</c>.</param>
/// <param name="CredentialEnvironmentId">The environment of the credential secret; null for a server without authentication.</param>
/// <param name="CredentialSecret">The name of the credential secret; null for a server without authentication.</param>
public sealed record MailSettings(
    string Host, int Port, MailTlsMode Tls, string Sender, string RunLinkBase, string? CredentialEnvironmentId = null, string? CredentialSecret = null);

/// <summary>Reads the installation's mail settings, owned by the configuration module (Data model <c>settings</c>).</summary>
public interface IMailSettings
{
    /// <summary>The settings, or null when notifications have no mail server yet: mails then wait in the outbox.</summary>
    MailSettings? Current();
}
