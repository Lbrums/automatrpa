namespace AutomatRpa.Protocol;

/// <summary>Versions of the agent-core protocol this build speaks (ADR-007 rule 1, RNF-011).</summary>
public static class ProtocolVersions
{
    /// <summary>The version in <c>Hello.protocol_version</c> for the <c>automatrpa.agent.v1</c> package.</summary>
    public const uint AgentCoreV1 = 1;
}
