using System.Diagnostics;
using Google.Protobuf.WellKnownTypes;
using Poc.Flow;

/// <summary>
/// Measures expression evaluation (ADR-005 target: p99 below 1 ms, so it does not weigh on
/// dispatch, RNF-014) and the time to validate a flow. Single thread, after warm-up.
/// </summary>
static class Bench
{
    /// <summary>How list macros scale with the list size (finding F-10).</summary>
    public static int Scaling()
    {
        var host = new ExpressionHost(new Limits(ExpressionCost: long.MaxValue));
        var vars = new Dictionary<string, TypeRef> { ["xs"] = TypeRef.ListOf(TypeRef.Int) };
        Console.WriteLine("| Expression | n=100 µs | n=200 µs | n=400 µs | n=800 µs | n=1600 µs |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: |");
        foreach (var e in new[] { "xs.size()", "xs.exists(x, x < 0)", "xs.all(x, x >= 0)", "xs.filter(x, x % 2 == 0).size()", "xs.map(x, x * 2).size()" })
        {
            var (c, _) = host.Compile(e, vars);
            var line = $"| `{e}` |";
            foreach (var n in new[] { 100, 200, 400, 800, 1600 })
            {
                var values = new Dictionary<string, object> { ["xs"] = Enumerable.Range(0, n).Select(i => (object)(long)i).ToList() };
                for (var i = 0; i < 50; i++) ExpressionHost.Evaluate(c!, values);
                var t = Stopwatch.GetTimestamp();
                const int reps = 200;
                for (var i = 0; i < reps; i++) ExpressionHost.Evaluate(c!, values);
                line += $" {Stopwatch.GetElapsedTime(t).TotalMicroseconds / reps:F0} |";
            }
            Console.WriteLine(line);
        }
        var row = TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["id"] = TypeRef.Int, ["amount"] = TypeRef.Decimal });
        foreach (var (label, t) in new[] { ("struct", TypeRef.ListOf(row)), ("map", TypeRef.ListOf(TypeRef.AnyObject)) })
        foreach (var e in new[] { "rows.filter(r, r.id > 100).size()", "rows.filter(r, r.amount > limit).size()" })
        {
            var v2 = new Dictionary<string, TypeRef> { ["rows"] = t, ["limit"] = TypeRef.Decimal };
            var (c, errs) = host.Compile(e, v2);
            if (c is null) { Console.WriteLine($"| `{e}` ({label}) | {errs[0].Message} |"); continue; }
            var line = $"| `{e}` ({label}) |";
            foreach (var n in new[] { 100, 200, 400, 800, 1600 })
            {
                var values = new Dictionary<string, object>
                {
                    ["rows"] = Enumerable.Range(0, n).Select(i => (object)new Dictionary<string, object> { ["id"] = (long)i, ["amount"] = new DecimalValue(i) }).ToList(),
                    ["limit"] = new DecimalValue(100),
                };
                for (var i = 0; i < 20; i++) ExpressionHost.Evaluate(c, values);
                var t0 = Stopwatch.GetTimestamp();
                const int reps = 50;
                for (var i = 0; i < reps; i++) ExpressionHost.Evaluate(c, values);
                line += $" {Stopwatch.GetElapsedTime(t0).TotalMicroseconds / reps:F0} |";
            }
            Console.WriteLine(line);
        }
        return 0;
    }

    public static int Run(string[] args)
    {
        if (args.Length > 0 && args[0] == "scaling") return Scaling();
        var catalogDir = args.Length > 0 ? args[0] : "catalog";
        var flow = args.Length > 1 ? args[1] : "samples/valid/reconcile_orders.flow.yaml";
        Console.WriteLine($"runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

        var cal = new BusinessCalendar("br-national", "America/Sao_Paulo", [new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20)]);
        var host = new ExpressionHost(new Limits(), () => new Dictionary<string, BusinessCalendar> { ["br-national"] = cal });
        var row = TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["order_id"] = TypeRef.Int, ["amount"] = TypeRef.Decimal, ["reason"] = TypeRef.String });
        var vars = new Dictionary<string, TypeRef>
        {
            ["params"] = TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["alert_threshold"] = TypeRef.Decimal, ["customer"] = TypeRef.String }),
            ["run"] = TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["started_at"] = TypeRef.DateTime, ["id"] = TypeRef.String }),
            ["rows"] = TypeRef.ListOf(row),
        };
        var rows = Enumerable.Range(0, 200).Select(i => (object)new Dictionary<string, object>
        {
            ["order_id"] = (long)i, ["amount"] = new DecimalValue(i * 12.5m), ["reason"] = i % 3 == 0 ? "missing" : "value",
        }).ToList();
        var values = new Dictionary<string, object>
        {
            ["params"] = new Dictionary<string, object> { ["alert_threshold"] = new DecimalValue(1000m), ["customer"] = "ACME" },
            ["run"] = new Dictionary<string, object> { ["started_at"] = Timestamp.FromDateTime(new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc)), ["id"] = "run-1" },
            ["rows"] = rows,
        };
        string[] expressions =
        [
            "params.customer",
            "params.alert_threshold > decimal('500.00')",
            "'Pedido ' + params.customer + ' em ' + run.id",
            "calendar.is_business_day('br-national', run.started_at) && run.started_at.getHours('America/Sao_Paulo') < 18",
            "rows.filter(r, r.amount > params.alert_threshold).size()",
            "rows.filter(r, r.amount > params.alert_threshold).map(r, r.order_id)",
        ];

        Console.WriteLine();
        Console.WriteLine("| Expression | compile ms (cold) | eval p50 µs | eval p99 µs | eval max µs |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var e in expressions)
        {
            var sw = Stopwatch.StartNew();
            var (c, errors) = host.Compile(e, vars);
            var compileMs = sw.Elapsed.TotalMilliseconds;
            if (errors.Count > 0) throw new InvalidOperationException(e + ": " + errors[0].Message);
            for (var i = 0; i < 2_000; i++) ExpressionHost.Evaluate(c!, values);
            var samples = new double[20_000];
            for (var i = 0; i < samples.Length; i++)
            {
                var t = Stopwatch.GetTimestamp();
                ExpressionHost.Evaluate(c!, values);
                samples[i] = Stopwatch.GetElapsedTime(t).TotalMicroseconds;
            }
            Array.Sort(samples);
            Console.WriteLine($"| `{e}` | {compileMs:F1} | {samples[samples.Length / 2]:F1} | {samples[(int)(samples.Length * 0.99)]:F1} | {samples[^1]:F0} |");
        }

        var catalog = Catalog.LoadDirectory(catalogDir);
        var bytes = File.ReadAllBytes(flow);
        var cold = Stopwatch.StartNew();
        var first = FlowValidation.Validate(bytes, Path.GetFileName(flow), catalog);
        var coldMs = cold.Elapsed.TotalMilliseconds;
        var warm = new double[50];
        for (var i = 0; i < warm.Length; i++)
        {
            var t = Stopwatch.GetTimestamp();
            FlowValidation.Validate(bytes, Path.GetFileName(flow), catalog);
            warm[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        Array.Sort(warm);
        Console.WriteLine();
        Console.WriteLine($"validation of {Path.GetFileName(flow)} ({bytes.Length} bytes, {first.Count} diagnostics): first {coldMs:F0} ms in process, then p50 {warm[25]:F1} ms, max {warm[^1]:F1} ms");
        return 0;
    }
}
