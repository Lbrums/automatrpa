namespace AutomatRpa.Abstractions.Environments;

/// <summary>The configuration values of an environment (RF-010, Data model <c>config_values</c>), owned by the
/// configuration module. Flows only read them, as <c>config</c> in their expressions; an administrator writes
/// them (CA-010.6). They never hold secrets (RF-011).</summary>
public interface IConfigValues
{
    /// <summary>Every value of <paramref name="environmentId"/>, by name, each one JSON text in the value
    /// encoding. Reads in the caller's shared transaction when one is open.</summary>
    IReadOnlyDictionary<string, string> Values(string environmentId);
}

/// <summary>How long the three levels of run data are kept in an environment (RF-010, RNF-016; Data model section
/// 9, DEC-79), owned by the configuration module.</summary>
/// <param name="Data">The run directory: run store, tables, logs and artifacts (default 30 days).</param>
/// <param name="Detail">The step runs, attempts and state history (default 90 days).</param>
/// <param name="Summary">The run row itself (default 365 days).</param>
public sealed record RunRetention(TimeSpan Data, TimeSpan Detail, TimeSpan Summary)
{
    /// <summary>The defaults approved in Q-DM.3 (DEC-79).</summary>
    public static readonly RunRetention Default = new(TimeSpan.FromDays(30), TimeSpan.FromDays(90), TimeSpan.FromDays(365));
}

/// <summary>The retention of each environment, from its settings (keys <c>retention.data_days</c>,
/// <c>retention.detail_days</c>, <c>retention.summary_days</c>), or the defaults.</summary>
public interface IRetentionSettings
{
    /// <summary>The retention of <paramref name="environmentId"/>.</summary>
    RunRetention Retention(string environmentId);
}
