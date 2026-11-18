using System.Text.RegularExpressions;
using AutomatRpa.Core.Persistence.Migrations;

namespace AutomatRpa.Core.Persistence.Tests;

/// <summary>CA-023.3 (RF-023; Data model D5, section 13; API specification, section 6): the state machines are
/// published, and what is published is what protects the database. The transitions of the migrated
/// <c>state_machine</c> table are exactly those of the diagrams in the data model, and every state of a machine
/// is a value of the matching state type of the OpenAPI document.</summary>
public sealed partial class StateMachinePublicationTests
{
    private static readonly string Repository = FindRepository();

    [GeneratedRegex(@"^\s*(\[\*\]|[a-z_]+) --> ([a-z_]+)", RegexOptions.Multiline)]
    private static partial Regex Arrow();

    private static string FindRepository()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "AutomatRpa.slnx")))
            {
                return d.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root not found");
    }

    /// <summary>The transitions of each diagram of section 13, by entity kind, without the initial arrows.</summary>
    private static Dictionary<string, HashSet<(string From, string To)>> Documented()
    {
        var text = File.ReadAllText(Path.Combine(Repository, "docs", "architecture", "data-model.md")).ReplaceLineEndings("\n");
        var section = text[text.IndexOf("## 13. Máquinas de estados", StringComparison.Ordinal)..text.IndexOf("## 14.", StringComparison.Ordinal)];
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal) { ["RUN"] = "run", ["STEP"] = "step_run", ["TRY"] = "attempt" };
        var result = new Dictionary<string, HashSet<(string, string)>>(StringComparer.Ordinal);
        foreach (var block in section.Split("```mermaid", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var diagram = block[..block.IndexOf("```", StringComparison.Ordinal)];
            var kind = kinds.Single(k => diagram.Contains($" as {k.Key} ", StringComparison.Ordinal)).Value;
            result[kind] = [.. Arrow().Matches(diagram).Where(m => m.Groups[1].Value != "[*]").Select(m => (m.Groups[1].Value, m.Groups[2].Value))];
        }

        return result;
    }

    private static HashSet<string> ApiStates(string schema)
    {
        // A Windows checkout may carry CRLF line endings.
        var text = File.ReadAllText(Path.Combine(Repository, "docs", "api", "openapi.yaml")).ReplaceLineEndings("\n");
        var match = Regex.Match(text, $@"\n    {schema}:\n      type: string\n      enum: \[([^\]]+)\]");
        Assert.True(match.Success, $"{schema} is not a string enum in openapi.yaml");
        return [.. match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)];
    }

    [Fact]
    public void CA_023_3_the_published_state_machines_are_the_ones_the_database_enforces()
    {
        using var database = new TempDatabase();
        new Migrator(TimeProvider.System).Migrate(database.Path, PlatformMigrations.All);
        using var connection = PlatformDatabase.Open(database.Path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT entity_kind, from_state, to_state FROM state_machine;";
        var enforced = new Dictionary<string, HashSet<(string, string)>>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var kind = rows.GetString(0);
                if (!enforced.TryGetValue(kind, out var set))
                {
                    enforced[kind] = set = [];
                }

                set.Add((rows.GetString(1), rows.GetString(2)));
            }
        }

        var documented = Documented();
        Assert.Equal(["attempt", "run", "step_run"], enforced.Keys.Order(StringComparer.Ordinal));
        foreach (var (kind, transitions) in enforced)
        {
            Assert.True(transitions.SetEquals(documented[kind]),
                $"{kind}: in the database only: {string.Join(", ", transitions.Except(documented[kind]))}; in the document only: {string.Join(", ", documented[kind].Except(transitions))}");
        }

        foreach (var (kind, schema) in new[] { ("run", "RunState"), ("step_run", "StepRunState"), ("attempt", "AttemptState") })
        {
            var states = enforced[kind].SelectMany(t => new[] { t.Item1, t.Item2 }).ToHashSet(StringComparer.Ordinal);
            Assert.Subset(ApiStates(schema), states);
        }
    }
}
