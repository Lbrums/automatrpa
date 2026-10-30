using System.Collections;
using System.Globalization;
using Cel;
using Cel.Checker;
using Cel.Common.Types;
using Cel.Common.Types.Ref;
using Cel.Common.Types.Traits;
using Cel.Extension;
using Cel.Interpreter;
using Cel.Interpreter.Functions;
using Google.Api.Expr.V1Alpha1;
using CelType = Google.Api.Expr.V1Alpha1.Type;
using CT = Cel.Common.Types.Types;

namespace Poc.Flow;

public sealed record ExpressionError(int Line, int Column, string Message);

public sealed record CompiledExpression(string Source, TypeRef ResultType, IProgram Program, Budget Budget);

/// <summary>Counts evaluation steps of one expression; exceeding the limit stops it (CA-001.5).</summary>
public sealed class Budget
{
    public long Limit;
    public long Used;
}

public sealed class ExpressionLimitExceeded(string message) : Exception(message);

/// <summary>A business calendar (RF-022) as the evaluator sees it.</summary>
public sealed record BusinessCalendar(string Name, string TimeZone, HashSet<DateOnly> Holidays)
{
    static readonly HashSet<DayOfWeek> Weekend = [DayOfWeek.Saturday, DayOfWeek.Sunday];
    public bool IsBusinessDay(DateOnly d) => !Weekend.Contains(d.DayOfWeek) && !Holidays.Contains(d);
}

/// <summary>
/// CEL with the platform extensions of ADR-005: decimal, datetime with named time zones (CEL
/// timestamp functions), business calendars, string functions, and
/// a per-evaluation cost limit. There is no clock and no random function: expressions are
/// deterministic (CA-002.2).
/// </summary>
public sealed class ExpressionHost
{
    public static readonly CelType DecimalType = Decls.NewAbstractType("decimal", new List<CelType>());
    static readonly CelType TableType = Decls.NewAbstractType("table", new List<CelType>());
    static readonly CelType ArtifactType = Decls.NewAbstractType("artifact", new List<CelType>());
    static readonly ITypeProvider BaseProvider = (ITypeProvider)Env.NewEnv().TypeProvider;
    static readonly HashSet<string> CalendarFunctions = ["calendar.is_business_day", "calendar.next_business_day", "calendar.previous_business_day"];

    readonly Limits limits;
    readonly StructProvider structs = new(BaseProvider);
    readonly Func<IReadOnlyDictionary<string, BusinessCalendar>> calendars;

    public ExpressionHost(Limits limits, Func<IReadOnlyDictionary<string, BusinessCalendar>>? calendars = null)
    {
        this.limits = limits;
        this.calendars = calendars ?? (() => new Dictionary<string, BusinessCalendar>());
    }

    // ---- compile (validation) ----

    public (CompiledExpression? Compiled, List<ExpressionError> Errors) Compile(string source, IReadOnlyDictionary<string, TypeRef> variables)
    {
        if (source.Length > limits.MaxExpressionLength)
            return (null, [new(1, 1, $"expression is {source.Length} characters; the limit is {limits.MaxExpressionLength}")]);

        // Check against the declared structure, so field names and types are verified (RF-001)...
        var checkEnv = NewEnv(variables, ToCel);
        var result = checkEnv.Compile(source);
        if (result.HasIssues())
            return (null, result.Issues.Errors.Select(e => new ExpressionError(e.Location.Line(), e.Location.Column() + 1, Friendly(e.Message))).ToList());

        // ...but run against plain maps: Cel.NET evaluates field access on message types 5 to 25
        // times slower than on maps (finding F-10). The check above already proved the fields exist.
        var (runEnv, runAst) = (NewEnv(variables, t => ToCel(Plain(t))), (Ast?)null);
        var runCompile = runEnv.Compile(source);
        if (runCompile.HasIssues()) (runEnv, runAst) = (checkEnv, result.Ast);
        else runAst = runCompile.Ast;
        var budget = new Budget { Limit = limits.ExpressionCost };
        var program = runEnv.Program(runAst,
            ProgramOptions.Functions(PlatformFunctions()),
            // Attribute and constant nodes keep their own type: the planner composes them (finding F-5).
            ProgramOptions.CustomDecorator(i => i is IInterpretableAttribute or IInterpretableConst ? i : new Counted(i, budget)));
        return (new CompiledExpression(source, FromCel(result.Ast.ResultType), program, budget), []);
    }

    Env NewEnv(IReadOnlyDictionary<string, TypeRef> variables, Func<TypeRef, CelType> toCel)
    {
        var decls = PlatformDeclarations();
        foreach (var (name, type) in variables) decls.Add(Decls.NewVar(name, toCel(type)));
        return Env.NewEnv(
            EnvOptions.CustomTypeProvider(structs),
            EnvOptions.CustomTypeAdapter((ITypeAdapterProvider)BaseProvider),
            LibraryOptions.Lib(new StringsLib()),
            EnvOptions.Declarations(decls));
    }

    /// <summary>The same type with every object as a map of dyn.</summary>
    static TypeRef Plain(TypeRef t) => t.Kind switch
    {
        "object" => TypeRef.AnyObject,
        "list" => TypeRef.ListOf(Plain(t.Items!)),
        _ => t,
    };

    static readonly (System.Text.RegularExpressions.Regex Pattern, string Replacement)[] TypeNames =
    [
        (new(@"\{ ""abstractType"": \{ ""name"": ""(\w+)"" \} \}"), "$1"),
        (new(@"\{ ""primitive"": ""INT64"" \}"), "int"),
        (new(@"\{ ""primitive"": ""STRING"" \}"), "string"),
        (new(@"\{ ""primitive"": ""BOOL"" \}"), "bool"),
        (new(@"\{ ""primitive"": ""DOUBLE"" \}"), "double"),
        (new(@"\{ ""wellKnown"": ""TIMESTAMP"" \}"), "datetime"),
        (new(@"\{ ""wellKnown"": ""DURATION"" \}"), "duration"),
        (new(@"\{ ""messageType"": ""automatrpa\.struct\d+"" \}"), "object"),
        (new(@"\{ ""dyn"": \{ \} \}"), "dyn"),
    ];

    /// <summary>Cel.NET prints types as protobuf JSON; show the flow type names instead.</summary>
    static string Friendly(string message)
    {
        foreach (var (pattern, replacement) in TypeNames) message = pattern.Replace(message, replacement);
        return message.Replace("automatrpa.struct", "object #");
    }

    static List<Decl> PlatformDeclarations()
    {
        var l = new List<Decl>
        {
            Decls.NewFunction("decimal",
                Decls.NewOverload("decimal_string", new List<CelType> { Decls.String }, DecimalType),
                Decls.NewOverload("decimal_int", new List<CelType> { Decls.Int }, DecimalType)),
            Decls.NewFunction("string", Decls.NewOverload("string_decimal", new List<CelType> { DecimalType }, Decls.String)),
            Decls.NewFunction("-_", Decls.NewOverload("negate_decimal", new List<CelType> { DecimalType }, DecimalType)),
            Decls.NewFunction("calendar.is_business_day",
                Decls.NewOverload("calendar_is_business_day", new List<CelType> { Decls.String, Decls.Timestamp }, Decls.Bool)),
            Decls.NewFunction("calendar.next_business_day",
                Decls.NewOverload("calendar_next_business_day", new List<CelType> { Decls.String, Decls.Timestamp }, Decls.Timestamp)),
            Decls.NewFunction("calendar.previous_business_day",
                Decls.NewOverload("calendar_previous_business_day", new List<CelType> { Decls.String, Decls.Timestamp }, Decls.Timestamp)),
        };
        foreach (var op in new[] { "_+_", "_-_", "_*_", "_/_" })
            l.Add(Decls.NewFunction(op, Decls.NewOverload($"{op}_decimal", new List<CelType> { DecimalType, DecimalType }, DecimalType)));
        foreach (var op in new[] { "_<_", "_>_", "_<=_", "_>=_" })
            l.Add(Decls.NewFunction(op, Decls.NewOverload($"{op}_decimal", new List<CelType> { DecimalType, DecimalType }, Decls.Bool)));
        return l;
    }

    // Cel.NET 2.3.1 resolves implementations by function name only (finding F-1), so each
    // implementation below serves every overload of its name and checks argument types itself.
    Overload[] PlatformFunctions() =>
    [
        Overload.Unary("decimal", v => v switch
        {
            StringT s when decimal.TryParse((string)s.Value(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var d) => new DecimalValue(d),
            StringT => Err.NewErr("invalid decimal literal"),
            IntT i => new DecimalValue(i.IntValue()),
            _ => Err.NewErr("no such overload: decimal"),
        }),
        Overload.Binary("calendar.is_business_day", (name, ts) => WithCalendar(name, ts, (cal, day) => CT.BoolOf(cal.IsBusinessDay(day)))),
        Overload.Binary("calendar.next_business_day", (name, ts) => WithCalendar(name, ts, (cal, day) => Step(cal, day, +1))),
        Overload.Binary("calendar.previous_business_day", (name, ts) => WithCalendar(name, ts, (cal, day) => Step(cal, day, -1))),
    ];

    IVal WithCalendar(IVal name, IVal ts, Func<BusinessCalendar, DateOnly, IVal> f)
    {
        if (name is not StringT || ts is not TimestampT) return Err.NewErr("no such overload: calendar");
        if (!calendars().TryGetValue((string)name.Value(), out var cal)) return Err.NewErr($"unknown calendar '{name.Value()}'");
        var instant = (NodaTime.ZonedDateTime)ts.Value();
        var local = instant.WithZone(NodaTime.DateTimeZoneProviders.Tzdb[cal.TimeZone]).Date;
        return f(cal, new DateOnly(local.Year, local.Month, local.Day));
    }

    static IVal Step(BusinessCalendar cal, DateOnly day, int direction)
    {
        var d = day.AddDays(direction);
        for (var i = 0; i < 366 && !cal.IsBusinessDay(d); i++) d = d.AddDays(direction);
        var zone = NodaTime.DateTimeZoneProviders.Tzdb[cal.TimeZone];
        var start = new NodaTime.LocalDate(d.Year, d.Month, d.Day).AtStartOfDayInZone(zone);
        return TimestampT.TimestampOf(start.WithZone(NodaTime.DateTimeZone.Utc));
    }

    // ---- evaluate (run time) ----

    /// <summary>Evaluates with a fresh budget. Throws <see cref="ExpressionLimitExceeded"/> when the cost limit is reached.</summary>
    public static IVal Evaluate(CompiledExpression e, IDictionary<string, object> values)
    {
        e.Budget.Used = 0;
        try
        {
            return e.Program.Eval(values).Val;
        }
        catch (Exception ex) when (FindLimit(ex) is { } limit)
        {
            throw limit;
        }
    }

    static ExpressionLimitExceeded? FindLimit(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is ExpressionLimitExceeded l) return l;
        return null;
    }

    sealed class Counted(IInterpretable inner, Budget budget) : IInterpretable
    {
        public long Id() => inner.Id();
        public IVal Eval(IActivation activation)
        {
            if (++budget.Used > budget.Limit)
                throw new ExpressionLimitExceeded($"expression exceeded the evaluation limit of {budget.Limit} steps");
            return inner.Eval(activation);
        }
    }

    // ---- types ----

    CelType ToCel(TypeRef t) => t.Kind switch
    {
        "string" => Decls.String,
        "int" => Decls.Int,
        "double" => Decls.Double,
        "decimal" => DecimalType,
        "bool" => Decls.Bool,
        "datetime" => Decls.Timestamp,
        "duration" => Decls.Duration,
        "table" => TableType,
        "artifact" => ArtifactType,
        "list" => Decls.NewListType(ToCel(t.Items!)),
        "object" when t.Fields is null => Decls.NewMapType(Decls.String, Decls.Dyn),
        "object" => Decls.NewObjectType(structs.Register(t, ToCel)),
        _ => Decls.Dyn,
    };

    TypeRef FromCel(CelType t) => t.TypeKindCase switch
    {
        CelType.TypeKindOneofCase.Primitive => t.Primitive switch
        {
            CelType.Types.PrimitiveType.String => TypeRef.String,
            CelType.Types.PrimitiveType.Int64 => TypeRef.Int,
            CelType.Types.PrimitiveType.Bool => TypeRef.Bool,
            CelType.Types.PrimitiveType.Double => new TypeRef("double"),
            _ => new TypeRef(t.Primitive.ToString().ToLowerInvariant()),
        },
        CelType.TypeKindOneofCase.WellKnown => t.WellKnown == CelType.Types.WellKnownType.Timestamp ? TypeRef.DateTime
            : t.WellKnown == CelType.Types.WellKnownType.Duration ? new TypeRef("duration") : TypeRef.Dyn,
        CelType.TypeKindOneofCase.AbstractType => new TypeRef(t.AbstractType.Name),
        CelType.TypeKindOneofCase.ListType => TypeRef.ListOf(FromCel(t.ListType.ElemType)),
        CelType.TypeKindOneofCase.MapType => TypeRef.AnyObject,
        CelType.TypeKindOneofCase.MessageType => structs.Lookup(t.MessageType) ?? TypeRef.AnyObject,
        CelType.TypeKindOneofCase.Null => new TypeRef("null"),
        _ => TypeRef.Dyn,
    };

    /// <summary>Object types with declared fields become CEL message types, so field names and types are checked.</summary>
    sealed class StructProvider(ITypeProvider inner) : ITypeProvider
    {
        readonly Dictionary<string, (TypeRef Ref, Dictionary<string, CelType> Fields)> byName = new();
        readonly Dictionary<string, string> byShape = new();

        public string Register(TypeRef t, Func<TypeRef, CelType> toCel)
        {
            var shape = t.ToString();
            if (byShape.TryGetValue(shape, out var name)) return name;
            name = $"automatrpa.struct{byShape.Count}";
            byShape[shape] = name;
            byName[name] = (t, new Dictionary<string, CelType>());
            foreach (var (k, v) in t.Fields!) byName[name].Fields[k] = toCel(v);
            return name;
        }

        public TypeRef? Lookup(string name) => byName.TryGetValue(name, out var s) ? s.Ref : null;

        public IVal EnumValue(string n) => inner.EnumValue(n);
        public IVal FindIdent(string n) => inner.FindIdent(n);
        public CelType FindType(string n) => byName.ContainsKey(n) ? Decls.NewTypeType(Decls.NewObjectType(n)) : inner.FindType(n);
        public FieldType FindFieldType(string type, string field)
        {
            if (!byName.TryGetValue(type, out var s)) return inner.FindFieldType(type, field);
            return s.Fields.TryGetValue(field, out var ft)
                ? new FieldType(ft, o => o is IDictionary d && d.Contains(field), o => ((IDictionary)o)[field]!)
                : null!;
        }
        public IVal NewValue(string t, IDictionary<string, IVal> f) => inner.NewValue(t, f);
    }
}

/// <summary>decimal as a CEL value: exact arithmetic and comparison (RF-004, ADR-005).</summary>
public sealed class DecimalValue(decimal value) : BaseVal, IAdder, ISubtractor, IMultiplier, IDivider, Cel.Common.Types.Traits.IComparer, INegater
{
    public decimal V { get; } = value;
    static IVal Op(IVal o, Func<decimal, IVal> f) => o is DecimalValue d ? f(d.V) : Err.NoSuchOverload(null, "decimal", null, [o]);
    public IVal Add(IVal o) => Op(o, x => new DecimalValue(V + x));
    public IVal Subtract(IVal o) => Op(o, x => new DecimalValue(V - x));
    public IVal Multiply(IVal o) => Op(o, x => new DecimalValue(V * x));
    public IVal Divide(IVal o) => Op(o, x => x == 0 ? Err.DivideByZero() : new DecimalValue(V / x));
    public IVal Compare(IVal o) => Op(o, x => V < x ? IntT.IntNegOne : V > x ? IntT.IntOne : IntT.IntZero);
    public IVal Negate() => new DecimalValue(-V);
    public override object ConvertToNative(System.Type t) => t == typeof(string) ? V.ToString(CultureInfo.InvariantCulture) : V;
    public override IVal ConvertToType(IType t) => t.TypeName() switch
    {
        "string" => StringT.StringOf(V.ToString(CultureInfo.InvariantCulture)),
        "decimal" => this,
        "type" => DecimalTypeValue.Instance,
        _ => Err.NewTypeConversionError("decimal", t),
    };
    public override IVal Equal(IVal o) => CT.BoolOf(o is DecimalValue d && d.V == V);
    public override IType Type() => DecimalTypeValue.Instance;
    public override object Value() => V;
    public override string ToString() => V.ToString(CultureInfo.InvariantCulture);
}

public sealed class DecimalTypeValue : BaseVal, IType
{
    public static readonly DecimalTypeValue Instance = new();
    static readonly HashSet<Trait> Traits = [Trait.AdderType, Trait.SubtractorType, Trait.MultiplierType, Trait.DividerType, Trait.ComparerType, Trait.NegatorType];
    public bool HasTrait(Trait t) => Traits.Contains(t);
    public TypeEnum TypeEnum() => Cel.Common.Types.Ref.TypeEnum.Object;
    public string TypeName() => "decimal";
    public override IType Type() => TypeT.TypeType;
    public override object Value() => "decimal";
    public override IVal Equal(IVal o) => CT.BoolOf(o is IType t && t.TypeName() == "decimal");
    public override object ConvertToNative(System.Type t) => throw new NotSupportedException();
    public override IVal ConvertToType(IType t) => Err.NewTypeConversionError("type", t);
}
