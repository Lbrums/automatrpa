namespace AutomatRpa.Architecture.Tests;

/// <summary>RNF-017 (DEC-157): the usage guides ship in pt-BR. Each English guide has its pt-BR counterpart in
/// <c>docs/guias</c>, with the same numbered sections, so a section that the traceability table of
/// <c>docs/guides/README.md</c> cites exists in both.</summary>
public class GuideTranslationTests
{
    private static readonly (string English, string Portuguese)[] Guides =
    [
        ("docs/guides/README.md", "docs/guias/README.md"),
        ("docs/guides/operation.md", "docs/guias/operacao.md"),
        ("docs/guides/flow-development.md", "docs/guias/desenvolvimento-de-fluxos.md"),
        ("docs/guides/step-development.md", "docs/guias/desenvolvimento-de-passos.md"),
        ("docs/guides/api.md", "docs/guias/api.md"),
        ("docs/guides/security-privacy.md", "docs/guias/seguranca-e-privacidade.md"),
        ("docs/operations/installation.md", "docs/guias/instalacao.md"),
        ("docs/operations/installation-security.md", "docs/guias/seguranca-da-instalacao.md"),
        ("docs/operations/backup-restore.md", "docs/guias/backup-restauracao.md"),
        ("docs/operations/compatibility.md", "docs/guias/compatibilidade.md"),
        ("docs/operations/release.md", "docs/guias/release.md"),
        ("docs/operations/installer.md", "docs/guias/instalador.md"),
        ("docs/operations/code-signing.md", "docs/guias/assinatura-de-codigo.md"),
    ];

    [Fact]
    public void RNF_017_every_usage_guide_has_a_pt_BR_version_with_the_same_numbered_sections()
    {
        var english = Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Root, "docs", "guides"), "*.md")
            .Concat(Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Root, "docs", "operations"), "*.md"))
            .Select(f => Path.GetRelativePath(RepositoryLayout.Root, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(english, Guides.Select(g => g.English).Order(StringComparer.Ordinal));

        foreach (var (en, pt) in Guides)
        {
            var portuguese = Path.Combine(RepositoryLayout.Root, pt);
            Assert.True(File.Exists(portuguese), $"{en} has no pt-BR version at {pt}");
            Assert.Equal(Numbered(en), Numbered(pt));
        }
    }

    /// <summary>The numbers of the "## n." sections of a guide.</summary>
    private static List<string> Numbered(string path) =>
        File.ReadLines(Path.Combine(RepositoryLayout.Root, path))
            .Where(l => l.StartsWith("## ", StringComparison.Ordinal))
            .Select(l => l[3..].Split(' ')[0])
            .Where(n => n.EndsWith('.') && n[..^1].All(char.IsAsciiDigit))
            .ToList();
}
