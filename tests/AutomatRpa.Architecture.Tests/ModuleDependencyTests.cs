namespace AutomatRpa.Architecture.Tests;

/// <summary>RNF-020: explicit dependencies between modules, no module reaching into another (AP-02, AP-04, AP-08).</summary>
public class ModuleDependencyTests
{
    static readonly string[] AgentAndCli = ["AutomatRpa.Agent", "AutomatRpa.Cli"];

    [Fact]
    public void RNF_020_every_source_project_is_declared_in_the_module_rules()
    {
        var undeclared = RepositoryLayout.SourceProjects().Keys.Except(RepositoryLayout.Rules().Keys).ToList();
        Assert.True(undeclared.Count == 0, $"projects missing from eng/modules.json: {string.Join(", ", undeclared)}");
    }

    [Fact]
    public void RNF_020_every_declared_module_exists()
    {
        var missing = RepositoryLayout.Rules().Keys.Except(RepositoryLayout.SourceProjects().Keys).ToList();
        Assert.True(missing.Count == 0, $"eng/modules.json names projects that do not exist: {string.Join(", ", missing)}");
    }

    [Fact]
    public void RNF_020_project_references_follow_the_module_rules()
    {
        var rules = RepositoryLayout.Rules();
        var violations = RepositoryLayout.SourceProjects()
            .Where(p => rules.ContainsKey(p.Key))
            .SelectMany(p => p.Value.Where(r => !rules[p.Key].Allows.Contains(r)).Select(r => $"{p.Key} -> {r}"))
            .ToList();
        Assert.True(violations.Count == 0, $"references not allowed by eng/modules.json: {string.Join("; ", violations)}");
    }

    [Fact]
    public void RNF_020_core_modules_never_reference_each_other()
    {
        var rules = RepositoryLayout.Rules();
        var modules = rules.Where(r => r.Value.Kind == "module").Select(r => r.Key).ToHashSet();
        var violations = rules.Where(r => modules.Contains(r.Key))
            .SelectMany(r => r.Value.Allows.Where(modules.Contains).Select(a => $"{r.Key} -> {a}"))
            .ToList();
        Assert.True(violations.Count == 0, $"module rules let a core module reach another: {string.Join("; ", violations)}");
    }

    [Fact]
    public void AP_04_agent_and_cli_never_reference_core_modules_or_persistence()
    {
        var rules = RepositoryLayout.Rules();
        var core = rules.Where(r => r.Value.Kind is "module" or "infrastructure").Select(r => r.Key).ToHashSet();
        var violations = AgentAndCli
            .SelectMany(p => rules[p].Allows.Where(core.Contains).Select(a => $"{p} -> {a}"))
            .ToList();
        Assert.True(violations.Count == 0, $"the agent or the CLI may reach the core's storage: {string.Join("; ", violations)}");
    }

    [Fact]
    public void AP_08_only_hosts_reference_the_platform_module()
    {
        var rules = RepositoryLayout.Rules();
        var platform = rules.Where(r => r.Value.Kind == "platform").Select(r => r.Key).ToHashSet();
        var violations = rules.Where(r => r.Value.Kind != "host")
            .SelectMany(r => r.Value.Allows.Where(platform.Contains).Select(a => $"{r.Key} -> {a}"))
            .ToList();
        Assert.True(violations.Count == 0, $"only hosts may reference platform modules: {string.Join("; ", violations)}");
    }
}
