using AutomatRpa.Core.Orchestration.StateMachines;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>RF-023: the published state machines of runs, step runs and attempts (Data model, section 13), in the
/// code and in the database, and the state history written with every change.</summary>
public class StateMachineTests
{
    public static TheoryData<EntityKind> Kinds() => [EntityKind.Run, EntityKind.StepRun, EntityKind.Attempt];

    /// <summary>The shortest chain of allowed transitions from the creation to <paramref name="state"/>.</summary>
    private static List<string> PathTo(EntityKind kind, string state)
    {
        var previous = new Dictionary<string, string?>();
        var queue = new Queue<string>();
        var initial = StateMachine.InitialStates(kind)[0];
        previous[initial] = null;
        queue.Enqueue(initial);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var t in StateMachine.Transitions.Where(t => t.Kind == kind && t.From == current && !previous.ContainsKey(t.To)))
            {
                previous[t.To] = current;
                queue.Enqueue(t.To);
            }
        }

        Assert.True(previous.ContainsKey(state), $"{kind} {state} is unreachable from the creation");
        var path = new List<string>();
        for (string? s = state; s is not null; s = previous[s])
        {
            path.Insert(0, s);
        }

        return path;
    }

    /// <summary>A new entity brought to <paramref name="state"/> through allowed transitions.</summary>
    private static string EntityIn(OrchestrationDatabase db, EntityKind kind, string state)
    {
        var id = db.New(kind);
        var path = PathTo(kind, state);
        for (var i = 1; i < path.Count; i++)
        {
            db.Apply(new StateChange(kind, id, path[i - 1], path[i], "test_setup", "system"));
        }

        Assert.Equal(state, db.State(kind, id));
        return id;
    }

    [Fact]
    public void CA_023_1_the_code_and_the_database_hold_the_same_state_machine()
    {
        using var db = new OrchestrationDatabase();
        using var command = db.Connection.CreateCommand();
        command.CommandText = "SELECT entity_kind, from_state, to_state FROM state_machine;";
        var stored = new HashSet<(string, string, string)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                stored.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var code = StateMachine.Transitions.Select(t => (StateMachine.StorageName(t.Kind), t.From, t.To)).ToHashSet();
        Assert.Equal(StateMachine.Transitions.Count, code.Count);
        Assert.Equal(stored.Order(), code.Order());
        foreach (var t in StateMachine.Transitions)
        {
            Assert.Contains(t.From, StateMachine.States(t.Kind));
            Assert.Contains(t.To, StateMachine.States(t.Kind));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void CA_023_1_every_published_transition_is_accepted(EntityKind kind)
    {
        using var db = new OrchestrationDatabase();
        foreach (var t in StateMachine.Transitions.Where(t => t.Kind == kind))
        {
            var id = EntityIn(db, kind, t.From);
            var before = (long)db.Scalar($"SELECT version FROM {OrchestrationDatabase.Table(kind)} WHERE id = '{id}'")!;

            var version = db.Apply(new StateChange(kind, id, t.From, t.To, "under_test", "system"));

            Assert.Equal(t.To, db.State(kind, id));
            Assert.Equal(before + 1, version);
        }

        Assert.Empty(db.Logger.Entries);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void CA_023_1_every_other_transition_is_refused_and_logged_as_an_internal_error(EntityKind kind)
    {
        using var db = new OrchestrationDatabase();
        var states = StateMachine.States(kind);
        var refused = 0;
        foreach (var from in states)
        {
            foreach (var to in states.Where(to => to != from && !StateMachine.IsAllowed(kind, from, to)))
            {
                var id = EntityIn(db, kind, from);
                var history = db.Count("SELECT count(*) FROM state_transitions");
                db.Logger.Entries.Clear();

                using (var tx = db.Connection.BeginTransaction())
                {
                    var e = Assert.Throws<StateTransitionRefusedException>(() =>
                        db.Transitions.Apply(tx, new StateChange(kind, id, from, to, "under_test", "system")));
                    Assert.Equal((kind, id, from, to), (e.Kind, e.EntityId, e.From, e.To));
                    Assert.Equal("internal", StateTransitionRefusedException.FailureCategory);
                }

                var entry = Assert.Single(db.Logger.Entries);
                Assert.Equal(LogLevel.Error, entry.Level);
                Assert.Equal("StateTransitionRefused", entry.Event.Name);
                Assert.Contains(id, entry.Message, StringComparison.Ordinal);
                Assert.Equal(from, db.State(kind, id));
                Assert.Equal(history, db.Count("SELECT count(*) FROM state_transitions"));

                // The database refuses the same change when the code is bypassed (Data model, D5).
                var number = kind == EntityKind.Attempt && to == "refused" ? ", number = NULL" : string.Empty;
                var direct = Assert.Throws<SqliteException>(() =>
                    db.Execute($"UPDATE {OrchestrationDatabase.Table(kind)} SET state = '{to}'{number} WHERE id = '{id}'"));
                Assert.Contains("(CA-023.1)", direct.Message, StringComparison.Ordinal);
                Assert.Equal(from, db.State(kind, id));
                refused++;
            }
        }

        Assert.True(refused > 0);
    }

    [Fact]
    public void CA_023_1_a_state_outside_the_machine_is_refused()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();

        Assert.Throws<StateTransitionRefusedException>(() => db.Apply(new StateChange(EntityKind.Run, run, "queued", "paused", "under_test", "system")));
        Assert.Throws<StateTransitionRefusedException>(() => db.Apply(new StateChange(EntityKind.Run, run, "queued", "queued", "under_test", "system")));
        Assert.Equal("queued", db.State(EntityKind.Run, run));
        Assert.Equal(2, db.Logger.Entries.Count);
    }

    [Fact]
    public void CA_023_1_the_database_triggers_back_the_code_up()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();
        // Simulates a copy of the machine in the code that drifted from the published table.
        db.Execute("DELETE FROM state_machine WHERE entity_kind = 'run' AND from_state = 'queued' AND to_state = 'expired';");

        var e = Assert.Throws<StateTransitionRefusedException>(() =>
            db.Apply(new StateChange(EntityKind.Run, run, "queued", "expired", "queue_deadline", "system")));

        Assert.IsType<SqliteException>(e.InnerException);
        Assert.Equal("queued", db.State(EntityKind.Run, run));
        var entry = Assert.Single(db.Logger.Entries);
        Assert.Same(e.InnerException, entry.Exception);
    }

    [Fact]
    public void CA_023_1_a_creation_in_a_state_that_is_not_initial_is_refused()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();
        db.Apply(new StateChange(EntityKind.Run, run, "queued", "running", "dispatch", "system"));

        using var tx = db.Connection.BeginTransaction();
        var e = Assert.Throws<StateTransitionRefusedException>(() => db.Transitions.RecordCreation(tx, EntityKind.Run, run, "created", "tester"));

        Assert.Null(e.From);
        Assert.Equal("running", e.To);
        Assert.Single(db.Logger.Entries);
        Assert.Throws<InvalidOperationException>(() => db.Transitions.RecordCreation(tx, EntityKind.Run, "run-missing", "created", "tester"));
    }

    [Fact]
    public void CA_023_2_every_transition_is_in_the_history_with_previous_state_new_state_and_time()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();
        var step = db.NewStepRun(run);
        db.Clock.Now = OrchestrationDatabase.Start.AddSeconds(1);
        db.Apply(new StateChange(EntityKind.Run, run, "queued", "running", "dispatch", "system"));
        db.Apply(new StateChange(EntityKind.StepRun, step, "pending", "running", "dispatch", "system"));
        var attempt = db.NewAttempt(step);
        db.Clock.Now = OrchestrationDatabase.Start.AddSeconds(2.5);
        db.Apply(new StateChange(EntityKind.Attempt, attempt, "dispatched", "running", "agent_started", "system"));
        db.Apply(new StateChange(EntityKind.Attempt, attempt, "running", "succeeded", "completed", "system"));
        db.Apply(new StateChange(EntityKind.StepRun, step, "running", "succeeded", "completed", "system"));
        db.Apply(new StateChange(EntityKind.Run, run, "running", "succeeded", "completed", "system"));

        var other = db.NewRun();
        db.Apply(new StateChange(EntityKind.Run, other, "queued", "cancelled", "cancel_requested", "user:alice.example"));

        var history = StateTransitions.History(db.Connection, run);
        Assert.Equal(
            [
                (EntityKind.Run, run, null, "queued", "created", 1L),
                (EntityKind.StepRun, step, null, "pending", "created", 1L),
                (EntityKind.Run, run, "queued", "running", "dispatch", 2L),
                (EntityKind.StepRun, step, "pending", "running", "dispatch", 2L),
                (EntityKind.Attempt, attempt, null, "dispatched", "dispatch", 1L),
                (EntityKind.Attempt, attempt, "dispatched", "running", "agent_started", 2L),
                (EntityKind.Attempt, attempt, "running", "succeeded", "completed", 3L),
                (EntityKind.StepRun, step, "running", "succeeded", "completed", 3L),
                (EntityKind.Run, run, "running", "succeeded", "completed", 3L),
            ],
            history.Select(h => (h.Kind, h.EntityId, h.From, h.To, h.Cause, h.ResourceVersion)).ToList());
        Assert.Equal(OrchestrationDatabase.Start, history[0].At);
        Assert.Equal(OrchestrationDatabase.Start.AddSeconds(1), history[2].At);
        Assert.Equal(OrchestrationDatabase.Start.AddSeconds(2.5), history[^1].At);
        Assert.True(history.Zip(history.Skip(1)).All(p => p.First.Id < p.Second.Id));
        Assert.Equal("tester", history[0].Actor);
        Assert.All(history.Skip(1), h => Assert.Equal("system", h.Actor));

        var cancelled = Assert.Single(StateTransitions.History(db.Connection, other), h => h.From is not null);
        Assert.Equal("user:alice.example", cancelled.Actor);
        Assert.Equal(3, db.Count($"SELECT version FROM runs WHERE id = '{run}'"));
    }

    [Fact]
    public void CA_023_2_the_change_and_its_history_row_commit_or_roll_back_together()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();
        var rows = db.Count("SELECT count(*) FROM state_transitions");

        using (var tx = db.Connection.BeginTransaction())
        {
            db.Transitions.Apply(tx, new StateChange(EntityKind.Run, run, "queued", "running", "dispatch", "system"));
            tx.Rollback();
        }

        Assert.Equal("queued", db.State(EntityKind.Run, run));
        Assert.Equal(rows, db.Count("SELECT count(*) FROM state_transitions"));
        Assert.Equal(1, db.Count($"SELECT version FROM runs WHERE id = '{run}'"));
    }

    [Fact]
    public void RF_023_a_stale_state_is_a_conflict_not_an_internal_error()
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();
        db.Apply(new StateChange(EntityKind.Run, run, "queued", "cancelled", "cancel_requested", "system"));

        var stale = Assert.Throws<StateConflictException>(() =>
            db.Apply(new StateChange(EntityKind.Run, run, "queued", "running", "dispatch", "system")));
        Assert.Equal(("queued", "cancelled"), (stale.Expected, stale.Actual));

        var missing = Assert.Throws<StateConflictException>(() =>
            db.Apply(new StateChange(EntityKind.StepRun, "step-missing", "pending", "running", "dispatch", "system")));
        Assert.Null(missing.Actual);
        Assert.Empty(db.Logger.Entries);
        Assert.Equal("cancelled", db.State(EntityKind.Run, run));
    }

    [Fact]
    public void RF_023_a_refused_dispatch_gives_the_try_back()
    {
        using var db = new OrchestrationDatabase();
        var attempt = db.NewAttempt();

        db.Apply(new StateChange(EntityKind.Attempt, attempt, "dispatched", "refused", "dispatch_refused", "system"));

        Assert.Equal(1, db.Count($"SELECT count(*) FROM attempts WHERE id = '{attempt}' AND number IS NULL"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Dispatch")]
    [InlineData("1dispatch")]
    [InlineData("lease-lost")]
    [InlineData("a_cause_code_that_is_far_too_long_to_be_a_stable_code_of_the_history")]
    public void RF_023_the_cause_is_a_stable_code(string cause)
    {
        using var db = new OrchestrationDatabase();
        var run = db.NewRun();

        using var tx = db.Connection.BeginTransaction();
        Assert.ThrowsAny<ArgumentException>(() => db.Transitions.Apply(tx, new StateChange(EntityKind.Run, run, "queued", "running", cause, "system")));
        Assert.ThrowsAny<ArgumentException>(() => db.Transitions.RecordCreation(tx, EntityKind.Run, run, cause, "system"));
    }
}
