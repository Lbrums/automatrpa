using AutomatRpa.Protocol.Admin.V1;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf.Reflection;

namespace AutomatRpa.Protocol.Tests;

/// <summary>RNF-011 inside v1: a released field or enum value keeps its number, name and type forever; only
/// additions are allowed. agent-v1.fields.txt is the released surface. A new field passes once it is added to
/// that file in the same PR; changing or removing a line is an incompatible change and needs agent.v2.</summary>
public class WireCompatibilityTests
{
    internal static IEnumerable<string> Surface(FileDescriptor file)
    {
        foreach (var message in file.MessageTypes)
        {
            foreach (var field in message.Fields.InFieldNumberOrder())
            {
                var type = field.FieldType switch
                {
                    FieldType.Message => field.MessageType.FullName,
                    FieldType.Enum => field.EnumType.FullName,
                    _ => field.FieldType.ToString().ToLowerInvariant(),
                };
                var label = field.IsRepeated ? "repeated " : string.Empty;
                var oneof = field.RealContainingOneof is { } o ? $" oneof {o.Name}" : string.Empty;
                yield return $"field {message.FullName}.{field.Name} = {field.FieldNumber} : {label}{type}{oneof}";
            }
        }

        foreach (var enumType in file.EnumTypes)
        {
            foreach (var value in enumType.Values)
            {
                yield return $"enum {enumType.FullName}.{value.Name} = {value.Number}";
            }
        }

        foreach (var service in file.Services)
        {
            foreach (var method in service.Methods)
            {
                var input = (method.IsClientStreaming ? "stream " : string.Empty) + method.InputType.FullName;
                var output = (method.IsServerStreaming ? "stream " : string.Empty) + method.OutputType.FullName;
                yield return $"rpc {service.FullName}.{method.Name} ({input}) returns ({output})";
            }
        }
    }

    private static string[] Released(string file = "agent-v1.fields.txt") =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, file))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToArray();

    [Fact]
    public void RNF_011_released_fields_and_values_never_change()
    {
        var current = Surface(AgentReflection.Descriptor).ToHashSet(StringComparer.Ordinal);
        var changed = Released().Where(l => !current.Contains(l)).ToList();
        Assert.True(changed.Count == 0, "released protocol surface changed or removed (needs agent.v2):\n" + string.Join("\n", changed));
    }

    [Fact]
    public void RNF_011_every_field_and_value_is_recorded_as_released()
    {
        var released = Released().ToHashSet(StringComparer.Ordinal);
        var unrecorded = Surface(AgentReflection.Descriptor).Where(l => !released.Contains(l)).ToList();
        Assert.True(unrecorded.Count == 0, "add these lines to agent-v1.fields.txt:\n" + string.Join("\n", unrecorded));
    }

    [Fact]
    public void RNF_011_the_released_surface_of_the_admin_channel_never_changes_and_every_addition_is_recorded()
    {
        // ADR-013, rule 6: LocalAdmin is versioned like the agent protocol.
        var current = Surface(AdminReflection.Descriptor).ToHashSet(StringComparer.Ordinal);
        var released = Released("admin-v1.fields.txt").ToHashSet(StringComparer.Ordinal);
        var changed = released.Where(l => !current.Contains(l)).ToList();
        var unrecorded = current.Where(l => !released.Contains(l)).Order(StringComparer.Ordinal).ToList();

        Assert.True(changed.Count == 0, "released admin surface changed or removed (needs admin.v2):\n" + string.Join("\n", changed));
        Assert.True(unrecorded.Count == 0, "add these lines to admin-v1.fields.txt:\n" + string.Join("\n", unrecorded));
    }

    [Fact]
    public void RNF_011_every_enum_starts_with_an_unspecified_zero()
    {
        foreach (var enumType in AgentReflection.Descriptor.EnumTypes)
        {
            var zero = enumType.FindValueByNumber(0);
            Assert.NotNull(zero);
            Assert.EndsWith("_UNSPECIFIED", zero.Name, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RNF_011_package_and_version_agree()
    {
        Assert.Equal("automatrpa.agent.v1", AgentReflection.Descriptor.Package);
        Assert.Equal(1u, ProtocolVersions.AgentCoreV1);
    }
}
