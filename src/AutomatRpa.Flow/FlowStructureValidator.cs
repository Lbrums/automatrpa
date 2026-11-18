using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Json;
using AutomatRpa.Flow.Schemas;
using AutomatRpa.Flow.Yaml;

namespace AutomatRpa.Flow;

/// <summary>The result of the structural phase.</summary>
/// <param name="NormalizedText">The file as UTF-8 text with LF line ends: the content of a flow version
/// (ADR-005); null when the file is not UTF-8 or is too large.</param>
/// <param name="Document">The document as JSON, typed by the schema; null unless it is structurally valid.</param>
/// <param name="Diagnostics">Errors, sorted by position; empty when the file is structurally valid.</param>
public sealed record FlowStructureResult(string? NormalizedText, JsonNode? Document, IReadOnlyList<FlowDiagnostic> Diagnostics)
{
    /// <summary>The source map of <see cref="Document"/>: positions and plain-scalar texts, for the semantic phase.</summary>
    public YamlJsonDocument? Source { get; init; }

    /// <summary>Whether the file passed the structural phase.</summary>
    public bool IsValid => Diagnostics.Count == 0;
}

/// <summary>The structural phase of the single flow validator (ADR-005, option I; ADR-011): encoding and size,
/// the restricted YAML subset, the format version (CA-001.4) and the published JSON Schema
/// <c>automatrpa/flow/v1</c>, with each error located by file, line, column and path (CA-001.2). The semantic
/// phase (identifiers, references, step-type manifests, expressions) runs on <see cref="FlowStructureResult.Document"/>.</summary>
public sealed class FlowStructureValidator
{
    /// <summary>The format versions this release reads.</summary>
    public static readonly IReadOnlyList<string> SupportedVersions = ["automatrpa/flow/v1"];

    /// <summary>The installation default for the largest flow file (ADR-005, proposed: 1 MiB).</summary>
    public const int DefaultMaxBytes = 1024 * 1024;

    private const int MaxRetypeRounds = 16;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IStructuralValidator schema;
    private readonly int maxBytes;

    /// <summary>Creates the validator over the embedded schemas.</summary>
    /// <param name="maxBytes">Largest file accepted, in bytes.</param>
    public FlowStructureValidator(int maxBytes = DefaultMaxBytes)
        : this(SchemaCatalog.Default.Validator(SchemaCatalog.FlowV1), maxBytes)
    {
    }

    /// <summary>Creates the validator over <paramref name="schema"/>.</summary>
    public FlowStructureValidator(IStructuralValidator schema, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        this.schema = schema;
        this.maxBytes = maxBytes;
    }

    /// <summary>Validates the flow file <paramref name="content"/>; <paramref name="file"/> only names it in the
    /// diagnostics.</summary>
    public FlowStructureResult Validate(string file, ReadOnlySpan<byte> content)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (content.Length > maxBytes)
        {
            return Failed(null, Diagnostic(DiagnosticCodes.YamlTooLarge, file, new SourcePosition(1, 1), string.Empty,
                ("limit", maxBytes.ToString(CultureInfo.InvariantCulture))));
        }

        if (content.StartsWith("﻿"u8))
        {
            content = content[3..];
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return Failed(null, Diagnostic(DiagnosticCodes.YamlEncoding, file, InvalidUtf8At(content), string.Empty));
        }

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var loaded = RestrictedYamlLoader.Load(file, text);
        if (loaded.Diagnostics.Count > 0 || loaded.Root is null)
        {
            return Failed(text, [.. loaded.Diagnostics]);
        }

        var document = YamlJsonDocument.From(loaded.Root);
        if (UnsupportedVersion(file, document) is { } version)
        {
            return Failed(text, version);
        }

        var diagnostics = Structural(file, document);
        return diagnostics.Count == 0 ? new FlowStructureResult(text, document.Root, []) { Source = document } : Failed(text, [.. diagnostics]);
    }

    /// <summary>A version that is well formed but not supported is refused before the schema, with its own
    /// message (CA-001.4); a malformed one is left to the schema's pattern.</summary>
    private static FlowDiagnostic? UnsupportedVersion(string file, YamlJsonDocument document)
    {
        if (document.Root is not JsonObject root || root["schema"] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }

        var version = (string)value!;
        if (!version.StartsWith("automatrpa/flow/v", StringComparison.Ordinal) || version.Length == "automatrpa/flow/v".Length ||
            !version["automatrpa/flow/v".Length..].All(char.IsAsciiDigit) || SupportedVersions.Contains(version))
        {
            return null;
        }

        var at = document.Locate("/schema");
        return Diagnostic(DiagnosticCodes.SchemaVersionUnsupported, file, at.Value, at.Path,
            ("version", version), ("supported", string.Join(", ", SupportedVersions)));
    }

    /// <summary>Validates against the schema, turning plain scalars back into text wherever the schema expects
    /// text (the schema-guided typing of ADR-005), until no such failure is left.</summary>
    private List<FlowDiagnostic> Structural(string file, YamlJsonDocument document)
    {
        IReadOnlyList<SchemaFailure> failures = schema.Validate(document.Root);
        for (var round = 0; round < MaxRetypeRounds && failures.Count > 0; round++)
        {
            var retyped = failures
                .Where(f => f.Keyword == "type" && AcceptsString(f.KeywordValue))
                .Select(f => document.RetypeAsText(f.InstancePointer))
                .Count(changed => changed);
            if (retyped == 0)
            {
                break;
            }

            failures = schema.Validate(document.Root);
        }

        return failures
            .Select(f => ToDiagnostic(file, document, f))
            .OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code, StringComparer.Ordinal)
            .ToList();
    }

    private static bool AcceptsString(JsonNode? type) => type switch
    {
        JsonValue v => (string?)v == "string",
        JsonArray a => a.Any(t => (string?)t == "string"),
        _ => false,
    };

    private static FlowDiagnostic ToDiagnostic(string file, YamlJsonDocument document, SchemaFailure failure)
    {
        switch (failure.Keyword)
        {
            case "required":
                {
                    // The pointer names the missing member; the position is the object's.
                    var (objectPointer, member) = Split(failure.InstancePointer);
                    var at = document.Locate(objectPointer);
                    return Diagnostic(DiagnosticCodes.SchemaRequired, file, at.Value, at.Path, ("member", member));
                }

            case "additionalProperties" or "propertyNames":
                {
                    var (_, member) = Split(failure.InstancePointer);
                    var at = document.Locate(failure.InstancePointer);
                    var code = failure.Keyword == "additionalProperties" ? DiagnosticCodes.SchemaAdditionalProperty : DiagnosticCodes.SchemaPropertyName;
                    return Diagnostic(code, file, at.Key, at.Path, ("member", member));
                }
        }

        var location = document.Locate(failure.InstancePointer);
        var (code2, arguments) = failure.Keyword switch
        {
            "type" => (DiagnosticCodes.SchemaType, new[] { ("expected", Text(failure.KeywordValue)) }),
            "pattern" => (DiagnosticCodes.SchemaPattern, [("rule", failure.Rule)]),
            "enum" => (DiagnosticCodes.SchemaEnum, [("allowed", Text(failure.KeywordValue))]),
            "const" => (DiagnosticCodes.SchemaConst, [("expected", Text(failure.KeywordValue))]),
            "minimum" => (DiagnosticCodes.SchemaMinimum, [("limit", Text(failure.KeywordValue))]),
            "maximum" => (DiagnosticCodes.SchemaMaximum, [("limit", Text(failure.KeywordValue))]),
            "minItems" => (DiagnosticCodes.SchemaMinItems, [("limit", Text(failure.KeywordValue))]),
            "maxItems" => (DiagnosticCodes.SchemaMaxItems, [("limit", Text(failure.KeywordValue))]),
            "minLength" => (DiagnosticCodes.SchemaMinLength, [("limit", Text(failure.KeywordValue))]),
            "maxLength" => (DiagnosticCodes.SchemaMaxLength, [("limit", Text(failure.KeywordValue))]),
            "uniqueItems" => (DiagnosticCodes.SchemaUniqueItems, []),
            "oneOf" => (DiagnosticCodes.SchemaNodeKind, [("kinds", Text(failure.KeywordValue))]),
            _ => (DiagnosticCodes.SchemaInvalid, []),
        };
        return Diagnostic(code2, file, location.Value, location.Path, arguments);
    }

    /// <summary>A schema value as message text: lists joined with commas, texts without quotes.</summary>
    private static string Text(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonArray a => string.Join(", ", a.Select(Text)),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => (string)v!,
        _ => value.ToJsonString(),
    };

    private static (string Parent, string Last) Split(string pointer)
    {
        var slash = pointer.LastIndexOf('/');
        return slash < 0 ? (string.Empty, pointer) : (pointer[..slash], JsonPointer.Unescape(pointer[(slash + 1)..]));
    }

    /// <summary>Line and column of the first byte that is not UTF-8.</summary>
    private static SourcePosition InvalidUtf8At(ReadOnlySpan<byte> content)
    {
        System.Text.Unicode.Utf8.ToUtf16(content, new char[content.Length], out var read, out _, replaceInvalidSequences: false);
        var valid = content[..read];
        var line = valid.Count((byte)'\n') + 1;
        var lineStart = valid.LastIndexOf((byte)'\n') + 1;
        return new SourcePosition(line, Encoding.UTF8.GetCharCount(valid[lineStart..]) + 1);
    }

    private static FlowDiagnostic Diagnostic(string code, string file, SourcePosition at, string path, params (string Key, string Value)[] arguments) =>
        new(code, file, at.Line, at.Column, path, arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal));

    private static FlowStructureResult Failed(string? text, params FlowDiagnostic[] diagnostics) => new(text, null, diagnostics);
}
