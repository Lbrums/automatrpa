using System.Diagnostics;
using Cel.Common.Types;
using Google.Protobuf.WellKnownTypes;

namespace Poc.Flow.Tests;

/// <summary>The expression language of ADR-005: CEL with platform extensions and limits.</summary>
public class ExpressionTests
{
    static readonly BusinessCalendar BrNational = new("br-national", "America/Sao_Paulo",
        [new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20), new DateOnly(2026, 12, 25)]);

    static ExpressionHost Host(long cost = 100_000) =>
        new(new Limits(ExpressionCost: cost), () => new Dictionary<string, BusinessCalendar> { ["br-national"] = BrNational });

    static readonly Dictionary<string, TypeRef> Vars = new()
    {
        ["amount"] = TypeRef.Decimal,
        ["count"] = TypeRef.Int,
        ["at"] = TypeRef.DateTime,
        ["items"] = TypeRef.ListOf(TypeRef.Int),
        ["text"] = TypeRef.String,
    };

    static Dictionary<string, object> Values(params (string, object)[] extra)
    {
        var d = new Dictionary<string, object>
        {
            ["amount"] = new DecimalValue(0.1m),
            ["count"] = 3L,
            // 2026-11-02 02:30 UTC is Sunday 2026-11-01 23:30 in Sao Paulo (UTC-3, no daylight saving).
            ["at"] = Timestamp.FromDateTime(new DateTime(2026, 11, 2, 2, 30, 0, DateTimeKind.Utc)),
            ["items"] = Enumerable.Range(0, 1000).Select(i => (object)(long)i).ToList(),
            ["text"] = "Pedido 42",
        };
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    static object Eval(string expr, ExpressionHost? host = null, Dictionary<string, object>? values = null)
    {
        var (c, errors) = (host ?? Host()).Compile(expr, Vars);
        Assert.Empty(errors);
        var v = ExpressionHost.Evaluate(c!, values ?? Values());
        Assert.False(v is Err, v.ToString());
        return v.Value();
    }

    [Fact]
    public void Decimal_arithmetic_is_exact()
    {
        Assert.Equal(true, Eval("amount + amount + amount == decimal('0.3')"));
        Assert.Equal(false, Eval("0.1 + 0.1 + 0.1 == 0.3")); // double, for contrast
        Assert.Equal(0.6m, Eval("amount * decimal(count) * decimal('2')"));
        Assert.Equal("0.1", Eval("string(amount)"));
    }

    [Fact]
    public void Decimal_and_int_do_not_mix_implicitly()
    {
        var (_, errors) = Host().Compile("amount + 1", Vars);
        Assert.Contains("decimal", Assert.Single(errors).Message);
    }

    [Fact]
    public void Datetime_components_use_named_time_zones()
    {
        Assert.Equal(23L, Eval("at.getHours('America/Sao_Paulo')"));
        Assert.Equal(2L, Eval("at.getHours('UTC')"));
        // The CEL specification says getDayOfWeek() is 0 for Sunday; Cel.NET 2.3.1 returns 7 (finding F-9).
        Assert.Equal(7L, Eval("at.getDayOfWeek('America/Sao_Paulo')"));
    }

    [Fact]
    public void CA_022_business_calendar_functions()
    {
        Assert.Equal(false, Eval("calendar.is_business_day('br-national', at)")); // Sunday
        Assert.Equal(false, Eval("calendar.is_business_day('br-national', at + duration('24h'))")); // 2 Nov, holiday
        Assert.Equal(true, Eval("calendar.is_business_day('br-national', at + duration('48h'))"));
        Assert.Equal(true, Eval("calendar.next_business_day('br-national', at) == timestamp('2026-11-03T03:00:00Z')"));
        Assert.Equal(true, Eval("calendar.previous_business_day('br-national', at) == timestamp('2026-10-30T03:00:00Z')"));
    }

    [Fact]
    public void Unknown_calendar_is_an_evaluation_error()
    {
        var (c, _) = Host().Compile("calendar.is_business_day('nope', at)", Vars);
        Assert.IsType<Err>(ExpressionHost.Evaluate(c!, Values()));
    }

    [Fact]
    public void CA_001_5_expression_over_the_cost_limit_stops_without_affecting_others()
    {
        var host = Host(cost: 100_000);
        var (heavy, _) = host.Compile("items.map(a, items.map(b, a + b).size()).size()", Vars);
        var (light, _) = host.Compile("items.filter(x, x % 2 == 0).size()", Vars);

        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<ExpressionLimitExceeded>(() => ExpressionHost.Evaluate(heavy!, Values()));
        Assert.Contains("100000", ex.Message);
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");

        Assert.Equal(500L, ExpressionHost.Evaluate(light!, Values()).Value());
        // The heavy one can run again (fresh budget) and stops again.
        Assert.Throws<ExpressionLimitExceeded>(() => ExpressionHost.Evaluate(heavy!, Values()));
    }

    [Fact]
    public void Regular_expressions_cannot_backtrack_catastrophically()
    {
        var sw = Stopwatch.StartNew();
        var input = new string('a', 5_000) + "!";
        Assert.Equal(false, Eval("text.matches('^(a+)+$')", values: Values(("text", input))));
        Assert.True(sw.ElapsedMilliseconds < 1_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Strings_extension_is_available()
    {
        Assert.Equal("PEDIDO 42", Eval("text.upperAscii()"));
        Assert.Equal("Pedido-42", Eval("text.replace(' ', '-')"));
        Assert.Equal(true, Eval("text.matches('[0-9]+$')"));
    }

    [Fact]
    public void CA_002_2_evaluation_is_deterministic()
    {
        var host = Host();
        var (c, _) = host.Compile("items.filter(x, x % 7 == 0).map(x, x * 2).size() + count", Vars);
        var first = ExpressionHost.Evaluate(c!, Values()).Value();
        for (var i = 0; i < 100; i++) Assert.Equal(first, ExpressionHost.Evaluate(c!, Values()).Value());
    }

    [Fact]
    public void There_is_no_clock_or_random_function()
    {
        foreach (var expr in new[] { "now()", "timestamp.now()", "random()" })
            Assert.NotEmpty(Host().Compile(expr, Vars).Errors);
    }
}
