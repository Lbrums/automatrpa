using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Poc.Flow;

/// <summary>Position in the source file, 1-based.</summary>
public readonly record struct SourceMark(int Line, int Column);

/// <summary>Untyped YAML tree. Every scalar is kept as text; types come from the schema (ADR-005).</summary>
public abstract record YNode(SourceMark Mark);
public sealed record YScalar(SourceMark Mark, string Value, bool Quoted) : YNode(Mark)
{
    /// <summary>Plain empty, "~" or "null": the value is absent.</summary>
    public bool IsNull => !Quoted && Value is "" or "~" or "null";
}
public sealed record YSequence(SourceMark Mark, List<YNode> Items) : YNode(Mark);
public sealed record YMapping(SourceMark Mark, List<KeyValuePair<YScalar, YNode>> Entries) : YNode(Mark);

public sealed class LoaderLimits
{
    public int MaxBytes { get; init; } = 1024 * 1024;
    public int MaxDepth { get; init; } = 64;
}

/// <summary>
/// Loads the restricted YAML subset: one UTF-8 document, no anchors, aliases, explicit tags,
/// merge keys or duplicate keys, bounded size and depth.
/// </summary>
public static class RestrictedYamlLoader
{
    public static YNode? Load(byte[] bytes, string file, List<Diagnostic> diags, LoaderLimits? limits = null)
    {
        limits ??= new LoaderLimits();
        if (bytes.Length > limits.MaxBytes)
        {
            diags.Add(new Diagnostic("Y006", $"file is {bytes.Length} bytes; the limit is {limits.MaxBytes}", file, 1, 1, ""));
            return null;
        }
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            diags.Add(new Diagnostic("Y009", $"file is not valid UTF-8 (byte {e.Index})", file, 1, 1, ""));
            return null;
        }
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];

        var parser = new Parser(new StringReader(text));
        var ctx = new Ctx(parser, file, diags, limits);
        try
        {
            parser.Consume<StreamStart>();
            if (parser.Accept<StreamEnd>(out _))
            {
                diags.Add(new Diagnostic("Y008", "file is empty", file, 1, 1, ""));
                return null;
            }
            parser.Consume<DocumentStart>();
            var root = ctx.ReadNode("", 0);
            parser.Consume<DocumentEnd>();
            if (parser.Accept<DocumentStart>(out var second))
            {
                diags.Add(new Diagnostic("Y005", "only one YAML document per file is allowed", file, Mk(second.Start), ""));
                return null;
            }
            return ctx.Failed ? null : root;
        }
        catch (YamlException e)
        {
            diags.Add(new Diagnostic("Y008", "YAML syntax error: " + e.Message, file, Mk(e.Start), ""));
            return null;
        }
        catch (StopLoading)
        {
            return null;
        }
    }

    static SourceMark Mk(Mark m) => new((int)m.Line, (int)m.Column);

    sealed class StopLoading : Exception;

    sealed class Ctx(IParser parser, string file, List<Diagnostic> diags, LoaderLimits limits)
    {
        public bool Failed;

        void Fail(string code, string message, Mark at, string path, bool stop = false)
        {
            diags.Add(new Diagnostic(code, message, file, Mk(at), path));
            Failed = true;
            if (stop) throw new StopLoading();
        }

        void CheckNodeProperties(NodeEvent ev, string path)
        {
            if (!ev.Anchor.IsEmpty) Fail("Y001", $"anchor '&{ev.Anchor.Value}' is not allowed", ev.Start, path);
            if (!ev.Tag.IsEmpty) Fail("Y002", $"explicit tag '{ev.Tag.Value}' is not allowed", ev.Start, path);
        }

        public YNode ReadNode(string path, int depth)
        {
            if (depth > limits.MaxDepth) Fail("Y007", $"nesting deeper than {limits.MaxDepth} levels", parser.Current!.Start, path, stop: true);
            switch (parser.Current)
            {
                case AnchorAlias alias:
                    Fail("Y001", $"alias '*{alias.Value.Value}' is not allowed", alias.Start, path, stop: true);
                    throw new InvalidOperationException();
                case Scalar s:
                    parser.MoveNext();
                    CheckNodeProperties(s, path);
                    return new YScalar(Mk(s.Start), s.Value, s.Style is not ScalarStyle.Plain);
                case SequenceStart ss:
                {
                    parser.MoveNext();
                    CheckNodeProperties(ss, path);
                    var items = new List<YNode>();
                    while (!parser.TryConsume<SequenceEnd>(out _))
                        items.Add(ReadNode($"{path}[{items.Count}]", depth + 1));
                    return new YSequence(Mk(ss.Start), items);
                }
                case MappingStart ms:
                {
                    parser.MoveNext();
                    CheckNodeProperties(ms, path);
                    var entries = new List<KeyValuePair<YScalar, YNode>>();
                    var seen = new HashSet<string>();
                    while (!parser.TryConsume<MappingEnd>(out _))
                    {
                        if (parser.Current is not Scalar key)
                        {
                            Fail("Y008", "mapping keys must be plain text", parser.Current!.Start, path, stop: true);
                            throw new InvalidOperationException();
                        }
                        var keyNode = (YScalar)ReadNode(path, depth + 1);
                        var childPath = path.Length == 0 ? key.Value : $"{path}.{key.Value}";
                        if (!keyNode.Quoted && key.Value == "<<") Fail("Y003", "merge key '<<' is not allowed", key.Start, path);
                        if (!seen.Add(key.Value)) Fail("Y004", $"duplicate key '{key.Value}'", key.Start, childPath);
                        entries.Add(new(keyNode, ReadNode(childPath, depth + 1)));
                    }
                    return new YMapping(Mk(ms.Start), entries);
                }
                default:
                    Fail("Y008", "unexpected YAML content", parser.Current!.Start, path, stop: true);
                    throw new InvalidOperationException();
            }
        }
    }
}
