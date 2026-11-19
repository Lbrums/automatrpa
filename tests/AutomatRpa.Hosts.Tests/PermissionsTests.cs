using AutomatRpa.Core.Identity;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The permission matrix of RF-019 with the API permissions (API specification, sections 3.1 and 3.2).</summary>
public class PermissionsTests
{
    private static readonly RoleGrant[] NoRoles = [];

    private static RoleGrant Grant(string role, string kind = "production", string? folder = null) => new(role, "env-" + kind, kind, folder, kind);

    public static TheoryData<string, string, bool> Matrix => new()
    {
        { "administrator", Permissions.UsersManage, true },
        { "administrator", Permissions.SecretsWrite, true },
        { "administrator", Permissions.DataView, false },
        { "administrator", Permissions.AuditRead, false },
        { "developer", Permissions.DefinitionRead, true },
        { "developer", Permissions.UsersManage, false },
        { "approver", Permissions.PromotionApprove, true },
        { "approver", Permissions.RunTrigger, false },
        { "operator", Permissions.RunTrigger, true },
        { "operator", Permissions.DataView, true },
        { "operator", Permissions.DefinitionRead, false },
        { "reader", Permissions.HistoryView, true },
        { "reader", Permissions.DataView, false },
        { "auditor", Permissions.AuditRead, true },
        { "auditor", Permissions.DataView, false },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void RF_019_each_role_holds_the_permissions_of_the_matrix(string role, string permission, bool allowed) =>
        Assert.Equal(allowed, Permissions.Allows([Grant(role)], permission, "env-production"));

    [Fact]
    public void RF_019_every_role_sees_status_and_history() =>
        Assert.All(Permissions.ByRole.Keys, role => Assert.True(Permissions.Sees([Grant(role)], "env-production")));

    [Fact]
    public void RF_026_a_developer_triggers_and_controls_runs_only_in_development_and_only_its_own_runs()
    {
        Assert.False(Permissions.Allows([Grant("developer")], Permissions.RunTrigger, "env-production"));
        Assert.False(Permissions.Allows([Grant("developer")], Permissions.IdeUse, "env-production"));
        Assert.True(Permissions.Allows([Grant("developer", "development")], Permissions.RunTrigger, "env-development"));
        Assert.True(Permissions.Allows([Grant("developer", "development")], Permissions.IdeUse, "env-development"));
        Assert.False(Permissions.Allows([Grant("developer", "development")], Permissions.RunControl, "env-development"));
        Assert.True(Permissions.Allows([Grant("developer", "development")], Permissions.RunControl, "env-development", triggeredByCaller: true));
        // The Operator controls every run of its environment.
        Assert.True(Permissions.Allows([Grant("operator")], Permissions.RunControl, "env-production"));
    }

    [Fact]
    public void CA_019_2_a_role_in_development_gives_nothing_in_production()
    {
        Assert.False(Permissions.Allows([Grant("operator", "development")], Permissions.RunTrigger, "env-production"));
        Assert.False(Permissions.Sees([Grant("operator", "development")], "env-production"));
    }

    [Fact]
    public void CA_019_7_a_role_on_folder_a_gives_nothing_on_folder_b()
    {
        RoleGrant[] onA = [Grant("operator", folder: "folder-a")];

        Assert.True(Permissions.Allows(onA, Permissions.RunTrigger, "env-production", "folder-a"));
        Assert.False(Permissions.Allows(onA, Permissions.RunTrigger, "env-production", "folder-b"));
        Assert.False(Permissions.Sees(onA, "env-production", "folder-b"));
        Assert.False(Permissions.Allows(onA, Permissions.DataView, "env-production", "folder-b"));
        // A grant on the whole environment covers every folder.
        Assert.True(Permissions.Allows([Grant("operator")], Permissions.DataView, "env-production", "folder-b"));
        Assert.False(Permissions.Allows(NoRoles, Permissions.HistoryView, "env-production"));
    }
}
