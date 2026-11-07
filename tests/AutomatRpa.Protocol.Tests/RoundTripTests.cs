using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;

namespace AutomatRpa.Protocol.Tests;

/// <summary>Every message of the session survives a binary round trip, and an unknown field from a newer
/// peer is kept rather than rejected (compatible additions inside v1, RNF-011).</summary>
public class RoundTripTests
{
    private static readonly AttemptRef Attempt = new() { AttemptId = "0193a5c0-0000-7000-8000-000000000001", DispatchSeq = 42 };

    public static TheoryData<string> AgentCases => ["hello", "heartbeat", "started", "logs", "result", "refused"];

    public static TheoryData<string> CoreCases => ["welcome", "reject", "dispatch", "cancel", "result_ack", "heartbeat_ack", "log_ack"];

    private static AgentMessage Agent(string kind) => kind switch
    {
        "hello" => new() { Hello = new() { ProtocolVersion = 1, AgentVersion = "0.1.0", IncarnationId = "i-1", Slots = 4, Capabilities = { "python-3.12" }, InFlight = { Attempt }, LastDispatchSeq = 41 } },
        "heartbeat" => new() { Heartbeat = new() { InFlight = { Attempt }, SentAtAgentMs = 123, LastDispatchSeq = 42 } },
        "started" => new() { Started = new() { Attempt = Attempt, StartedAtUnixMs = 1_793_800_000_000 } },
        "logs" => new() { Logs = new() { Attempt = Attempt, Lines = { new LogLine { Seq = 1, Level = LogLevel.Info, Source = LogSource.Step, Message = "fake log line" } } } },
        "result" => new() { Result = new() { ResultId = "r-1", Attempt = Attempt, Outcome = Outcome.Failed, FailureCategory = FailureCategory.Transient, Message = "fake failure", LastLogSeq = 1 } },
        _ => new() { Refused = new() { Attempt = Attempt, Reason = RefusalReason.LeaseExpired } },
    };

    private static CoreMessage Core(string kind) => kind switch
    {
        "welcome" => new() { Welcome = new() { SessionId = "s-1", AgentId = "a-1", Environment = "development", HeartbeatIntervalMs = 2000, LeaseMs = 7000, LostAfterMs = 10000, Limits = new() { MaxMessageBytes = 4 << 20 } } },
        "reject" => new() { Reject = new() { Reason = RejectReason.ProtocolVersion, Detail = "fake" } },
        "dispatch" => new() { Dispatch = new() { Attempt = Attempt, RunId = "run-1", StepRunId = "sr-1", AttemptNumber = 1, StepType = new() { Name = "fake.step", Version = "1.0.0", ContentHash = "00" }, InputsJson = "{}", Credentials = { new Credential { Name = "fake", Kind = "generic", ValueJson = ByteString.CopyFromUtf8("{\"value\":\"FAKE-SECRET\"}") } }, TimeoutMs = 60000 } },
        "cancel" => new() { Cancel = new() { Attempt = Attempt, Reason = CancelReason.Requested } },
        "result_ack" => new() { ResultAck = new() { ResultId = "r-1", Status = AckStatus.Duplicate } },
        "heartbeat_ack" => new() { HeartbeatAck = new() { EchoSentAtAgentMs = 123, CoreTimeUnixMs = 1_793_800_000_000 } },
        _ => new() { LogAck = new() { Attempt = Attempt, StoredThroughSeq = 1 } },
    };

    [Theory]
    [MemberData(nameof(AgentCases))]
    public void Agent_messages_round_trip(string kind)
    {
        var original = Agent(kind);
        Assert.Equal(original, AgentMessage.Parser.ParseFrom(original.ToByteArray()));
    }

    [Theory]
    [MemberData(nameof(CoreCases))]
    public void Core_messages_round_trip(string kind)
    {
        var original = Core(kind);
        Assert.Equal(original, CoreMessage.Parser.ParseFrom(original.ToByteArray()));
    }

    [Fact]
    public void RNF_011_unknown_fields_from_a_newer_peer_are_kept()
    {
        var bytes = Agent("heartbeat").ToByteArray().Concat(new byte[] { 0xF8, 0x07, 0x01 }).ToArray(); // field 127, varint 1
        var parsed = AgentMessage.Parser.ParseFrom(bytes);
        Assert.Equal(Agent("heartbeat").Heartbeat, parsed.Heartbeat);
        Assert.Equal(bytes, parsed.ToByteArray());
    }
}
