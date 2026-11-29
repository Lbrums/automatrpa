namespace AutomatRpa.Agent.Attempts;

/// <summary>The agent's local drain (RNF-010, provisional DEC-149): set through the agent's channel by
/// <c>automatrpa update agent</c>, read by the attempt runner, which refuses new dispatches while it lasts. It lives
/// in memory only, so a restarted agent takes work again.</summary>
public sealed class AgentDrain
{
    private Func<int> inFlight = () => 0;

    /// <summary>Whether new dispatches are refused.</summary>
    public bool Draining { get; set; }

    /// <summary>The attempts the agent still holds: starting, running, or with a result the core has not
    /// acknowledged.</summary>
    public int InFlight => inFlight();

    /// <summary>Where <see cref="InFlight"/> is counted, once the attempt runner exists.</summary>
    public void Count(Func<int> attempts) => inFlight = attempts ?? throw new ArgumentNullException(nameof(attempts));
}
