using System.Text.Json;

namespace Automatos.Poc.Common;

// Structured JSON-lines log with run/step/attempt correlation fields (RNF-006).
public static class Log
{
    private static readonly object Gate = new();
    public static string Component { get; set; } = "poc";

    public static void Info(string evt, object? fields = null) => Write("info", evt, fields);
    public static void Warn(string evt, object? fields = null) => Write("warn", evt, fields);
    public static void Error(string evt, object? fields = null) => Write("error", evt, fields);

    private static void Write(string level, string evt, object? fields)
    {
        var line = JsonSerializer.Serialize(new
        {
            ts = DateTimeOffset.UtcNow.ToString("O"),
            level,
            component = Component,
            evt,
            fields,
        });
        lock (Gate) Console.Out.WriteLine(line);
    }
}
