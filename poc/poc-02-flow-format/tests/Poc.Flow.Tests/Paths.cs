namespace Poc.Flow.Tests;

static class Paths
{
    public static readonly string Root = FindRoot();
    public static string Samples(string kind) => Path.Combine(Root, "samples", kind);
    public static string CatalogDir => Path.Combine(Root, "catalog");
    public static string Golden => Path.Combine(Root, "samples", "golden");

    public static Catalog Local() => Catalog.LoadDirectory(CatalogDir);
    public static Catalog Publish()
    {
        var c = Catalog.LoadDirectory(CatalogDir);
        c.Environment = EnvironmentInfo.Load(Path.Combine(CatalogDir, "environment.json"));
        return c;
    }

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Poc.slnx"))) return d.FullName;
        throw new InvalidOperationException("Poc.slnx not found");
    }
}
