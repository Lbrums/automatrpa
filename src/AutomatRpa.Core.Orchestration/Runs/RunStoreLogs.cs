using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Attempt logs in the run store of the attempt's run (Data model, sections 7 and 8.1): lines are stored
/// once by position and the highest position without gaps is acknowledged (Q-AG.2). Logs change no state, so
/// nothing commits in the platform database.</summary>
public sealed class RunStoreLogs(SqliteConnection connection, RunDataRoot data) : IAttemptLogStore
{
    /// <inheritdoc />
    public ulong Append(AttemptKey attempt, IReadOnlyList<AttemptLogLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        string? storePath;
        using (var find = connection.CreateCommand())
        {
            find.CommandText = """
                SELECT r.store_path FROM attempts a JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id
                WHERE a.id = @id AND a.dispatch_seq = @seq;
                """;
            find.Parameters.AddWithValue("@id", attempt.AttemptId);
            find.Parameters.AddWithValue("@seq", (long)attempt.DispatchSeq);
            storePath = find.ExecuteScalar() as string;
        }

        if (storePath is null)
        {
            return 0;
        }

        try
        {
            using var store = RunStore.Open(data.RunDirectory(storePath));
            var through = store.AppendLogs(attempt.AttemptId, [.. lines
                .Where(l => l.Seq is >= 1 and <= long.MaxValue)
                .Select(l => new RunLogLine((long)l.Seq, l.At, l.Level, l.Source, l.Message, l.Truncated))]);
            return (ulong)through;
        }
        catch (FileNotFoundException)
        {
            // A run without its store keeps no logs; acknowledging nothing makes the agent keep them (Q-AG.2).
            return 0;
        }
    }
}
