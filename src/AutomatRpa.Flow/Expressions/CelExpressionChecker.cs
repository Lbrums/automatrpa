using System.Globalization;
using System.Text.RegularExpressions;
using AutomatRpa.Flow.Types;
using Cel;
using Cel.Checker;
using Cel.Extension;
using CelType = Google.Api.Expr.V1Alpha1.Type;
using Decl = Google.Api.Expr.V1Alpha1.Decl;

namespace AutomatRpa.Flow.Expressions;

/// <summary><see cref="IExpressionChecker"/> over Cel.NET (ADR-005): the CEL standard library, the strings
/// extension, the platform's <c>decimal</c> type and the <c>calendar.*</c> functions (RF-022). There is no clock and no random function, and the context
/// holds no secret. Context names are declared qualified (<c>params.limit</c>), so CEL checks every field and its
/// type. The library's messages are reduced to an <see cref="ExpressionProblem"/> and the names it quotes.</summary>
/// <remarks>Cel.NET 2.3.1 writes syntax errors to the standard error as well (ADR-005, pending library
/// issues). Hosts that show their standard error to people, such as the CLI, redirect it.</remarks>
public sealed partial class CelExpressionChecker : IExpressionChecker
{
    /// <summary>The default longest expression, in characters (ADR-005, limits).</summary>
    public const int DefaultMaxLength = 2000;

    /// <summary>The platform's exact decimal (ADR-005, DEC-89: carried as text, never floating point).</summary>
    internal static readonly CelType DecimalType = Decls.NewAbstractType("decimal", []);

    /// <summary>Whether a date is a business day of a calendar of the run's environment (RF-022):
    /// <c>calendar.is_business_day(name, datetime[, zone])</c>, a bool.</summary>
    internal const string IsBusinessDayFunction = "calendar.is_business_day";

    /// <summary>The first business day after a date: <c>calendar.next_business_day(name, datetime[, zone])</c>, the
    /// datetime of the start of that day in the zone the date was read in (RF-022).</summary>
    internal const string NextBusinessDayFunction = "calendar.next_business_day";

    /// <summary>The last business day before a date: <c>calendar.previous_business_day(name, datetime[, zone])</c>,
    /// as <see cref="NextBusinessDayFunction"/>.</summary>
    internal const string PreviousBusinessDayFunction = "calendar.previous_business_day";

    private static readonly CelType TableType = Decls.NewAbstractType("table", []);
    private static readonly CelType ArtifactType = Decls.NewAbstractType("artifact", []);

    private readonly int maxLength;

    /// <summary>Creates the checker.</summary>
    /// <param name="maxLength">Longest expression accepted.</param>
    public CelExpressionChecker(int maxLength = DefaultMaxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        this.maxLength = maxLength;
    }

    /// <inheritdoc />
    public ExpressionCheck Check(string source, IReadOnlyDictionary<string, FlowType> context)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        if (source.Length > maxLength)
        {
            return new ExpressionCheck([new ExpressionIssue(ExpressionProblem.TooLong, 0, maxLength.ToString(CultureInfo.InvariantCulture))]);
        }

        if (source.Trim().Length == 0)
        {
            return new ExpressionCheck([new ExpressionIssue(ExpressionProblem.Syntax, 0)]);
        }

        Ast? ast;
        try
        {
            var compiled = Environment(context).Compile(source);
            if (compiled.HasIssues())
            {
                return new ExpressionCheck(Distinct([.. compiled.Issues.Errors.Select(e => Issue(source, e.Message, e.Location.Column()))]));
            }

            ast = compiled.Ast;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Cel.NET 2.3.1 throws instead of reporting in some cases, such as the result of an undeclared
            // function passed to an operator (calendar.f(x) && true). The expression is refused, never the
            // validation.
            return new ExpressionCheck([new ExpressionIssue(ExpressionProblem.Other, 0)]);
        }

        return FromCel(ast!.ResultType!);
    }

    /// <summary>The issues without the repeats of an undeclared name: the library reports an undeclared qualified
    /// function (<c>calendar.f(x)</c>) as <c>calendar.f</c> and again as <c>f</c>.</summary>
    private static List<ExpressionIssue> Distinct(List<ExpressionIssue> issues)
    {
        var kept = new List<ExpressionIssue>();
        foreach (var issue in issues)
        {
            if (issue.Problem != ExpressionProblem.Undefined ||
                !kept.Any(k => k.Problem == ExpressionProblem.Undefined && k.Name.EndsWith("." + issue.Name, StringComparison.Ordinal)))
            {
                kept.Add(issue);
            }
        }

        return kept;
    }

    /// <summary>The CEL environment of a context: the standard library, the strings extension, the platform
    /// declarations and the context's names. The evaluator compiles in the same environment, so what the
    /// validator accepts is what runs.</summary>
    internal static Env Environment(IReadOnlyDictionary<string, FlowType> context)
    {
        var declarations = Declarations();
        declarations.AddRange(context.Select(c => Decls.NewVar(c.Key, ToCel(c.Value))));
        return Env.NewEnv(LibraryOptions.Lib(new StringsLib()), EnvOptions.Declarations(declarations));
    }

    /// <summary>The platform declarations: the decimal type and its operations, and the business calendars.</summary>
    private static List<Decl> Declarations()
    {
        var list = new List<Decl>
        {
            Decls.NewFunction("decimal",
                Decls.NewOverload("decimal_string", [Decls.String], DecimalType),
                Decls.NewOverload("decimal_int", [Decls.Int], DecimalType)),
            Decls.NewFunction("string", Decls.NewOverload("string_decimal", [DecimalType], Decls.String)),
            Decls.NewFunction("-_", Decls.NewOverload("negate_decimal", [DecimalType], DecimalType)),
        };

        // RF-022: the calendar's name is checked when the expression runs, against the calendars of the run's
        // environment, so the validation of the CLI and of publication stays the same (CA-001.3).
        foreach (var (function, result) in new[] { (IsBusinessDayFunction, Decls.Bool), (NextBusinessDayFunction, Decls.Timestamp), (PreviousBusinessDayFunction, Decls.Timestamp) })
        {
            var id = function.Replace('.', '_');
            list.Add(Decls.NewFunction(function,
                Decls.NewOverload($"{id}_string_timestamp", [Decls.String, Decls.Timestamp], result),
                Decls.NewOverload($"{id}_string_timestamp_string", [Decls.String, Decls.Timestamp, Decls.String], result)));
        }

        foreach (var op in new[] { "_+_", "_-_", "_*_", "_/_" })
        {
            list.Add(Decls.NewFunction(op, Decls.NewOverload($"{op}_decimal", [DecimalType, DecimalType], DecimalType)));
        }

        foreach (var op in new[] { "_<_", "_>_", "_<=_", "_>=_" })
        {
            list.Add(Decls.NewFunction(op, Decls.NewOverload($"{op}_decimal", [DecimalType, DecimalType], Decls.Bool)));
        }

        return list;
    }

    private static CelType ToCel(FlowType type) => type.Kind switch
    {
        "string" => Decls.String,
        "int" => Decls.Int,
        "bool" => Decls.Bool,
        "datetime" => Decls.Timestamp,
        "decimal" => DecimalType,
        "object" => Decls.NewMapType(Decls.String, Decls.Dyn),
        "table" => TableType,
        "artifact" => ArtifactType,
        "list" => Decls.NewListType(type.Item is null ? Decls.Dyn : ToCel(type.Item)),
        // FlowType.Dynamic, and any kind the checker does not know: checked at run time.
        _ => Decls.Dyn,
    };

    private static ExpressionCheck FromCel(CelType type)
    {
        var (kind, flow, description) = Describe(type);
        return new ExpressionCheck([], kind, flow, description);
    }

    private static (ResultKind Kind, FlowType? Type, string Description) Describe(CelType type)
    {
        switch (type.TypeKindCase)
        {
            case CelType.TypeKindOneofCase.Primitive:
                return type.Primitive switch
                {
                    CelType.Types.PrimitiveType.Int64 => (ResultKind.Known, FlowType.IntType, "int"),
                    CelType.Types.PrimitiveType.String => (ResultKind.Known, FlowType.StringType, "string"),
                    CelType.Types.PrimitiveType.Bool => (ResultKind.Known, FlowType.BoolType, "bool"),
                    CelType.Types.PrimitiveType.Double => (ResultKind.Unsupported, null, "double"),
                    CelType.Types.PrimitiveType.Uint64 => (ResultKind.Unsupported, null, "uint"),
                    CelType.Types.PrimitiveType.Bytes => (ResultKind.Unsupported, null, "bytes"),
                    _ => (ResultKind.Unsupported, null, type.Primitive.ToString().ToLowerInvariant()),
                };
            case CelType.TypeKindOneofCase.WellKnown:
                return type.WellKnown == CelType.Types.WellKnownType.Timestamp
                    ? (ResultKind.Known, FlowType.DateTimeType, "datetime")
                    : (ResultKind.Unsupported, null, type.WellKnown == CelType.Types.WellKnownType.Duration ? "duration" : "any");
            case CelType.TypeKindOneofCase.AbstractType:
                return FlowType.Parse(type.AbstractType.Name) is { } named
                    ? (ResultKind.Known, named, named.ToString())
                    : (ResultKind.Unsupported, null, type.AbstractType.Name);
            case CelType.TypeKindOneofCase.ListType:
                var (itemKind, item, itemText) = Describe(type.ListType.ElemType);
                return itemKind switch
                {
                    ResultKind.Known when !item!.IsList => (ResultKind.Known, FlowType.ListOf(item), $"list<{itemText}>"),
                    ResultKind.Dynamic => (ResultKind.Known, FlowType.AnyList, "list<dyn>"),
                    _ => (ResultKind.Unsupported, null, $"list<{itemText}>"),
                };
            case CelType.TypeKindOneofCase.MapType:
                return type.MapType.KeyType.TypeKindCase == CelType.TypeKindOneofCase.Primitive &&
                    type.MapType.KeyType.Primitive == CelType.Types.PrimitiveType.String
                    ? (ResultKind.Known, FlowType.ObjectType, "object")
                    : (ResultKind.Unsupported, null, "map");
            case CelType.TypeKindOneofCase.Null:
                return (ResultKind.Unsupported, null, "null");
            default:
                return (ResultKind.Dynamic, null, "dyn");
        }
    }

    /// <summary>Reduces a library message to a problem and the names it quotes.</summary>
    private static ExpressionIssue Issue(string source, string message, int column)
    {
        var offset = Math.Clamp(column, 0, source.Length);
        if (Undeclared().Match(message) is { Success: true } undeclared)
        {
            // The library names only the first segment; the platform reports the name as written (a function
            // call such as now() is reported by its name).
            var quoted = undeclared.Groups[1].Value;
            var written = QualifiedName().Match(source, offset);
            return new ExpressionIssue(ExpressionProblem.Undefined, offset,
                written.Success && written.Value.StartsWith(quoted, StringComparison.Ordinal) ? written.Value : quoted);
        }

        if (UndefinedField().Match(message) is { Success: true } field)
        {
            return new ExpressionIssue(ExpressionProblem.Undefined, offset, field.Groups[1].Value);
        }

        if (NoOverload().Match(message) is { Success: true } overload)
        {
            return new ExpressionIssue(ExpressionProblem.NoOverload, offset, Operator(overload.Groups[1].Value), TypeNames(overload.Groups[2].Value));
        }

        return message.StartsWith("Syntax error", StringComparison.Ordinal) || message.Contains("mismatched input", StringComparison.Ordinal) ||
            message.Contains("extraneous input", StringComparison.Ordinal) || message.Contains("token recognition", StringComparison.Ordinal)
            ? new ExpressionIssue(ExpressionProblem.Syntax, offset)
            : new ExpressionIssue(ExpressionProblem.Other, offset);
    }

    /// <summary>CEL operator function names, as people write them: <c>_+_</c> is <c>+</c>.</summary>
    private static string Operator(string function) => function switch
    {
        "_[_]" => "[]",
        "_?_:_" => "?:",
        _ when function.StartsWith('_') || function.EndsWith('_') => function.Trim('_'),
        _ => function,
    };

    /// <summary>The argument types in the platform's names (the abstract types print as protobuf JSON).</summary>
    private static string TypeNames(string types)
    {
        var text = AbstractTypeJson().Replace(types, "$1");
        return text.Replace("google.protobuf.Timestamp", "datetime", StringComparison.Ordinal).Replace("timestamp", "datetime", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"undeclared reference to '([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex Undeclared();

    [GeneratedRegex(@"undefined field '([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex UndefinedField();

    [GeneratedRegex(@"found no matching overload for '([^']*)' applied to '\((.*)\)'", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex NoOverload();

    [GeneratedRegex(@"\{ ""abstractType"": \{ ""name"": ""(\w+)"" \} \}", RegexOptions.CultureInvariant)]
    private static partial Regex AbstractTypeJson();

    [GeneratedRegex(@"\G[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedName();
}
