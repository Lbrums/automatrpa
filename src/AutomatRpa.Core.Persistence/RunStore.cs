using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence;

/// <summary>One parameter of a run as validated at the trigger (<c>run_parameters</c>, CA-010.1).</summary>
public sealed record RunParameter(string Name, string Type, string ValueJson);

/// <summary>One output of a step run (<c>step_outputs</c>, RF-010): its declared type and its value in the value
/// encoding (DEC-89).</summary>
public sealed record StepOutputValue(string Name, string Type, string ValueJson);

/// <summary>The error of an attempt after masking (<c>attempt_errors</c>, RF-003, CA-003.6).</summary>
public sealed record AttemptError(string Category, string Message, string DetailsJson);

/// <summary>A log line of an attempt (<c>logs</c>), untrusted text (T-09).</summary>
public sealed record RunLogLine(long Seq, DateTimeOffset At, string Level, string Source, string Message, bool Truncated);

/// <summary>The run store of one run (Data model, section 7; AP-07, RF-010, DEC-39): a SQLite file
/// <c>run.db</c> in the run's directory, with the accepted schema <c>run-store.sql</c> (DEC-79) and its version
/// in <c>PRAGMA user_version</c>. The core is its only writer (AP-04). Every write is idempotent by an id the
/// platform allocated, so the same data written again after a crash changes nothing (Data model D3, ADR-007
/// rule 7). Values are always bound as parameters, never spliced into SQL (T-09).</summary>
public sealed class RunStore : IDisposable
{
    /// <summary>The schema version this code reads and writes.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The file name inside a run directory.</summary>
    public const string FileName = "run.db";

    private static readonly Lazy<string> Schema = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AutomatRpa.Core.Persistence.RunStore.run-store.sql")
            ?? throw new InvalidOperationException("embedded run store schema not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private readonly SqliteConnection connection;

    private RunStore(SqliteConnection connection) => this.connection = connection;

    /// <summary>Creates the run directory and its store with the run's identity and parameters, or opens the
    /// store a previous attempt at the same trigger created (idempotent by run id). The caller commits the run
    /// in the platform database only after this returns (D3).</summary>
    /// <exception cref="InvalidOperationException">The directory holds the store of another run.</exception>
    public static RunStore Create(string directory, string runId, string flowKey, int flowVersion, DateTimeOffset createdAt, IReadOnlyList<RunParameter> parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowKey);
        ArgumentNullException.ThrowIfNull(parameters);
        Directory.CreateDirectory(directory);
        var store = new RunStore(Connect(Path.Combine(directory, FileName), SqliteOpenMode.ReadWriteCreate));
        try
        {
            using var tx = store.connection.BeginTransaction();
            if (store.UserVersion(tx) == 0)
            {
                store.Execute(tx, Schema.Value);
                store.Execute(tx, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {SchemaVersion};"));
            }
            else
            {
                store.CheckVersion(tx);
            }

            store.Execute(tx, "INSERT OR IGNORE INTO run_meta (singleton, run_id, flow_key, flow_version, created_at) VALUES (1, @run, @flow, @version, @at);",
                ("@run", runId), ("@flow", flowKey), ("@version", flowVersion), ("@at", createdAt.ToUnixTimeMilliseconds()));
            if (store.Scalar(tx, "SELECT run_id FROM run_meta;") as string != runId)
            {
                throw new InvalidOperationException($"{directory} holds the store of another run");
            }

            foreach (var parameter in parameters)
            {
                store.Execute(tx, "INSERT OR IGNORE INTO run_parameters (name, type, value) VALUES (@name, @type, @value);",
                    ("@name", parameter.Name), ("@type", parameter.Type), ("@value", parameter.ValueJson));
            }

            tx.Commit();
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <summary>Opens the store of an existing run.</summary>
    /// <exception cref="FileNotFoundException">The run has no store (Data model, section 8.2: it fails as
    /// interrupted).</exception>
    public static RunStore Open(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("the run has no run store", path);
        }

        var store = new RunStore(Connect(path, SqliteOpenMode.ReadWrite));
        try
        {
            using var tx = store.connection.BeginTransaction();
            store.CheckVersion(tx);
            tx.Commit();
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <summary>The id of the run this store belongs to.</summary>
    public string RunId => (string)ReadOnly(tx => Scalar(tx, "SELECT run_id FROM run_meta;"))!;

    /// <summary>Records the resolved inputs of a step run, secrets excluded (CA-025.4). The first record is kept:
    /// a step resolved again after a crash dispatches the inputs it had.</summary>
    public void WriteInputs(string stepRunId, string inputsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputsJson);
        Write(tx => Execute(tx, "INSERT OR IGNORE INTO step_inputs (step_run_id, inputs) VALUES (@step, @inputs);", ("@step", stepRunId), ("@inputs", inputsJson)));
    }

    /// <summary>The resolved inputs of a step run, or null.</summary>
    public string? Inputs(string stepRunId) =>
        ReadOnly(tx => Scalar(tx, "SELECT inputs FROM step_inputs WHERE step_run_id = @step;", ("@step", stepRunId)) as string);

    /// <summary>Records the final result of the run, once: its status, the message of why it ended (a code the
    /// interface translates) and the flow's outputs.</summary>
    public void WriteResult(string status, string? message, string outputsJson, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        Write(tx => Execute(tx, "INSERT OR IGNORE INTO run_result (singleton, status, message, outputs, at) VALUES (1, @status, @message, @outputs, @at);",
            ("@status", status), ("@message", message), ("@outputs", string.IsNullOrEmpty(outputsJson) ? "{}" : outputsJson), ("@at", at.ToUnixTimeMilliseconds())));
    }

    /// <summary>Removes the final result, when a manual resume returns the run to running (RF-009, CA-009.6): the
    /// run gets a new result when it ends again.</summary>
    public void ClearResult() => Write(tx => Execute(tx, "DELETE FROM run_result;"));

    /// <summary>The final result of the run, or null while it has none.</summary>
    public (string Status, string? Message, string OutputsJson)? Result() => ReadOnly<(string, string?, string)?>(tx =>
    {
        using var command = Command(tx, "SELECT status, message, outputs FROM run_result;", []);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2)) : null;
    });

    /// <summary>Records the outputs of a step run. Outputs are immutable (CA-010.2): a name already recorded
    /// keeps its first value.</summary>
    public void WriteOutputs(string stepRunId, IReadOnlyList<StepOutputValue> outputs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        ArgumentNullException.ThrowIfNull(outputs);
        Write(tx =>
        {
            foreach (var output in outputs)
            {
                Execute(tx, "INSERT OR IGNORE INTO step_outputs (step_run_id, name, type, value) VALUES (@step, @name, @type, @value);",
                    ("@step", stepRunId), ("@name", output.Name), ("@type", output.Type), ("@value", output.ValueJson));
            }
        });
    }

    /// <summary>Records the error of an attempt, once (the first one recorded is kept).</summary>
    public void WriteAttemptError(string attemptId, AttemptError error, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentNullException.ThrowIfNull(error);
        Write(tx => Execute(tx, "INSERT OR IGNORE INTO attempt_errors (attempt_id, category, message, details, at) VALUES (@id, @category, @message, @details, @at);",
            ("@id", attemptId), ("@category", error.Category), ("@message", error.Message),
            ("@details", string.IsNullOrEmpty(error.DetailsJson) ? "{}" : error.DetailsJson), ("@at", at.ToUnixTimeMilliseconds())));
    }

    /// <summary>Stores the log lines of an attempt, once each by position (ADR-009), and returns the highest
    /// position stored without gaps from 1 (Q-AG.2).</summary>
    public long AppendLogs(string attemptId, IReadOnlyList<RunLogLine> lines)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentNullException.ThrowIfNull(lines);
        long through = 0;
        Write(tx =>
        {
            foreach (var line in lines.Where(l => l.Seq >= 1))
            {
                Execute(tx, """
                    INSERT OR IGNORE INTO logs (attempt_id, seq, at, level, source, message, truncated)
                    VALUES (@attempt, @seq, @at, @level, @source, @message, @truncated);
                    """, ("@attempt", attemptId), ("@seq", line.Seq), ("@at", line.At.ToUnixTimeMilliseconds()), ("@level", line.Level),
                    ("@source", line.Source), ("@message", line.Message), ("@truncated", line.Truncated ? 1 : 0));
            }

            // The first position after a gap: seq values from 1 up to it - 1 are all stored.
            through = (long)Scalar(tx, """
                SELECT coalesce(min(l.seq + 1), 1) - 1 FROM (SELECT 0 AS seq UNION ALL SELECT seq FROM logs WHERE attempt_id = @attempt) l
                WHERE NOT EXISTS (SELECT 1 FROM logs n WHERE n.attempt_id = @attempt AND n.seq = l.seq + 1);
                """, ("@attempt", attemptId))!;
        });
        return through;
    }

    /// <summary>The outputs recorded for a step run, by name.</summary>
    public IReadOnlyDictionary<string, StepOutputValue> Outputs(string stepRunId) => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT name, type, value FROM step_outputs WHERE step_run_id = @step ORDER BY name;", [("@step", stepRunId)]);
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, StepOutputValue>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(0)] = new StepOutputValue(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "null" : reader.GetString(2));
        }

        return found;
    });

    /// <summary>The error recorded for an attempt, or null.</summary>
    public AttemptError? Error(string attemptId) => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT category, message, details FROM attempt_errors WHERE attempt_id = @id;", [("@id", attemptId)]);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new AttemptError(reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    });

    /// <summary>The parameters of the run, by name.</summary>
    public IReadOnlyDictionary<string, RunParameter> Parameters() => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT name, type, value FROM run_parameters ORDER BY name;", []);
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, RunParameter>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(0)] = new RunParameter(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }

        return found;
    });

    /// <summary>The log lines of an attempt from a position, in order.</summary>
    public IReadOnlyList<RunLogLine> Logs(string attemptId, long afterSeq = 0) => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT seq, at, level, source, message, truncated FROM logs WHERE attempt_id = @id AND seq > @after ORDER BY seq;",
            [("@id", attemptId), ("@after", afterSeq)]);
        using var reader = command.ExecuteReader();
        var found = new List<RunLogLine>();
        while (reader.Read())
        {
            found.Add(new RunLogLine(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetInt64(5) == 1));
        }

        return found;
    });

    /// <summary>A page of the log lines of an attempt from a position (RF-015): at most <paramref name="limit"/>
    /// lines, of one level when <paramref name="level"/> is given, and containing <paramref name="text"/> as a
    /// phrase of the full-text index when it is given. The text is a quoted phrase, never FTS syntax.</summary>
    public IReadOnlyList<RunLogLine> Logs(string attemptId, long afterSeq, string? level, string? text, int limit) => ReadOnly(tx =>
    {
        var sql = "SELECT l.seq, l.at, l.level, l.source, l.message, l.truncated FROM logs l WHERE l.attempt_id = @id AND l.seq > @after";
        if (level is not null)
        {
            sql += " AND l.level = @level";
        }

        if (!string.IsNullOrEmpty(text))
        {
            sql += " AND l.rowid IN (SELECT rowid FROM logs_fts WHERE logs_fts MATCH @text)";
        }

        sql += " ORDER BY l.seq LIMIT @limit;";
        using var command = Command(tx, sql, [("@id", attemptId), ("@after", afterSeq), ("@level", level), ("@limit", limit),
            ("@text", text is null ? null : "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")]);
        using var reader = command.ExecuteReader();
        var found = new List<RunLogLine>();
        while (reader.Read())
        {
            found.Add(new RunLogLine(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetInt64(5) == 1));
        }

        return found;
    });

    /// <inheritdoc />
    public void Dispose() => connection.Dispose();

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var pragmas = connection.CreateCommand();
            // The same durability as the platform database: data written here is acknowledged afterwards (D3).
            pragmas.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";
            pragmas.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private long UserVersion(SqliteTransaction tx) => (long)Scalar(tx, "PRAGMA user_version;")!;

    private void CheckVersion(SqliteTransaction tx)
    {
        var version = UserVersion(tx);
        if (version != SchemaVersion)
        {
            // Old runs are read by code that knows their version (Data model, section 8.4); none exists yet.
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"run store schema version {version} is not supported"));
        }
    }

    private void Write(Action<SqliteTransaction> work)
    {
        using var tx = connection.BeginTransaction();
        work(tx);
        tx.Commit();
    }

    private T ReadOnly<T>(Func<SqliteTransaction, T> read)
    {
        using var tx = connection.BeginTransaction(deferred: true);
        return read(tx);
    }

    private SqliteCommand Command(SqliteTransaction tx, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }
}
