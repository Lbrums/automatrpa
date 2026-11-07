using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Expressions;

/// <summary>Why an expression was refused. The platform writes the message (RNF-017); no library text is kept.</summary>
public enum ExpressionProblem
{
    /// <summary>Not a well-formed expression.</summary>
    Syntax,

    /// <summary>A name that is not in the context. <see cref="ExpressionIssue.Name"/>: the qualified name as written.</summary>
    Undefined,

    /// <summary>An operator or function used with types it does not accept. <see cref="ExpressionIssue.Name"/>:
    /// the operator or function; <see cref="ExpressionIssue.Types"/>: the argument types.</summary>
    NoOverload,

    /// <summary>Longer than the limit. <see cref="ExpressionIssue.Name"/>: the limit.</summary>
    TooLong,

    /// <summary>A problem of another kind the library reported.</summary>
    Other,
}

/// <summary>One problem of an expression.</summary>
/// <param name="Problem">The kind.</param>
/// <param name="Offset">0-based position in the expression source.</param>
/// <param name="Name">The name, the operator or function, or the limit, depending on the kind.</param>
/// <param name="Types">The argument types of a <see cref="ExpressionProblem.NoOverload"/>.</param>
public sealed record ExpressionIssue(ExpressionProblem Problem, int Offset, string Name = "", string Types = "");

/// <summary>The type an expression produces.</summary>
public enum ResultKind
{
    /// <summary>A flow type, in <see cref="ExpressionCheck.Type"/>.</summary>
    Known,

    /// <summary>Known only at run time (a field of an object, for example).</summary>
    Dynamic,

    /// <summary>A CEL type no flow type holds (a floating-point number, a duration, a map with non-text keys...).
    /// <see cref="ExpressionCheck.Description"/> names it.</summary>
    Unsupported,
}

/// <summary>The result of checking one expression.</summary>
/// <param name="Issues">Problems; empty when the expression is valid.</param>
/// <param name="Kind">What is known of the result type.</param>
/// <param name="Type">The flow type of the result, when <see cref="Kind"/> is <see cref="ResultKind.Known"/>.</param>
/// <param name="Description">The type as the platform writes it in messages.</param>
public sealed record ExpressionCheck(IReadOnlyList<ExpressionIssue> Issues, ResultKind Kind = ResultKind.Dynamic, FlowType? Type = null, string Description = "dyn");

/// <summary>The expressions module of ADR-005: checks an expression against the typed names of its context.
/// The CEL library stays behind this interface (ADR-005, consequences).</summary>
public interface IExpressionChecker
{
    /// <summary>Checks <paramref name="source"/> where the names of <paramref name="context"/> are visible.
    /// Names are qualified: <c>params.limit</c>, <c>steps.fetch.outputs.body</c>, <c>run.started_at</c>.</summary>
    ExpressionCheck Check(string source, IReadOnlyDictionary<string, Types.FlowType> context);
}
