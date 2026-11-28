using System.IO.Compression;
using System.Text;

namespace AutomatRpa.Core.Catalog.Tests;

/// <summary>Fake wheels and archives, written to files for the catalog. Names and contents are obviously fake.</summary>
internal static class Wheels
{
    public static byte[] Zip(params (string Path, string Text)[] entries) =>
        ZipBytes([.. entries.Select(e => (e.Path, Encoding.UTF8.GetBytes(e.Text)))]);

    public static byte[] ZipBytes(params (string Path, byte[] Bytes)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(bytes);
            }
        }

        return memory.ToArray();
    }

    /// <summary>A wheel of <paramref name="name"/> <paramref name="version"/> with the given requirements.</summary>
    public static byte[] Wheel(string name, string version, string? license = "MIT", params string[] requires)
    {
        var dist = name.Replace('-', '_') + "-" + version;
        var metadata = new StringBuilder($"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\n");
        if (license is not null)
        {
            metadata.Append(System.Globalization.CultureInfo.InvariantCulture, $"License: {license}\n");
        }

        foreach (var requirement in requires)
        {
            metadata.Append(System.Globalization.CultureInfo.InvariantCulture, $"Requires-Dist: {requirement}\n");
        }

        return Zip(($"{name.Replace('-', '_')}/__init__.py", $"VERSION = '{version}'\n"), ($"{dist}.dist-info/METADATA", metadata.ToString()), ($"{dist}.dist-info/WHEEL", "Wheel-Version: 1.0\nTag: py3-none-any\n"));
    }

    /// <summary>The file name of a pure-Python wheel.</summary>
    public static string FileName(string name, string version) => $"{name.Replace('-', '_')}-{version}-py3-none-any.whl";
}
