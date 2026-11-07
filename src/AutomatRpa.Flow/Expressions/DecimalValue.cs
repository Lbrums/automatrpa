using System.Globalization;
using Cel.Common.Types;
using Cel.Common.Types.Ref;
using Cel.Common.Types.Traits;

namespace AutomatRpa.Flow.Expressions;

/// <summary>The platform's exact decimal at evaluation time (ADR-005, DEC-89): arithmetic and comparison through
/// the library's operation interfaces (ADR-005, workarounds), never floating point. Scale follows .NET
/// <see cref="decimal"/>: 28 to 29 significant digits; an overflow is an evaluation error.</summary>
internal sealed class DecimalValue(decimal value) : BaseVal, IAdder, ISubtractor, IMultiplier, IDivider, IComparer, INegater
{
    public decimal Decimal { get; } = value;

    public IVal Add(IVal other) => Op(other, "add", x => Decimal + x);

    public IVal Subtract(IVal other) => Op(other, "subtract", x => Decimal - x);

    public IVal Multiply(IVal other) => Op(other, "multiply", x => Decimal * x);

    public IVal Divide(IVal other) => other is DecimalValue { Decimal: 0 } ? Err.DivideByZero() : Op(other, "divide", x => Decimal / x);

    public IVal Compare(IVal other) => other is DecimalValue d ? IntT.IntOf(Decimal.CompareTo(d.Decimal)) : Err.NoSuchOverload(this, "compare", other);

    public IVal Negate() => new DecimalValue(-Decimal);

    public override IType Type() => DecimalType.Instance;

    public override object Value() => Decimal;

    public override IVal Equal(IVal other) => Cel.Common.Types.Types.BoolOf(other is DecimalValue d && d.Decimal == Decimal);

    public override IVal ConvertToType(IType typeValue) => typeValue.TypeName() switch
    {
        "string" => StringT.StringOf(Text(Decimal)),
        "decimal" => this,
        "type" => DecimalType.Instance,
        _ => Err.NewTypeConversionError("decimal", typeValue),
    };

    public override object ConvertToNative(Type typeDesc) =>
        typeDesc == typeof(decimal) || typeDesc == typeof(object) ? Decimal : throw new InvalidOperationException($"a decimal does not convert to {typeDesc}");

    public override bool Equals(object? obj) => obj is DecimalValue d && d.Decimal == Decimal;

    public override int GetHashCode() => Decimal.GetHashCode();

    /// <summary>The value encoding of a decimal: text without exponent, scale kept (DEC-89).</summary>
    public static string Text(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return value == 0 && text.StartsWith('-') ? text[1..] : text;
    }

    private IVal Op(IVal other, string name, Func<decimal, decimal> op)
    {
        if (other is not DecimalValue d)
        {
            return Err.NoSuchOverload(this, name, other);
        }

        try
        {
            return new DecimalValue(op(d.Decimal));
        }
        catch (OverflowException)
        {
            return Err.NewErr("decimal overflow");
        }
    }
}

/// <summary>The type of <see cref="DecimalValue"/>, named like the abstract type the checker declares.</summary>
internal sealed class DecimalType : BaseVal, IType
{
    public static readonly DecimalType Instance = new();

    private static readonly HashSet<Trait> Traits =
        [Trait.AdderType, Trait.SubtractorType, Trait.MultiplierType, Trait.DividerType, Trait.ComparerType, Trait.NegatorType];

    public bool HasTrait(Trait trait) => Traits.Contains(trait);

    public string TypeName() => "decimal";

    public TypeEnum TypeEnum() => Cel.Common.Types.Ref.TypeEnum.Object;

    public override IType Type() => TypeT.TypeType;

    public override object Value() => TypeName();

    public override IVal Equal(IVal other) => Cel.Common.Types.Types.BoolOf(other is IType t && t.TypeName() == "decimal");

    public override IVal ConvertToType(IType typeValue) => Err.NewTypeConversionError("type", typeValue);

    public override object ConvertToNative(Type typeDesc) => throw new InvalidOperationException("a type does not convert to a native value");

    public override bool Equals(object? obj) => obj is DecimalType;

    public override int GetHashCode() => 7;
}
