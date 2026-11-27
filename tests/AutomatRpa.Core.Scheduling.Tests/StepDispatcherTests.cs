using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Scheduling.Dispatch;
using AutomatRpa.Protocol.Agent.V1;
using DispatchMessage = AutomatRpa.Protocol.Agent.V1.Dispatch;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>Choosing the agent of a ready step (RF-008, ADR-007 rule 6, DEC-12) and the scheduling loop.</summary>
public sealed class StepDispatcherTests
{
    /// <summary>An engine that offers fixed steps for one run.</summary>
    private sealed class FakeEngine(params ReadyStep[] ready) : IRunEngine
    {
        public int Advanced { get; private set; }

        public IReadOnlyList<ReadyStep> Advance(string runId)
        {
            Advanced++;
            return ready;
        }

        public IReadOnlyList<string> RunningRuns() => ["run"];

        public List<StepCancellation> Stopping { get; } = [];

        public IReadOnlyList<StepCancellation> Cancellations(string runId) => Stopping;

        public List<(string StepRun, string Category, string Cause, IReadOnlyDictionary<string, string> Details)> Failed { get; } = [];

        public bool FailBeforeDispatch(string runId, string stepRunId, string category, string cause, IReadOnlyDictionary<string, string> details)
        {
            Failed.Add((stepRunId, category, cause, details));
            return true;
        }
    }

    /// <summary>A vault that releases fixed values, or refuses.</summary>
    private sealed class FakeSecrets(SecretRefusal? refusal = null) : ISecretDelivery
    {
        public List<SecretDeliveryRequest> Requests { get; } = [];

        public List<byte[]> Released { get; } = [];

        public SecretDeliveryResult Deliver(SecretDeliveryRequest request)
        {
            Requests.Add(request);
            if (refusal is not null)
            {
                return new SecretDeliveryResult([], refusal);
            }

            var released = request.Credentials.Select(c => new DeliveredCredential(c.Name, "token", """{"token":"fake-token-value"}"""u8.ToArray())).ToList();
            Released.AddRange(released.Select(c => c.Value));
            return new SecretDeliveryResult(released, null);
        }
    }

    private sealed class Sent
    {
        public List<(string Agent, string StepRun, DispatchMessage Message)> Messages { get; } = [];

        public bool Succeeds { get; set; } = true;

        public Task<bool> Send(string agent, string stepRun, DispatchMessage message)
        {
            Messages.Add((agent, stepRun, message));
            return Task.FromResult(Succeeds);
        }
    }

    private static ReadyStep Step(SessionDatabase db, string environment = "env-dev", params string[] capabilities) =>
        new("run", environment, db.NewStepRun(), "http.request", "2.0.0", SessionDatabase.NotIdempotent, """{"url":"https://example.test"}""", 30000,
            capabilities, "1");

    private static ReadyStep WithCredential(ReadyStep step) =>
        step with { FlowId = "flow-1", StepId = "call", Credentials = [new CredentialRequest("auth", "erp-api", ["token"])] };

    [Fact]
    public async Task CA_004_7_the_dispatch_carries_the_credentials_the_vault_released_and_their_buffers_are_zeroed()
    {
        using var db = new SessionDatabase();
        db.Connect();
        var step = WithCredential(Step(db));
        var sent = new Sent();
        var secrets = new FakeSecrets();

        await new StepDispatcher(new FakeEngine(step), db.Hub, new FakeStepTypes(), sent.Send, secrets: secrets).DispatchReadyAsync();

        var request = Assert.Single(secrets.Requests);
        Assert.Equal(("run", step.StepRunId, "call", "env-dev", "flow-1"), (request.RunId, request.StepRunId, request.StepId, request.EnvironmentId, request.FlowId));
        Assert.Equal(("auth", "erp-api"), (request.Credentials[0].Name, request.Credentials[0].SecretName));
        var credential = Assert.Single(Assert.Single(sent.Messages).Message.Credentials);
        Assert.Equal(("auth", "token", """{"token":"fake-token-value"}"""), (credential.Name, credential.Kind, credential.ValueJson.ToStringUtf8()));
        Assert.All(secrets.Released, value => Assert.All(value, b => Assert.Equal(0, b)));
    }

    [Fact]
    public async Task CA_011_3_a_refused_secret_fails_the_step_before_any_attempt()
    {
        using var db = new SessionDatabase();
        db.Connect();
        var step = WithCredential(Step(db));
        var engine = new FakeEngine(step);
        var sent = new Sent();

        var dispatched = await new StepDispatcher(engine, db.Hub, new FakeStepTypes(), sent.Send,
            secrets: new FakeSecrets(new SecretRefusal("permanent", "secret_not_authorized", "auth"))).DispatchReadyAsync();

        Assert.Empty(dispatched);
        Assert.Empty(sent.Messages);
        var failed = Assert.Single(engine.Failed);
        Assert.Equal((step.StepRunId, "permanent", "secret_not_authorized", "auth"), (failed.StepRun, failed.Category, failed.Cause, failed.Details["credential"]));
    }

    [Fact]
    public async Task RF_011_without_a_vault_a_step_that_needs_a_credential_fails_as_internal()
    {
        using var db = new SessionDatabase();
        db.Connect();
        var engine = new FakeEngine(WithCredential(Step(db)));
        var sent = new Sent();

        await new StepDispatcher(engine, db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync();

        Assert.Empty(sent.Messages);
        Assert.Equal(("internal", "vault_unavailable"), (Assert.Single(engine.Failed).Category, engine.Failed[0].Cause));
    }

    [Fact]
    public async Task RF_011_no_secret_is_released_while_no_agent_can_take_the_step()
    {
        using var db = new SessionDatabase();
        var secrets = new FakeSecrets();

        await new StepDispatcher(new FakeEngine(WithCredential(Step(db))), db.Hub, new FakeStepTypes(), new Sent().Send, secrets: secrets).DispatchReadyAsync();

        Assert.Empty(secrets.Requests);
    }

    [Fact]
    public async Task RF_008_a_ready_step_goes_to_an_agent_of_its_environment_with_its_capabilities_and_inputs()
    {
        using var db = new SessionDatabase();
        db.Connect();
        var step = Step(db, capabilities: "python-3.12");
        var sent = new Sent();

        var dispatched = await new StepDispatcher(new FakeEngine(step), db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync();

        Assert.Equal([step.StepRunId], dispatched);
        var (agent, stepRun, message) = Assert.Single(sent.Messages);
        Assert.Equal(("agent-a", step.StepRunId), (agent, stepRun));
        Assert.Equal(("http.request", "2.0.0", "1", step.InputsJson, 30000u), (message.StepType.Name, message.StepType.Version, message.ContractVersion, message.InputsJson, message.TimeoutMs));
        Assert.Equal((30000u, 10000u, false), (message.HeartbeatTimeoutMs, message.CancelGraceMs, message.Idempotent));
        Assert.Equal(["python-3.12"], message.RequiredCapabilities);
        Assert.Empty(message.Credentials);
    }

    [Theory]
    [InlineData("env-other", "")]
    [InlineData("env-dev", "browser")]
    public async Task RF_008_a_step_no_agent_can_take_stays_pending(string environment, string capability)
    {
        using var db = new SessionDatabase();
        db.Connect();
        var sent = new Sent();
        var step = capability.Length == 0 ? Step(db, environment) : Step(db, environment, capability);

        Assert.Empty(await new StepDispatcher(new FakeEngine(step), db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync());
        Assert.Empty(sent.Messages);
    }

    [Fact]
    public async Task RF_008_steps_go_to_the_least_busy_agent_and_never_beyond_its_slots()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        db.Running(a);
        db.Connect("fp-agent-b");
        var steps = Enumerable.Range(0, 5).Select(_ => Step(db)).ToArray();
        var sent = new Sent();

        await new StepDispatcher(new FakeEngine(steps), db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync();

        // a runs 1 of 2, b 0 of 2: b, then a and b by name, then a or b full: 3 sent, 2 wait.
        Assert.Equal(["agent-b", "agent-a", "agent-b"], sent.Messages.Select(m => m.Agent));
    }

    [Fact]
    public async Task CA_012_5_a_draining_agent_gets_no_new_step_and_finishes_the_ones_it_runs()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var running = db.Running(a);
        db.Connect("fp-agent-b");
        var admin = new AuditActor("os_user", "S-1-5-21-0-0-0-500", "FAKE\\admin", "cli");
        var agents = new AgentCredentials(db.Connection, new AuditTrail(db.Connection, db.Clock), db.Clock);
        var sent = new Sent();

        Assert.True(agents.SetDraining("agent-a", draining: true, admin));
        await new StepDispatcher(new FakeEngine(Step(db), Step(db), Step(db)), db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync();

        // Only b gets the new steps, up to its two slots; a keeps its session and its attempt, and its result counts.
        Assert.Equal(["agent-b", "agent-b"], sent.Messages.Select(m => m.Agent));
        Assert.True(a.IsOpen);
        Assert.Equal(AckStatus.Accepted, Assert.Single(db.Hub.Receive(a, SessionDatabase.Result("result-drain", running))).ResultAck.Status);
        Assert.Equal(1L, db.Scalar("SELECT draining FROM agents WHERE id = 'agent-a';"));

        Assert.True(agents.SetDraining("agent-a", draining: false, admin));
        var again = new Sent();
        await new StepDispatcher(new FakeEngine(Step(db)), db.Hub, new FakeStepTypes(), again.Send).DispatchReadyAsync();
        Assert.Equal(["agent-a"], again.Messages.Select(m => m.Agent));
        Assert.False(agents.SetDraining("no-such-agent", draining: true, admin));
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM audit_events WHERE target_id = 'agent-a' AND action IN ('agent.drain', 'agent.undrain') AND actor_label = 'FAKE\\admin';"));
    }

    [Fact]
    public async Task ADR_007_a_dispatch_that_could_not_be_sent_takes_no_slot()
    {
        using var db = new SessionDatabase();
        db.Connect();
        var sent = new Sent { Succeeds = false };

        var dispatched = await new StepDispatcher(new FakeEngine(Step(db), Step(db), Step(db)), db.Hub, new FakeStepTypes(), sent.Send).DispatchReadyAsync();

        Assert.Empty(dispatched);
        Assert.Equal(3, sent.Messages.Count);
    }

    [Fact]
    public async Task RF_009_the_loop_goes_on_after_a_pass_that_fails()
    {
        using var queueDb = new QueueDatabase();
        using var db = new SessionDatabase();
        var engine = new FakeEngine();
        var failures = new List<Exception>();
        var passes = 0;
        var loop = new SchedulingLoop(new RunDispatcher(queueDb.Queue(), new DispatchLimits(1)), new StepDispatcher(engine, db.Hub, new FakeStepTypes(), new Sent().Send),
            () => ++passes == 1 ? throw new InvalidOperationException("fake failure") : Task.CompletedTask, failures.Add);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = loop.RunAsync(TimeSpan.FromMilliseconds(20), stop.Token);
        while (passes < 3)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal("fake failure", Assert.Single(failures).Message);
        Assert.True(engine.Advanced >= 3);
    }
}
