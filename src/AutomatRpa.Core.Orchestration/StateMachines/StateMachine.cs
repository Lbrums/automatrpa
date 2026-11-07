namespace AutomatRpa.Core.Orchestration.StateMachines;

/// <summary>The entities that follow a published state machine (RF-023). Agents have a status, not a state
/// machine: their history rows are written by the agent session.</summary>
public enum EntityKind
{
    /// <summary>A run (<c>runs</c>).</summary>
    Run,

    /// <summary>A step run, an instance of a step or block (<c>step_runs</c>).</summary>
    StepRun,

    /// <summary>An attempt of a step run (<c>attempts</c>).</summary>
    Attempt,
}

/// <summary>One allowed transition.</summary>
/// <param name="Kind">The entity.</param>
/// <param name="From">State before.</param>
/// <param name="To">State after.</param>
public readonly record struct Transition(EntityKind Kind, string From, string To);

/// <summary>The state machines approved with the data model (Data model, section 13; Q-DM.6, DEC-79). They are
/// the rows of the <c>state_machine</c> table of migration 1, which the database triggers enforce; a test keeps
/// this copy and the table equal, so the code refuses a transition before the database would (CA-023.1) and the
/// same data is what the documentation and the API publish (CA-023.3).</summary>
public static class StateMachine
{
    /// <summary>States of a run, in the order of RF-023.</summary>
    public static readonly IReadOnlyList<string> RunStates = ["queued", "running", "succeeded", "failed", "cancelled", "expired"];

    /// <summary>States of a step run.</summary>
    public static readonly IReadOnlyList<string> StepRunStates =
        ["pending", "running", "waiting_retry", "succeeded", "failed", "skipped", "cancelled"];

    /// <summary>States of an attempt.</summary>
    public static readonly IReadOnlyList<string> AttemptStates = ["dispatched", "running", "succeeded", "failed", "cancelled", "refused"];

    /// <summary>Every allowed transition.</summary>
    public static readonly IReadOnlyList<Transition> Transitions =
    [
        new(EntityKind.Run, "queued", "running"),
        new(EntityKind.Run, "queued", "cancelled"),
        new(EntityKind.Run, "queued", "expired"),
        new(EntityKind.Run, "running", "succeeded"),
        new(EntityKind.Run, "running", "failed"),
        new(EntityKind.Run, "running", "cancelled"),
        new(EntityKind.Run, "failed", "running"),
        new(EntityKind.StepRun, "pending", "running"),
        new(EntityKind.StepRun, "pending", "skipped"),
        new(EntityKind.StepRun, "pending", "cancelled"),
        new(EntityKind.StepRun, "running", "succeeded"),
        new(EntityKind.StepRun, "running", "waiting_retry"),
        new(EntityKind.StepRun, "running", "failed"),
        new(EntityKind.StepRun, "running", "cancelled"),
        new(EntityKind.StepRun, "running", "pending"),
        new(EntityKind.StepRun, "waiting_retry", "pending"),
        new(EntityKind.StepRun, "waiting_retry", "cancelled"),
        new(EntityKind.StepRun, "failed", "pending"),
        new(EntityKind.StepRun, "cancelled", "pending"),
        new(EntityKind.Attempt, "dispatched", "running"),
        new(EntityKind.Attempt, "dispatched", "refused"),
        new(EntityKind.Attempt, "dispatched", "failed"),
        new(EntityKind.Attempt, "dispatched", "cancelled"),
        new(EntityKind.Attempt, "running", "succeeded"),
        new(EntityKind.Attempt, "running", "failed"),
        new(EntityKind.Attempt, "running", "cancelled"),
    ];

    private static readonly HashSet<Transition> Allowed = [.. Transitions];

    /// <summary>The states an entity of this kind has.</summary>
    public static IReadOnlyList<string> States(EntityKind kind) => kind switch
    {
        EntityKind.Run => RunStates,
        EntityKind.StepRun => StepRunStates,
        EntityKind.Attempt => AttemptStates,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The states an entity of this kind is created in: a run starts queued, a step run pending (or
    /// skipped, for a branch not chosen) and an attempt dispatched.</summary>
    public static IReadOnlyList<string> InitialStates(EntityKind kind) => kind switch
    {
        EntityKind.Run => ["queued"],
        EntityKind.StepRun => ["pending", "skipped"],
        EntityKind.Attempt => ["dispatched"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Whether the machine of <paramref name="kind"/> has the transition.</summary>
    public static bool IsAllowed(EntityKind kind, string from, string to) => Allowed.Contains(new Transition(kind, from, to));

    /// <summary>The value of <c>entity_kind</c> in <c>state_machine</c> and <c>state_transitions</c>.</summary>
    public static string StorageName(EntityKind kind) => kind switch
    {
        EntityKind.Run => "run",
        EntityKind.StepRun => "step_run",
        EntityKind.Attempt => "attempt",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
