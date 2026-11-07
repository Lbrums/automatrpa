namespace AutomatRpa.Abstractions.Environments;

/// <summary>The kind of each environment, owned by the configuration module (RF-026; Data model,
/// <c>environments</c>).</summary>
public interface IEnvironmentKinds
{
    /// <summary>True when <paramref name="environmentId"/> is a development environment; false for production
    /// and for an unknown id.</summary>
    bool IsDevelopment(string environmentId);
}
