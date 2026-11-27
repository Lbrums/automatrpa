using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Writes <c>step_runs.pending_reason</c> for the dispatcher (RF-008, CA-008.4; Data model, section 6.5):
/// the orchestration module owns the step runs, so the queue and schedule module records a wait only through this
/// class (RNF-020). The reason changes only on a pending step run and only when it differs, so a pass that finds the
/// same wait again writes nothing; the step run's version grows with each change, as for any change the API shows
/// (ADR-009). The dispatch of an attempt clears it (<c>AttemptLedger.Dispatch</c>).</summary>
public sealed class StepRunWaits(SqliteConnection connection) : IStepRunWaits
{
    private readonly Lock gate = PlatformDatabase.Gate(connection);

    /// <inheritdoc />
    public bool RecordWait(string stepRunId, StepWaitReason reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        var code = reason switch
        {
            StepWaitReason.WaitingSlot => "waiting_slot",
            StepWaitReason.MissingCapability => "missing_capability",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
        };
        lock (gate)
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = """
                UPDATE step_runs SET pending_reason = @reason, version = version + 1
                WHERE id = @id AND state = 'pending' AND pending_reason IS NOT @reason;
                """;
            command.Parameters.AddWithValue("@reason", code);
            command.Parameters.AddWithValue("@id", stepRunId);
            return command.ExecuteNonQuery() == 1;
        }
    }
}
