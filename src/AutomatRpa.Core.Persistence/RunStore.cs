using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence;

/// <summary>One parameter of a run as validated at the trigger (<c>run_parameters</c>, CA-010.1).</summary>
public sealed record RunParameter(string Name, string Type, string ValueJson);

/// <summary>One output of a step run (<c>step_outputs</c>, RF-010): its declared type and its value in the value
/// encoding (DEC-89).</summary>
public sealed record StepOutputValue(string Name, string Type, string ValueJson)
{
    /// <summary>The generated table of a table output (<c>t_&lt;n&gt;</c>), or null.</summary>
    public string? TableName { get; init; }

    /// <summary>The artifact of an artifact output, or of an output delivered as an artifact (CA-010.3), or null.</summary>
    public string? ArtifactId { get; init; }
}

/// <summary>A column of a table output, as its manifest declares it: an identifier and a scalar type
/// (<c>string</c>, <c>int</c>, <c>decimal</c>, <c>bool</c> or <c>datetime</c>).</summary>
public sealed record TableColumn(string Name, string Type);

/// <summary>A table output to load into the run store (RF-010, DEC-39): its rows, already checked against the
/// columns and converted to SQLite values (text, integer or null), are read once while the table is written. An
/// exception from <paramref name="Rows"/> rolls the whole write back.</summary>
/// <param name="OutputName">The output.</param>
/// <param name="Path">The path the step gave, kept in the output's value.</param>
/// <param name="Columns">The manifest's columns.</param>
/// <param name="Rows">The rows, each with one value per column.</param>
public sealed record OutputTable(string OutputName, string Path, IReadOnlyList<TableColumn> Columns, IEnumerable<object?[]> Rows);

/// <summary>An artifact of a step run (<c>artifacts</c>): the bytes are the file named by its id in the run's
/// directory. The name and media type are untrusted text (T-09).</summary>
public sealed record StoredArtifact(string Id, string StepRunId, string AttemptId, string Name, string Kind, string MediaType, long SizeBytes, string Sha256);

/// <summary>A table output as registered (<c>output_tables</c>).</summary>
public sealed record OutputTableInfo(string TableName, string OutputName, string ColumnsJson, long RowCount);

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

    /// <summary>Records the outputs of a successful step run with their files (RF-010, CA-010.3), in one transaction:
    /// each table output becomes a generated table <c>t_&lt;n&gt;</c> with one column per manifest column (<c>c_1</c>,
    /// <c>c_2</c>...; the original names stay in <c>output_tables</c>), every artifact is registered, and the outputs
    /// point to them. Idempotent like <see cref="WriteOutputs(string, IReadOnlyList{StepOutputValue})"/>: a table
    /// already registered for the output is not loaded again. The value of a table output becomes its path and the
    /// number of rows loaded.</summary>
    public void WriteOutputs(string stepRunId, IReadOnlyList<StepOutputValue> outputs, IReadOnlyList<OutputTable> tables, IReadOnlyList<StoredArtifact> artifacts, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(artifacts);
        Write(tx =>
        {
            var loaded = new Dictionary<string, (string Table, long Rows, string Path)>(StringComparer.Ordinal);
            foreach (var table in tables)
            {
                loaded[table.OutputName] = LoadTable(tx, stepRunId, table);
            }

            foreach (var artifact in artifacts)
            {
                Execute(tx, """
                    INSERT OR IGNORE INTO artifacts (id, step_run_id, attempt_id, name, kind, media_type, size_bytes, sha256, created_at)
                    VALUES (@id, @step, @attempt, @name, @kind, @media, @size, @sha, @at);
                    """, ("@id", artifact.Id), ("@step", artifact.StepRunId), ("@attempt", artifact.AttemptId), ("@name", artifact.Name), ("@kind", artifact.Kind),
                    ("@media", artifact.MediaType), ("@size", artifact.SizeBytes), ("@sha", artifact.Sha256), ("@at", at.ToUnixTimeMilliseconds()));
            }

            foreach (var output in outputs)
            {
                var value = output.ValueJson;
                string? tableName = null;
                if (loaded.TryGetValue(output.Name, out var t))
                {
                    tableName = t.Table;
                    value = new System.Text.Json.Nodes.JsonObject { ["path"] = t.Path, ["row_count"] = t.Rows }.ToJsonString();
                }

                Execute(tx, "INSERT OR IGNORE INTO step_outputs (step_run_id, name, type, value, table_name, artifact_id) VALUES (@step, @name, @type, @value, @table, @artifact);",
                    ("@step", stepRunId), ("@name", output.Name), ("@type", output.Type), ("@value", value), ("@table", tableName), ("@artifact", output.ArtifactId));
            }
        });
    }

    private (string Table, long Rows, string Path) LoadTable(SqliteTransaction tx, string stepRunId, OutputTable table)
    {
        using (var existing = Command(tx, "SELECT table_name, row_count FROM output_tables WHERE step_run_id = @step AND output_name = @name;",
            [("@step", stepRunId), ("@name", table.OutputName)]))
        using (var reader = existing.ExecuteReader())
        {
            if (reader.Read())
            {
                return (reader.GetString(0), reader.GetInt64(1), table.Path);
            }
        }

        if (table.Columns.Count is 0 or > 256)
        {
            throw new ArgumentException("a table output has 1 to 256 columns", nameof(table));
        }

        var number = (long)Scalar(tx, "SELECT coalesce(max(CAST(substr(table_name, 3) AS INTEGER)), 0) + 1 FROM output_tables;")!;
        // Generated names only (T-09): t_<n> and c_<i>; the step's names are values in output_tables.
        var name = string.Create(CultureInfo.InvariantCulture, $"t_{number}");
        var columns = table.Columns.Select((c, i) => string.Create(CultureInfo.InvariantCulture, $"c_{i + 1} {StorageType(c.Type)}")).ToList();
        Execute(tx, $"CREATE TABLE {name} (row INTEGER PRIMARY KEY, {string.Join(", ", columns)}) STRICT;");
        var placeholders = string.Join(", ", table.Columns.Select((_, i) => string.Create(CultureInfo.InvariantCulture, $"@c{i + 1}")));
        using var insert = Command(tx, $"INSERT INTO {name} VALUES (@row, {placeholders});", []);
        var row = insert.Parameters.Add("@row", SqliteType.Integer);
        var cells = table.Columns.Select((_, i) => insert.Parameters.Add(string.Create(CultureInfo.InvariantCulture, $"@c{i + 1}"), SqliteType.Text)).ToList();
        long count = 0;
        foreach (var values in table.Rows)
        {
            row.Value = ++count;
            for (var i = 0; i < cells.Count; i++)
            {
                var value = values[i];
                cells[i].SqliteType = value is long ? SqliteType.Integer : SqliteType.Text;
                cells[i].Value = value ?? DBNull.Value;
            }

            insert.ExecuteNonQuery();
        }

        var columnsJson = new System.Text.Json.Nodes.JsonArray([.. table.Columns.Select(c => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["name"] = c.Name, ["type"] = c.Type })]).ToJsonString();
        Execute(tx, "INSERT INTO output_tables (table_name, step_run_id, output_name, columns, row_count) VALUES (@table, @step, @output, @columns, @rows);",
            ("@table", name), ("@step", stepRunId), ("@output", table.OutputName), ("@columns", columnsJson), ("@rows", count));
        return (name, count, table.Path);
    }

    private static string StorageType(string type) => type switch
    {
        "int" or "bool" => "INTEGER",
        "string" or "decimal" or "datetime" => "TEXT",
        _ => throw new ArgumentException($"'{type}' is not a column type", nameof(type)),
    };

    /// <summary>The table outputs of a step run, by output name.</summary>
    public IReadOnlyDictionary<string, OutputTableInfo> Tables(string stepRunId) => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT table_name, output_name, columns, row_count FROM output_tables WHERE step_run_id = @step;", [("@step", stepRunId)]);
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, OutputTableInfo>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(1)] = new OutputTableInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3));
        }

        return found;
    });

    /// <summary>The rows of a generated table, in order, one value per column (text, integer or null).</summary>
    /// <exception cref="ArgumentException">The name is not a registered table.</exception>
    public IReadOnlyList<object?[]> TableRows(string tableName) => ReadOnly(tx =>
    {
        if (Scalar(tx, "SELECT table_name FROM output_tables WHERE table_name = @name;", ("@name", tableName)) is not string known)
        {
            throw new ArgumentException("no such output table", nameof(tableName));
        }

        using var command = Command(tx, $"SELECT * FROM {known} ORDER BY row;", []);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var values = new object?[reader.FieldCount - 1];
            for (var i = 1; i < reader.FieldCount; i++)
            {
                values[i - 1] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(values);
        }

        return rows;
    });

    /// <summary>The artifacts of the run, by id.</summary>
    public IReadOnlyDictionary<string, StoredArtifact> Artifacts() => ReadOnly(tx =>
    {
        using var command = Command(tx, "SELECT id, step_run_id, attempt_id, name, kind, media_type, size_bytes, sha256 FROM artifacts ORDER BY id;", []);
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, StoredArtifact>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(0)] = new StoredArtifact(reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetString(7));
        }

        return found;
    });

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
        using var command = Command(tx, "SELECT name, type, value, table_name, artifact_id FROM step_outputs WHERE step_run_id = @step ORDER BY name;", [("@step", stepRunId)]);
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, StepOutputValue>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(0)] = new StepOutputValue(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "null" : reader.GetString(2))
            {
                TableName = reader.IsDBNull(3) ? null : reader.GetString(3),
                ArtifactId = reader.IsDBNull(4) ? null : reader.GetString(4),
            };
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
