using System.Globalization;
using AutomatRpa.Flow.Diagnostics;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace AutomatRpa.Flow.Yaml;

/// <summary>What the loader read: the document, or null when it could not be read, and the diagnostics.</summary>
/// <param name="Root">The document, when it was read.</param>
/// <param name="Diagnostics">The violations found, in file order.</param>
public sealed record YamlLoadResult(YamlNode? Root, IReadOnlyList<FlowDiagnostic> Diagnostics);

/// <summary>Reads the restricted YAML subset of ADR-005 from text that is already UTF-8 decoded, with LF line
/// ends. It refuses, with the position of each: anchors, aliases, explicit tags, merge keys, duplicate keys,
/// keys that are not text, more than one document and nesting deeper than <see cref="MaxDepth"/>. It never
/// types a scalar: that is done by the schema-guided conversion (<see cref="Json.YamlJsonDocument"/>). The
/// YAML library reads events only; it never builds objects from the text.</summary>
public static class RestrictedYamlLoader
{
    /// <summary>Deepest nesting of mappings and sequences accepted. A flow of the ADR-005 constructs, several
    /// blocks deep, stays far below it.</summary>
    public const int MaxDepth = 64;

    /// <summary>Reads <paramref name="text"/>; <paramref name="file"/> only names the file in diagnostics.</summary>
    public static YamlLoadResult Load(string file, string text)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(text);
        var reader = new Reader(file, new Parser(new StringReader(text)));
        try
        {
            return new YamlLoadResult(reader.ReadStream(), reader.Diagnostics);
        }
        catch (YamlException e)
        {
            // Only the position is kept: the library's text never reaches the user (ADR-011, decision 5).
            reader.Diagnostics.Add(new FlowDiagnostic(DiagnosticCodes.YamlSyntax, file, Line(e.Start), Column(e.Start), string.Empty));
            return new YamlLoadResult(null, reader.Diagnostics);
        }
        catch (TooDeepException e)
        {
            reader.Diagnostics.Add(new FlowDiagnostic(DiagnosticCodes.YamlTooDeep, file, e.Position.Line, e.Position.Column, e.Path,
                new Dictionary<string, string> { ["limit"] = MaxDepth.ToString(CultureInfo.InvariantCulture) }));
            return new YamlLoadResult(null, reader.Diagnostics);
        }
    }

    private static int Line(Mark mark) => (int)Math.Clamp(mark.Line, 1, int.MaxValue);

    private static int Column(Mark mark) => (int)Math.Clamp(mark.Column, 1, int.MaxValue);

    private static SourcePosition At(ParsingEvent e) => new(Line(e.Start), Column(e.Start));

    private sealed class TooDeepException(SourcePosition position, string path) : Exception
    {
        public SourcePosition Position { get; } = position;

        public string Path { get; } = path;
    }

    private sealed class Reader(string file, IParser parser)
    {
        public List<FlowDiagnostic> Diagnostics { get; } = [];

        public YamlNode? ReadStream()
        {
            parser.Consume<StreamStart>();
            if (parser.TryConsume<StreamEnd>(out _))
            {
                Diagnostics.Add(new FlowDiagnostic(DiagnosticCodes.YamlEmpty, file, 1, 1, string.Empty));
                return null;
            }

            parser.Consume<DocumentStart>();
            var root = ReadNode(0, string.Empty);
            parser.Consume<DocumentEnd>();
            if (parser.Current is DocumentStart second)
            {
                Report(DiagnosticCodes.YamlMultipleDocuments, At(second), string.Empty);
                return null;
            }

            parser.Consume<StreamEnd>();
            return root;
        }

        private YamlNode ReadNode(int depth, string path)
        {
            var current = parser.Current ?? throw new YamlException("unexpected end of the stream");
            if (current is AnchorAlias alias)
            {
                parser.MoveNext();
                Report(DiagnosticCodes.YamlAlias, At(alias), path);
                return new YamlScalar(At(alias), string.Empty, Plain: false);
            }

            if (current is NodeEvent node)
            {
                if (!node.Anchor.IsEmpty)
                {
                    Report(DiagnosticCodes.YamlAnchor, At(node), path);
                }

                if (!node.Tag.IsEmpty)
                {
                    Report(DiagnosticCodes.YamlTag, At(node), path);
                }
            }

            switch (current)
            {
                case Scalar scalar:
                    parser.MoveNext();
                    return new YamlScalar(At(scalar), scalar.Value, scalar.Style == ScalarStyle.Plain);
                case SequenceStart start:
                    return ReadSequence(start, depth + 1, path);
                case MappingStart start:
                    return ReadMapping(start, depth + 1, path);
                default:
                    throw new YamlException(current.Start, current.End, "unexpected event");
            }
        }

        private YamlSequence ReadSequence(SequenceStart start, int depth, string path)
        {
            CheckDepth(start, depth, path);
            parser.MoveNext();
            var items = new List<YamlNode>();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                items.Add(ReadNode(depth, string.Create(CultureInfo.InvariantCulture, $"{path}[{items.Count}]")));
            }

            return new YamlSequence(At(start), items);
        }

        private YamlMapping ReadMapping(MappingStart start, int depth, string path)
        {
            CheckDepth(start, depth, path);
            parser.MoveNext();
            var members = new List<YamlMember>();
            var seen = new Dictionary<string, SourcePosition>(StringComparer.Ordinal);
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var keyEvent = parser.Current!;
                var keyNode = ReadNode(depth, path);
                if (keyNode is not YamlScalar key)
                {
                    Report(DiagnosticCodes.YamlComplexKey, At(keyEvent), path);
                    ReadNode(depth, path);
                    continue;
                }

                var memberPath = path.Length == 0 ? key.Value : $"{path}.{key.Value}";
                var value = ReadNode(depth, memberPath);
                if (key.Plain && key.Value == "<<")
                {
                    Report(DiagnosticCodes.YamlMergeKey, key.Position, path);
                    continue;
                }

                if (seen.TryGetValue(key.Value, out var first))
                {
                    Diagnostics.Add(new FlowDiagnostic(DiagnosticCodes.YamlDuplicateKey, file, key.Position.Line, key.Position.Column, memberPath,
                        new Dictionary<string, string> { ["key"] = key.Value, ["first_line"] = first.Line.ToString(CultureInfo.InvariantCulture) }));
                    continue;
                }

                seen[key.Value] = key.Position;
                members.Add(new YamlMember(key.Value, key.Position, value));
            }

            return new YamlMapping(At(start), members);
        }

        private static void CheckDepth(ParsingEvent start, int depth, string path)
        {
            if (depth > MaxDepth)
            {
                throw new TooDeepException(At(start), path);
            }
        }

        private void Report(string code, SourcePosition at, string path) =>
            Diagnostics.Add(new FlowDiagnostic(code, file, at.Line, at.Column, path));
    }
}
