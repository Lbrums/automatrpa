using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Semantics;
using AutomatRpa.Flow.Types;
using Cel;
using Cel.Common.Types;
using Cel.Common.Types.Ref;
using Cel.Common.Types.Traits;
using Cel.Interpreter;
using Cel.Interpreter.Functions;
using NodaTime;
using NodaTime.Text;

namespace AutomatRpa.Flow.Expressions;

/// <summary><see cref="IExpressionEvaluator"/> over Cel.NET (ADR-005), in the environment the checker uses
/// (<see cref="CelExpressionChecker"/>), so what the validator accepts is what runs. Limits (CA-001.5): the cost of
/// each evaluation is counted while it runs, one unit per evaluated node, because the library's static estimate
/// overflows on macros (ADR-005, workarounds); the result's encoding has a size limit. Platform functions are
/// chosen by name, because the library's choice by overload id is inverted (ADR-005, workarounds).</summary>
/// <remarks>Messages of the library are never kept: a problem is reported by its kind (RNF-017, T-09).</remarks>
public sealed class CelExpressionEvaluator : IExpressionEvaluator
{
    /// <summary>The default cost limit of one evaluation, in evaluated nodes (ADR-005 sets that a limit exists;
    /// DEC-92 sets its value).</summary>
    public const long DefaultCostLimit = 100_000;

    /// <summary>The default size limit of a result, in UTF-8 bytes of its encoding: the inline outputs limit of the
    /// protocol (DEC-88), so a resolved input always fits a dispatch.</summary>
    public const int DefaultMaxResultBytes = 1024 * 1024;

    private static readonly LocalDateTimePattern LocalPattern = LocalDateTimePattern.CreateWithInvariantCulture("uuuu'-'MM'-'dd'T'HH':'mm':'ss;FFFFFFFFF");

    private readonly long costLimit;
    private readonly int maxResultBytes;
    private readonly ConcurrentDictionary<string, Ast> compiled;
    private readonly IExpressionCalendars? calendars;

    /// <summary>Creates the evaluator with its limits, without calendars (see <see cref="WithCalendars"/>).</summary>
    public CelExpressionEvaluator(long costLimit = DefaultCostLimit, int maxResultBytes = DefaultMaxResultBytes)
        : this(costLimit, maxResultBytes, new ConcurrentDictionary<string, Ast>(StringComparer.Ordinal), null)
    {
    }

    private CelExpressionEvaluator(long costLimit, int maxResultBytes, ConcurrentDictionary<string, Ast> compiled, IExpressionCalendars? calendars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(costLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResultBytes, 1);
        this.costLimit = costLimit;
        this.maxResultBytes = maxResultBytes;
        this.compiled = compiled;
        this.calendars = calendars;
    }

    /// <inheritdoc />
    /// <remarks>The new evaluator shares the compiled expressions of this one.</remarks>
    public IExpressionEvaluator WithCalendars(IExpressionCalendars calendars)
    {
        ArgumentNullException.ThrowIfNull(calendars);
        return new CelExpressionEvaluator(costLimit, maxResultBytes, compiled, calendars);
    }

    /// <inheritdoc />
    public Evaluation Evaluate(string source, IReadOnlyDictionary<string, TypedValue> context, FlowType? expected = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        var types = context.ToDictionary(c => c.Key, c => c.Value.Type, StringComparer.Ordinal);
        var env = CelExpressionChecker.Environment(types);
        var key = string.Join('\n', types.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}:{t.Value}")) + "\n\n" + source;
        if (!compiled.TryGetValue(key, out var ast))
        {
            var result = env.Compile(source);
            if (result.HasIssues())
            {
                return new Evaluation(null, EvaluationProblem.Invalid, source);
            }

            ast = compiled.GetOrAdd(key, result.Ast!);
        }

        var budget = new Budget(costLimit);
        var program = env.Program(ast,
            ProgramOptions.Functions(PlatformFunctions()),
            ProgramOptions.CustomDecorator(i => i is null or IInterpretableAttribute or IInterpretableConst ? i! : new Counted(i, budget)));
        IVal value;
        try
        {
            value = program.Eval(context.ToDictionary(c => c.Key, c => ToNative(c.Value.Type, c.Value.Value), StringComparer.Ordinal)).Val;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The library raises some run-time errors as exceptions instead of error values, and wraps the
            // exception the cost counter throws.
            for (var e = error; e is not null; e = e.InnerException)
            {
                if (e is CostLimitReachedException)
                {
                    return new Evaluation(null, EvaluationProblem.CostLimit, source);
                }
            }

            return new Evaluation(null, EvaluationProblem.Error, source);
        }

        if (budget.Reached)
        {
            return new Evaluation(null, EvaluationProblem.CostLimit, source);
        }

        if (value is Err || Err.IsError(value))
        {
            return new Evaluation(null, EvaluationProblem.Error, source);
        }

        var json = FromCel(value, out var unsupported);
        if (unsupported)
        {
            return new Evaluation(null, EvaluationProblem.UnsupportedResult, source);
        }

        return Finish(json, expected, source);
    }

    /// <inheritdoc />
    public Evaluation Resolve(JsonNode? value, IReadOnlyDictionary<string, TypedValue> context, FlowType? expected = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (value)
        {
            case JsonValue text when text.TryGetValue<string>(out var s):
                var template = ExpressionTemplate.Parse(s);
                if (template.Expressions.Count == 0)
                {
                    return Finish(JsonValue.Create(template.Literal), expected, string.Empty);
                }

                if (template.IsWholeExpression)
                {
                    return Evaluate(template.Expressions[0].Source, context, expected);
                }

                return Interpolate(s, context, expected);
            case JsonObject members:
                var resolved = new JsonObject();
                foreach (var (name, member) in members)
                {
                    var item = Resolve(member, context, null);
                    if (!item.Succeeded)
                    {
                        return item;
                    }

                    resolved[name] = item.Value;
                }

                return Finish(resolved, expected, string.Empty);
            case JsonArray items:
                var list = new JsonArray();
                foreach (var element in items)
                {
                    var item = Resolve(element, context, expected?.IsList == true ? expected.Item : null);
                    if (!item.Succeeded)
                    {
                        return item;
                    }

                    list.Add(item.Value);
                }

                return Finish(list, expected, string.Empty);
            default:
                return Finish(value?.DeepClone(), expected, string.Empty);
        }
    }

    /// <summary>Text with expressions written into it: each result must be a scalar (ADR-005).</summary>
    private Evaluation Interpolate(string text, IReadOnlyDictionary<string, TypedValue> context, FlowType? expected)
    {
        var builder = new System.Text.StringBuilder();
        var position = 0;
        foreach (var expression in ExpressionTemplate.Parse(text).Expressions)
        {
            var open = text.LastIndexOf("${{", expression.Offset, StringComparison.Ordinal);
            builder.Append(ExpressionTemplate.Parse(text[position..open]).Literal);
            var result = Evaluate(expression.Source, context);
            if (!result.Succeeded)
            {
                return result;
            }

            if (result.Value is not JsonValue scalar)
            {
                return new Evaluation(null, EvaluationProblem.WrongType, expression.Source);
            }

            builder.Append(scalar.TryGetValue<string>(out var s) ? s : scalar.ToJsonString());
            position = text.IndexOf("}}", expression.Offset + expression.Source.Length, StringComparison.Ordinal) + 2;
        }

        builder.Append(ExpressionTemplate.Parse(text[position..]).Literal);
        return Finish(JsonValue.Create(builder.ToString()), expected, string.Empty);
    }

    private Evaluation Finish(JsonNode? value, FlowType? expected, string source)
    {
        if (value is not null && System.Text.Encoding.UTF8.GetByteCount(value.ToJsonString()) > maxResultBytes)
        {
            return new Evaluation(null, EvaluationProblem.ResultTooLarge, source);
        }

        if (expected is not null && !ValueLiterals.Fits(expected, value))
        {
            return new Evaluation(null, EvaluationProblem.WrongType, source);
        }

        return new Evaluation(value);
    }

    /// <summary>The platform functions, by name: <c>decimal(string)</c> and <c>decimal(int)</c>, and the business
    /// calendars of RF-022. Arithmetic and comparison of decimals come from <see cref="DecimalValue"/>;
    /// <c>string(decimal)</c> from its conversion.</summary>
    private Overload[] PlatformFunctions() =>
    [
        Overload.Unary("decimal", value => value switch
        {
            DecimalValue d => d,
            IntT i => new DecimalValue(i.IntValue()),
            StringT s when ValueLiterals.Fits(FlowType.DecimalType, JsonValue.Create((string)s.Value())) &&
                decimal.TryParse((string)s.Value(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                => new DecimalValue(parsed),
            _ => Err.NewErr("not a decimal"),
        }),
        .. Calendar(CelExpressionChecker.IsBusinessDayFunction, (name, day, _) =>
            calendars?.IsBusinessDay(name, day) is { } business ? Cel.Common.Types.Types.BoolOf(business) : null),
        .. Calendar(CelExpressionChecker.NextBusinessDayFunction, (name, day, zone) =>
            calendars?.NextBusinessDay(name, day) is { } next ? StartOfDay(next, zone) : null),
        .. Calendar(CelExpressionChecker.PreviousBusinessDayFunction, (name, day, zone) =>
            calendars?.PreviousBusinessDay(name, day) is { } previous ? StartOfDay(previous, zone) : null),
    ];

    /// <summary>A <c>calendar.*</c> function (RF-022): the library plans a call with two arguments as binary and one
    /// with three as a general function, so both are registered under the name. A null answer is a run-time error
    /// (an unknown calendar, no business day within the search limit).</summary>
    private static Overload[] Calendar(string function, Func<string, DateOnly, DateTimeZone?, IVal?> answer)
    {
        IVal Call(IVal[] args) => CalendarDate(args) is var (name, day, zone) && answer(name, day, zone) is { } value ? value : Err.NewErr("calendar");
        return [Overload.Binary(function, (lhs, rhs) => Call([lhs, rhs])), Overload.Function(function, Call)];
    }

    /// <summary>The arguments of a <c>calendar.*</c> call (RF-022): the calendar's name, a datetime and, optionally,
    /// the IANA zone in which to read its date. Without the zone, the date is read in the datetime's named zone
    /// when it carries one (RFC 9557), otherwise in UTC, as CEL reads the components of a timestamp. Null for
    /// arguments of other types or an unknown zone.</summary>
    private static (string Name, DateOnly Date, DateTimeZone? Zone)? CalendarDate(IVal[] args)
    {
        if (args.Length is < 2 or > 3 || args[0] is not StringT name || args[1] is not TimestampT stamp)
        {
            return null;
        }

        DateTimeZone? zone;
        if (args.Length == 3)
        {
            if (args[2] is not StringT zoneName || DateTimeZoneProviders.Tzdb.GetZoneOrNull((string)zoneName.Value()) is not { } named)
            {
                return null;
            }

            zone = named;
        }
        else
        {
            zone = NamedZones.TryGetValue(stamp, out var carried) ? carried : null;
        }

        var local = ((ZonedDateTime)stamp.Value()).ToInstant().InZone(zone ?? DateTimeZone.Utc).Date;
        return ((string)name.Value(), new DateOnly(local.Year, local.Month, local.Day), zone);
    }

    /// <summary>The first instant of <paramref name="date"/> in <paramref name="zone"/> (UTC when null), as a
    /// datetime that keeps the named zone in its encoding. A day that starts in a daylight-saving gap starts at the
    /// first instant after it.</summary>
    private static TimestampT StartOfDay(DateOnly date, DateTimeZone? zone)
    {
        var start = (zone ?? DateTimeZone.Utc).AtStartOfDay(new LocalDate(date.Year, date.Month, date.Day));
        var native = TimestampT.TimestampOf(start.ToInstant().InUtc());
        if (zone is not null)
        {
            NamedZones.AddOrUpdate(native, zone);
        }

        return native;
    }

    /// <summary>A context value as the library takes it.</summary>
    private static object? ToNative(FlowType type, JsonNode? value)
    {
        if (value is null)
        {
            return NullT.NullValue;
        }

        return type.Kind switch
        {
            "string" => (string)value!,
            "int" => Integer(value.AsValue()),
            "bool" => (bool)value,
            "decimal" => new DecimalValue(decimal.Parse((string)value!, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)),
            // CEL timestamps are instants: components without a zone argument are in UTC (CEL specification).
            // Cel.NET uses the zone of the value instead, so the value goes in UTC (ADR-005, workarounds).
            "datetime" => Zoned((string)value!),
            "list" when value is JsonArray items => items.Select(i => type.Item is null ? Json(i) : ToNative(type.Item, i)).ToList(),
            // FlowType.Dynamic (configuration, subflow outputs), objects, tables and artifacts: untyped JSON.
            _ => Json(value),
        };
    }

    /// <summary>Untyped JSON (an object, a table or artifact reference, a list of unknown items).</summary>
    private static object? Json(JsonNode? node) => node switch
    {
        null => NullT.NullValue,
        JsonObject o => o.ToDictionary(m => m.Key, m => Json(m.Value), StringComparer.Ordinal),
        JsonArray a => a.Select(Json).ToList(),
        JsonValue v when v.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => (bool)v,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => (string)v!,
        JsonValue v when long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) => l,
        JsonValue v => double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
        _ => NullT.NullValue,
    };

    /// <summary>A JSON integer, whatever .NET type the node was built from.</summary>
    private static long Integer(JsonValue value) => long.Parse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    /// <summary>An RFC 3339 instant, in its named zone when the value carries one (RFC 9557, DEC-89).</summary>
    private static ZonedDateTime ParseDateTime(string text)
    {
        var zoneAt = text.IndexOf('[', StringComparison.Ordinal);
        var stamp = zoneAt < 0 ? text : text[..zoneAt];
        var offset = OffsetDateTimePattern.ExtendedIso.Parse(stamp.Replace("Z", "+00:00", StringComparison.Ordinal)).GetValueOrThrow();
        var zone = zoneAt < 0 ? DateTimeZone.ForOffset(offset.Offset) : DateTimeZoneProviders.Tzdb[text[(zoneAt + 1)..^1]];
        return offset.InZone(zone);
    }

    /// <summary>A result in the value encoding; <paramref name="unsupported"/> when it has no flow type.</summary>
    private static JsonNode? FromCel(IVal value, out bool unsupported)
    {
        unsupported = false;
        switch (value)
        {
            case NullT:
                return null;
            case StringT s:
                return JsonValue.Create((string)s.Value());
            case IntT i:
                return JsonValue.Create(i.IntValue());
            case BoolT b:
                return JsonValue.Create(b.BooleanValue());
            case DecimalValue d:
                return JsonValue.Create(DecimalValue.Text(d.Decimal));
            case TimestampT t:
                return JsonValue.Create(NamedZones.TryGetValue(t, out var zone) ? ZonedText(((ZonedDateTime)t.Value()).ToInstant().InZone(zone)) : DateTimeText((ZonedDateTime)t.Value()));
            case ILister list:
                var array = new JsonArray();
                var items = list.Iterator();
                while (items.HasNext() == BoolT.True)
                {
                    array.Add(FromCel(items.Next(), out var bad));
                    if (bad)
                    {
                        unsupported = true;
                        return null;
                    }
                }

                return array;
            case IMapper map:
                var obj = new JsonObject();
                var keys = map.Iterator();
                while (keys.HasNext() == BoolT.True)
                {
                    var key = keys.Next();
                    if (key is not StringT name)
                    {
                        unsupported = true;
                        return null;
                    }

                    obj[(string)name.Value()] = FromCel(map.Get(key), out var bad);
                    if (bad)
                    {
                        unsupported = true;
                        return null;
                    }
                }

                return obj;
            default:
                unsupported = true;
                return null;
        }
    }

    /// <summary>The named zone of each context datetime that carried one (RFC 9557), by the value given to the
    /// library: a value that comes out of an expression unchanged keeps its zone (DEC-92 item 6, RNF-007); a datetime
    /// the expression computes is an instant, written in UTC.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TimestampT, DateTimeZone> NamedZones = [];

    /// <summary>A context datetime as the library takes it, in UTC (see <see cref="ToNative"/>), remembering its
    /// named zone.</summary>
    private static TimestampT Zoned(string text)
    {
        var value = ParseDateTime(text);
        var native = TimestampT.TimestampOf(value.ToInstant().InUtc());
        if (text.EndsWith(']'))
        {
            NamedZones.AddOrUpdate(native, value.Zone);
        }

        return native;
    }

    /// <summary>An instant with its offset in <paramref name="value"/>'s zone and the zone's name (RFC 9557).</summary>
    private static string ZonedText(ZonedDateTime value) =>
        LocalPattern.Format(value.LocalDateTime) + (value.Offset == Offset.Zero ? "Z" : OffsetText.Format(value.Offset)) + "[" + value.Zone.Id + "]";

    private static readonly OffsetPattern OffsetText = OffsetPattern.CreateWithInvariantCulture("+HH:mm");

    /// <summary>An instant in RFC 3339, in UTC: a datetime an expression computes carries no named zone.</summary>
    private static string DateTimeText(ZonedDateTime value) => LocalPattern.Format(value.ToInstant().InUtc().LocalDateTime) + "Z";

    private sealed class Budget(long limit)
    {
        private long spent;

        public bool Reached => spent > limit;

        public void Spend()
        {
            if (++spent > limit)
            {
                throw new CostLimitReachedException();
            }
        }
    }

    private sealed class CostLimitReachedException : Exception;

    /// <summary>Counts each evaluated node against the budget (ADR-005: the cost is counted at run time).</summary>
    private sealed class Counted(IInterpretable inner, Budget budget) : IInterpretable
    {
        public long Id() => inner.Id();

        public IVal Eval(IActivation activation)
        {
            budget.Spend();
            return inner.Eval(activation);
        }
    }
}
