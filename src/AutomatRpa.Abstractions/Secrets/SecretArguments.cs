namespace AutomatRpa.Abstractions.Secrets;

/// <summary>The guard of every command line of the product (CA-018.3, RF-011, RNF-003): a secret is never a
/// command-line argument, since the process list, the shell history and the audit of process creation keep
/// them. An option whose name says it carries a secret is refused before the command runs, with how to pass the
/// secret instead.</summary>
public static class SecretArguments
{
    private static readonly string[] SecretWords = ["password", "passwd", "passphrase", "secret", "token", "apikey", "api-key", "private-key"];

    /// <summary>The message that explains how secrets reach the commands.</summary>
    public const string Guidance =
        "secrets are never passed as command-line arguments (RF-011): the command reads them from the standard input " +
        "(for example: Get-Content token.txt | automatrpa-agent enroll ..., or type it when the command asks; it is not echoed)";

    /// <summary>The first argument of <paramref name="args"/> that names a secret option, such as
    /// <c>--password</c> or <c>--token=...</c>, or null.</summary>
    public static string? Find(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        foreach (var arg in args)
        {
            if (!arg.StartsWith('-'))
            {
                continue;
            }

            var name = arg.TrimStart('-').Split('=', 2)[0].Replace('_', '-').ToLowerInvariant();
            if (SecretWords.Any(word => name.Contains(word, StringComparison.Ordinal)))
            {
                return arg.Split('=', 2)[0];
            }
        }

        return null;
    }
}
