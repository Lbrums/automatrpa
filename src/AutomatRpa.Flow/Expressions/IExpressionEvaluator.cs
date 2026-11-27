using System.Text.Json.Nodes;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Expressions;

/// <summary>A value of the evaluation context: its flow type and its value in the value encoding (DEC-89).</summary>
public sealed record TypedValue(FlowType Type, JsonNode? Value);

/// <summary>Why an evaluation produced no value. Each one fails the step as permanent, with a message that names
/// the limit when one was reached (ADR-005, limits; CA-001.5). The platform writes the messages (RNF-017).</summary>
public enum EvaluationProblem
{
    /// <summary>The expression no longer compiles against the context (a validator gap): never expected.</summary>
    Invalid,

    /// <summary>The evaluation spent more than the cost limit.</summary>
    CostLimit,

    /// <summary>The result's encoding is larger than the size limit.</summary>
    ResultTooLarge,

    /// <summary>A run-time error: division by zero, a missing key, an overflow, a bad conversion.</summary>
    Error,

    /// <summary>The result has no flow type (a double, a duration, bytes, a map with non-text keys).</summary>
    UnsupportedResult,

    /// <summary>The result has a flow type, but not the one expected.</summary>
    WrongType,
}

/// <summary>The outcome of an evaluation: a value in the value encoding, or the problem.</summary>
/// <param name="Value">The value, when <see cref="Problem"/> is null. A JSON null is a valid value only where a
/// type allows it.</param>
/// <param name="Problem">Why there is no value.</param>
/// <param name="Expression">The source of the expression that failed, for the message.</param>
public sealed record Evaluation(JsonNode? Value, EvaluationProblem? Problem = null, string Expression = "")
{
    /// <summary>Whether a value was produced.</summary>
    public bool Succeeded => Problem is null;
}

/// <summary>The evaluation side of the expressions module (ADR-005): runs an expression, or resolves a value with
/// <c>${{ }}</c> markers, against typed context values. No clock, no randomness, no secrets in the context; the
/// cost of each evaluation is limited. The CEL library stays behind this interface.</summary>
public interface IExpressionEvaluator
{
    /// <summary>Evaluates one expression. When <paramref name="expected"/> is given, the result must be a valid
    /// value of that type in the value encoding.</summary>
    Evaluation Evaluate(string source, IReadOnlyDictionary<string, TypedValue> context, FlowType? expected = null);

    /// <summary>Resolves a value as the flow writes it: a value that is exactly one <c>${{ }}</c> has the
    /// expression's value; other text has each expression's scalar result written into it; a value without a
    /// marker stays as it is, with <c>$${{</c> turned into <c>${{</c>. Objects and lists are resolved member by
    /// member.</summary>
    Evaluation Resolve(JsonNode? value, IReadOnlyDictionary<string, TypedValue> context, FlowType? expected = null);

    /// <summary>An evaluator with the same limits whose <c>calendar.*</c> functions (RF-022) ask
    /// <paramref name="calendars"/>. Without calendars, every <c>calendar.*</c> call is a run-time error
    /// (<see cref="EvaluationProblem.Error"/>), as is a call that names a calendar the environment does not have.</summary>
    IExpressionEvaluator WithCalendars(IExpressionCalendars calendars);
}
