namespace Automatos.Poc.Common;

public static class Clock
{
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

// Run states from RF-023. The specification names them only in Portuguese
// (Enfileirada, Em execucao, Concluida, Falhou, Cancelada, Expirada); these
// English names are PROVISIONAL for the PoC (see FINDINGS.md).
public static class RunStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    public static bool IsFinal(string s) => s is Succeeded or Failed or Cancelled or Expired;
}

// Step run states from RF-023 (English names given by the specification).
public static class StepStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string WaitingRetry = "waiting_retry";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string Cancelled = "cancelled";

    public static bool IsFinal(string s) => s is Succeeded or Failed or Skipped or Cancelled;
}

// Attempt status. "interrupted" and "timeout" are failure categories of an
// attempt (RF-003), not step states.
public static class AttemptStatus
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    // ADR-007 rule 9: never started by the agent; not counted as an attempt.
    public const string Refused = "refused";
}

public static class FailureCategory
{
    public const string Transient = "transient";
    public const string Timeout = "timeout";
    public const string Permanent = "permanent";
    public const string Interrupted = "interrupted";
    public const string Internal = "internal";
}

public static class Priority
{
    public const int Low = 0;
    public const int Normal = 1;
    public const int High = 2;
}

public static class ProtocolVersions
{
    public const uint AgentCore = 1;
    public const int AgentStep = 1;
}
