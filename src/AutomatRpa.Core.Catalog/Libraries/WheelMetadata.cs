using System.IO.Compression;
using System.Text;

namespace AutomatRpa.Core.Catalog.Libraries;

/// <summary>What the catalog reads from a wheel (PEP 427): the <c>METADATA</c> file of its <c>.dist-info</c>
/// folder (core metadata, PEP 566). The wheel is untrusted input: sizes are bounded and nothing is extracted.</summary>
/// <param name="Name">The normalized project name (PEP 503).</param>
/// <param name="Version">The version, as written.</param>
/// <param name="License">The SPDX expression (<c>License-Expression</c>), else the <c>License</c> field when it is
/// short, else the OSI classifiers; null when the wheel says nothing.</param>
/// <param name="Requires">The <c>Requires-Dist</c> lines.</param>
public sealed record WheelMetadata(string Name, string Version, string? License, IReadOnlyList<Requirement> Requires)
{
    /// <summary>Largest <c>METADATA</c> file read.</summary>
    public const int MaxMetadataBytes = 1024 * 1024;

    /// <summary>Most entries in a wheel's archive.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>Reads the metadata of a wheel file.</summary>
    /// <exception cref="FormatException">Not a wheel, or its metadata is broken.</exception>
    public static WheelMetadata Read(Stream wheel)
    {
        ArgumentNullException.ThrowIfNull(wheel);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(wheel, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException e)
        {
            throw new FormatException("the file is not a wheel (not a ZIP archive)", e);
        }

        using (archive)
        {
            if (archive.Entries.Count > MaxEntries)
            {
                throw new FormatException($"the wheel has more than {MaxEntries} entries");
            }

            var candidates = archive.Entries
                .Where(e => e.FullName.EndsWith(".dist-info/METADATA", StringComparison.Ordinal) && e.FullName.Count(c => c == '/') == 1)
                .ToList();
            if (candidates.Count != 1)
            {
                throw new FormatException("the wheel has no single .dist-info/METADATA file");
            }

            var entry = candidates[0];
            if (entry.Length > MaxMetadataBytes)
            {
                throw new FormatException("the wheel's METADATA is too large");
            }

            string text;
            try
            {
                using var stream = entry.Open();
                using var bounded = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    if (bounded.Length + read > MaxMetadataBytes)
                    {
                        throw new FormatException("the wheel's METADATA is too large");
                    }

                    bounded.Write(buffer, 0, read);
                }

                text = new UTF8Encoding(false, true).GetString(bounded.ToArray());
            }
            catch (InvalidDataException e)
            {
                throw new FormatException("the wheel's METADATA cannot be read", e);
            }
            catch (DecoderFallbackException e)
            {
                throw new FormatException("the wheel's METADATA is not UTF-8", e);
            }

            return Parse(text);
        }
    }

    /// <summary>Parses core metadata text: headers up to the first empty line, the body is the description.</summary>
    /// <exception cref="FormatException">A required field is missing or a requirement is broken.</exception>
    public static WheelMetadata Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var fields = new List<(string Name, string Value)>();
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Length == 0)
            {
                break;
            }

            if (line[0] is ' ' or '\t')
            {
                // A continuation line of the previous field.
                if (fields.Count > 0)
                {
                    fields[^1] = (fields[^1].Name, fields[^1].Value + "\n" + line.Trim());
                }

                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                fields.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
            }
        }

        string? One(string name) => fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
        var name = One("Name") ?? throw new FormatException("the metadata has no Name");
        var version = One("Version") ?? throw new FormatException("the metadata has no Version");
        if (PythonVersion.TryParse(version) is null)
        {
            throw new FormatException($"the version '{version}' is not PEP 440");
        }

        var license = One("License-Expression");
        if (string.IsNullOrWhiteSpace(license))
        {
            var field = One("License");
            license = !string.IsNullOrWhiteSpace(field) && field.Length <= 100 && !field.Contains('\n', StringComparison.Ordinal) ? field : null;
        }

        if (license is null)
        {
            var classifiers = fields.Where(f => string.Equals(f.Name, "Classifier", StringComparison.OrdinalIgnoreCase) && f.Value.StartsWith("License ::", StringComparison.Ordinal))
                .Select(f => f.Value.Split("::").Last().Trim()).ToList();
            license = classifiers.Count > 0 ? string.Join(" OR ", classifiers) : null;
        }

        var requires = fields.Where(f => string.Equals(f.Name, "Requires-Dist", StringComparison.OrdinalIgnoreCase)).Select(f => Requirement.Parse(f.Value)).ToList();
        return new WheelMetadata(Requirement.Normalize(name), version, license, requires);
    }
}
