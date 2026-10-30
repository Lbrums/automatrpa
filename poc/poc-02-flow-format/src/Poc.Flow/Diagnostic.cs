namespace Poc.Flow;

/// <summary>A validation error with file, location and document path (CA-001.2).</summary>
public sealed record Diagnostic(string Code, string Message, string File, int Line, int Column, string Path)
{
    public Diagnostic(string code, string message, string file, SourceMark mark, string path)
        : this(code, message, file, mark.Line, mark.Column, path) { }

    public override string ToString() => $"{File}:{Line}:{Column}: {Code} {Message}" + (Path.Length > 0 ? $" (at {Path})" : "");
}
