namespace AutomatRpa.Flow.Diagnostics;

/// <summary>One validation error, with everything CA-001.2 asks for: the file, the location (line and column in
/// the file, path in the document) and the reason, as a stable code plus the values the message needs. The text
/// shown to people comes from the platform's message catalog (<see cref="DiagnosticMessages"/>), never from a
/// library (ADR-011, RNF-017).</summary>
/// <param name="Code">Stable code, for example <c>schema.required</c>; see <see cref="DiagnosticCodes"/>.</param>
/// <param name="File">The file name as the caller gave it.</param>
/// <param name="Line">1-based line.</param>
/// <param name="Column">1-based column.</param>
/// <param name="Path">Path in the document, as written in the file: <c>steps[0].retry.max</c>; empty for the root.</param>
/// <param name="Arguments">Values the message needs, by name.</param>
public sealed record FlowDiagnostic(string Code, string File, int Line, int Column, string Path, IReadOnlyDictionary<string, string> Arguments)
{
    /// <summary>Creates a diagnostic without arguments.</summary>
    public FlowDiagnostic(string code, string file, int line, int column, string path)
        : this(code, file, line, column, path, new Dictionary<string, string>())
    {
    }
}

/// <summary>The stable diagnostic codes of the flow validator: <c>yaml.*</c> and <c>schema.*</c> for the structural
/// phase, <c>flow.*</c> and <c>expression.*</c> for the semantic phase. A code never changes meaning; a new rule gets
/// a new code (RNF-011).</summary>
public static class DiagnosticCodes
{
    /// <summary>The file is not valid UTF-8.</summary>
    public const string YamlEncoding = "yaml.encoding";

    /// <summary>The file is larger than the installation limit. Arguments: <c>limit</c> (bytes).</summary>
    public const string YamlTooLarge = "yaml.too_large";

    /// <summary>The YAML is not well formed.</summary>
    public const string YamlSyntax = "yaml.syntax";

    /// <summary>The file has no document.</summary>
    public const string YamlEmpty = "yaml.empty";

    /// <summary>More than one document in the file.</summary>
    public const string YamlMultipleDocuments = "yaml.multiple_documents";

    /// <summary>An anchor (<c>&amp;name</c>).</summary>
    public const string YamlAnchor = "yaml.anchor";

    /// <summary>An alias (<c>*name</c>).</summary>
    public const string YamlAlias = "yaml.alias";

    /// <summary>An explicit tag (<c>!tag</c>).</summary>
    public const string YamlTag = "yaml.tag";

    /// <summary>A merge key (<c>&lt;&lt;</c>).</summary>
    public const string YamlMergeKey = "yaml.merge_key";

    /// <summary>A key that appears twice in the same mapping. Arguments: <c>key</c>, <c>first_line</c>.</summary>
    public const string YamlDuplicateKey = "yaml.duplicate_key";

    /// <summary>A key that is a mapping or a sequence.</summary>
    public const string YamlComplexKey = "yaml.complex_key";

    /// <summary>Nesting deeper than the fixed limit. Arguments: <c>limit</c>.</summary>
    public const string YamlTooDeep = "yaml.too_deep";

    /// <summary>A format version this release does not support (CA-001.4). Arguments: <c>version</c>, <c>supported</c>.</summary>
    public const string SchemaVersionUnsupported = "schema.version_unsupported";

    /// <summary>Wrong JSON type. Arguments: <c>expected</c>.</summary>
    public const string SchemaType = "schema.type";

    /// <summary>A required member is missing; the location is the object. Arguments: <c>member</c>.</summary>
    public const string SchemaRequired = "schema.required";

    /// <summary>A member the schema does not know; the location is the key. Arguments: <c>member</c>.</summary>
    public const string SchemaAdditionalProperty = "schema.additional_property";

    /// <summary>A key that does not follow the identifier rule; the location is the key. Arguments: <c>member</c>.</summary>
    public const string SchemaPropertyName = "schema.property_name";

    /// <summary>A text that does not follow its rule. Arguments: <c>rule</c>, the name of the rule (for example
    /// <c>identifier</c>, <c>duration</c>, <c>uses</c>).</summary>
    public const string SchemaPattern = "schema.pattern";

    /// <summary>A value outside the allowed list. Arguments: <c>allowed</c>.</summary>
    public const string SchemaEnum = "schema.enum";

    /// <summary>A value different from the only one allowed. Arguments: <c>expected</c>.</summary>
    public const string SchemaConst = "schema.const";

    /// <summary>A number below the minimum. Arguments: <c>limit</c>.</summary>
    public const string SchemaMinimum = "schema.minimum";

    /// <summary>A number above the maximum. Arguments: <c>limit</c>.</summary>
    public const string SchemaMaximum = "schema.maximum";

    /// <summary>A list shorter than allowed. Arguments: <c>limit</c>.</summary>
    public const string SchemaMinItems = "schema.min_items";

    /// <summary>A list longer than allowed. Arguments: <c>limit</c>.</summary>
    public const string SchemaMaxItems = "schema.max_items";

    /// <summary>A text shorter than allowed. Arguments: <c>limit</c>.</summary>
    public const string SchemaMinLength = "schema.min_length";

    /// <summary>A text longer than allowed. Arguments: <c>limit</c>.</summary>
    public const string SchemaMaxLength = "schema.max_length";

    /// <summary>A list with repeated values.</summary>
    public const string SchemaUniqueItems = "schema.unique_items";

    /// <summary>A node whose kind cannot be told from its keys. Arguments: <c>kinds</c>, the keys that would
    /// tell it.</summary>
    public const string SchemaNodeKind = "schema.node_kind";

    /// <summary>A value the schema refuses for a reason that no other code names (for example a member the schema
    /// forbids outright).</summary>
    public const string SchemaInvalid = "schema.invalid";

    /// <summary>A construct of the format that a later release of the platform runs. Since M4 the whole flow
    /// language of ADR-005 is available and the validator reports none; the code keeps its meaning (RNF-011). Arguments: <c>construct</c>.</summary>
    public const string FlowNotAvailable = "flow.not_available";

    /// <summary>An identifier already used by another node of the flow. Arguments: <c>id</c>, <c>first_line</c>.</summary>
    public const string FlowDuplicateId = "flow.duplicate_id";

    /// <summary>A step type that is not in the catalog. Arguments: <c>step_type</c>.</summary>
    public const string FlowUnknownStepType = "flow.unknown_step_type";

    /// <summary>A version the catalog does not have. Arguments: <c>step_type</c>, <c>version</c>, <c>published</c>.</summary>
    public const string FlowUnknownStepVersion = "flow.unknown_step_version";

    /// <summary>A required input without a value. Arguments: <c>input</c>, <c>step_type</c>.</summary>
    public const string FlowMissingInput = "flow.missing_input";

    /// <summary>An input the manifest does not declare. Arguments: <c>input</c>, <c>expected</c>.</summary>
    public const string FlowUnknownInput = "flow.unknown_input";

    /// <summary>A required credential that is not bound. Arguments: <c>credential</c>, <c>step_type</c>.</summary>
    public const string FlowMissingCredential = "flow.missing_credential";

    /// <summary>A credential the manifest does not declare. Arguments: <c>credential</c>, <c>step_type</c>, <c>declared</c>.</summary>
    public const string FlowUnknownCredential = "flow.unknown_credential";

    /// <summary>A value of another type than the one it feeds. Arguments: <c>expected</c>, <c>actual</c>.</summary>
    public const string FlowTypeMismatch = "flow.type_mismatch";

    /// <summary>An expression inside a text whose value is not a scalar. Arguments: <c>type</c>.</summary>
    public const string FlowNotInterpolable = "flow.not_interpolable";

    /// <summary>An <c>otherwise</c> branch that is not the last branch of its <c>choose</c> (or a second one).</summary>
    public const string FlowOtherwiseNotLast = "flow.otherwise_not_last";

    /// <summary>A member that is always an expression (<c>when</c>, <c>items</c>) written as anything else than one
    /// whole <c>${{ }}</c> expression (ADR-005, "Marcação"). Arguments: <c>member</c>.</summary>
    public const string FlowExpressionRequired = "flow.expression_required";

    /// <summary>A branch of a <c>choose</c>, or the <c>catch</c> of a recovered <c>try</c>, that does not provide the
    /// same output names as the block's first branch (ADR-005, "Construções"). Arguments: <c>block</c>,
    /// <c>expected</c>, <c>actual</c> (names separated by commas).</summary>
    public const string FlowBranchOutputsMismatch = "flow.branch_outputs_mismatch";

    /// <summary>A block output whose branches give values of different types. Arguments: <c>block</c>,
    /// <c>output</c>, <c>types</c>.</summary>
    public const string FlowOutputTypeConflict = "flow.output_type_conflict";

    /// <summary>A <c>choose</c> that declares outputs without an <c>otherwise</c> branch: when no condition holds, no
    /// branch runs and the outputs are missing. Arguments: <c>block</c>.</summary>
    public const string FlowOutputsWithoutOtherwise = "flow.outputs_without_otherwise";

    /// <summary>A loop variable (<c>as</c>) named after a CEL reserved word or a context root (ADR-005, "Nomes
    /// reservados"). Arguments: <c>name</c>.</summary>
    public const string FlowReservedName = "flow.reserved_name";

    /// <summary>A <c>max_parallel</c> on a loop that is not <c>mode: parallel</c>.</summary>
    public const string FlowMaxParallelSerial = "flow.max_parallel_serial";

    /// <summary>A subflow that is not published in the environment. Arguments: <c>flow</c>.</summary>
    public const string FlowUnknownFlow = "flow.unknown_flow";

    /// <summary>A subflow version that is not published. Arguments: <c>flow</c>, <c>version</c>, <c>published</c>.</summary>
    public const string FlowUnknownFlowVersion = "flow.unknown_flow_version";

    /// <summary>A required parameter of a subflow without a value. Arguments: <c>param</c>, <c>flow</c>.</summary>
    public const string FlowMissingParam = "flow.missing_param";

    /// <summary>A value for a parameter the subflow does not declare. Arguments: <c>param</c>, <c>expected</c>.</summary>
    public const string FlowUnknownParam = "flow.unknown_param";

    /// <summary>A step retry whose <c>max_interval</c> is shorter than its <c>initial</c> interval. Arguments:
    /// <c>initial</c>, <c>max_interval</c>.</summary>
    public const string FlowRetryInterval = "flow.retry_interval";

    /// <summary>A global variable the flow reads has the name of one of its own state variables (RF-028): both
    /// would be <c>state.&lt;name&gt;</c>. Arguments: <c>name</c>.</summary>
    public const string FlowStateNameTaken = "flow.state_name_taken";

    /// <summary>A <c>${{</c> without its <c>}}</c>. Arguments: <c>offset</c>.</summary>
    public const string ExpressionUnclosed = "expression.unclosed";

    /// <summary>An expression that is not well formed. Arguments: <c>offset</c>.</summary>
    public const string ExpressionSyntax = "expression.syntax";

    /// <summary>A name the expression cannot see. Arguments: <c>name</c>, <c>offset</c>.</summary>
    public const string ExpressionUndefined = "expression.undefined";

    /// <summary>An expression that uses a step that has not run yet at this point. Arguments: <c>step</c>, <c>offset</c>.</summary>
    public const string ExpressionStepNotVisible = "expression.step_not_visible";

    /// <summary>An operator or function applied to types it does not accept. Arguments: <c>operator</c>, <c>types</c>, <c>offset</c>.</summary>
    public const string ExpressionNoOverload = "expression.no_overload";

    /// <summary>An expression longer than the limit. Arguments: <c>limit</c>.</summary>
    public const string ExpressionTooLong = "expression.too_long";

    /// <summary>An expression refused for another reason. Arguments: <c>offset</c>.</summary>
    public const string ExpressionInvalid = "expression.invalid";

    /// <summary>Every code, for the catalog test.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        YamlEncoding, YamlTooLarge, YamlSyntax, YamlEmpty, YamlMultipleDocuments, YamlAnchor, YamlAlias, YamlTag, YamlMergeKey,
        YamlDuplicateKey, YamlComplexKey, YamlTooDeep, SchemaVersionUnsupported, SchemaType, SchemaRequired, SchemaAdditionalProperty,
        SchemaPropertyName, SchemaPattern, SchemaEnum, SchemaConst, SchemaMinimum, SchemaMaximum, SchemaMinItems, SchemaMaxItems,
        SchemaMinLength, SchemaMaxLength, SchemaUniqueItems, SchemaNodeKind, SchemaInvalid,
        FlowNotAvailable, FlowDuplicateId, FlowUnknownStepType, FlowUnknownStepVersion, FlowMissingInput, FlowUnknownInput, FlowMissingCredential, FlowUnknownCredential, FlowTypeMismatch, FlowNotInterpolable,
        FlowOtherwiseNotLast, FlowExpressionRequired, FlowBranchOutputsMismatch, FlowOutputTypeConflict, FlowOutputsWithoutOtherwise, FlowReservedName,
        FlowMaxParallelSerial, FlowUnknownFlow, FlowUnknownFlowVersion, FlowMissingParam, FlowUnknownParam, FlowRetryInterval,
        ExpressionUnclosed, ExpressionSyntax, ExpressionUndefined, ExpressionStepNotVisible, ExpressionNoOverload, ExpressionTooLong, ExpressionInvalid,
    ];
}
