using AutomatRpa.Core.Catalog.Libraries;

namespace AutomatRpa.Core.Catalog.Tests;

/// <summary>PEP 440 versions and specifiers, PEP 508 requirements and markers, and wheel core metadata: what the
/// catalog uses to check a resolved closure (RF-024, CA-024.7).</summary>
public sealed class PackagingTests
{
    [Theory]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("1.0a1", "1.0", -1)]
    [InlineData("1.0.dev1", "1.0a1", -1)]
    [InlineData("1.0rc1", "1.0", -1)]
    [InlineData("1.0", "1.0.post1", -1)]
    [InlineData("1.0.post1.dev1", "1.0.post1", -1)]
    [InlineData("1!0.1", "2.0", 1)]
    [InlineData("1.0+local.1", "1.0", 1)]
    [InlineData("1.0+abc", "1.0+5", -1)]
    [InlineData("2.10", "2.9", 1)]
    [InlineData("1.0-1", "1.0.post1", 0)]
    [InlineData("v1.0Alpha2", "1.0a2", 0)]
    public void RF_024_versions_compare_in_pep_440_order(string left, string right, int sign)
    {
        var a = PythonVersion.TryParse(left)!;
        var b = PythonVersion.TryParse(right)!;

        Assert.Equal(sign, Math.Sign(a.CompareTo(b)));
    }

    [Theory]
    [InlineData("not a version")]
    [InlineData("1..0")]
    [InlineData("")]
    [InlineData(null)]
    public void RF_024_a_text_that_is_not_pep_440_is_not_a_version(string? text) => Assert.Null(PythonVersion.TryParse(text));

    [Fact]
    public void RF_024_versions_normalize_their_spelling()
    {
        Assert.Equal("1.0a2.post3.dev4+ubuntu.1", PythonVersion.TryParse("1.0-alpha-2-post-3-dev-4+Ubuntu-1")!.Normalized());
        Assert.Equal("1.0a2.post3.dev4", PythonVersion.TryParse("1.0-alpha-2-post-3-dev-4+Ubuntu-1")!.Public);
        Assert.True(PythonVersion.TryParse("1.0a1")!.IsPrerelease);
        Assert.Equal(PythonVersion.TryParse("1.0"), PythonVersion.TryParse("1.0.0"));
        Assert.Equal(PythonVersion.TryParse("1.0")!.GetHashCode(), PythonVersion.TryParse("1.0")!.GetHashCode());
        Assert.Equal("1.0", PythonVersion.TryParse("1.0")!.ToString());
    }

    [Theory]
    [InlineData("2.31.0", ">=2.0,<3", true)]
    [InlineData("3.0", ">=2.0,<3", false)]
    [InlineData("2.31.0", "", true)]
    [InlineData("2.31.0", "==2.31.*", true)]
    [InlineData("2.32.0", "==2.31.*", false)]
    [InlineData("2.32.0", "!=2.31.*", true)]
    [InlineData("2.31.0", "!=2.31.0", false)]
    [InlineData("2.2.5", "~=2.2", true)]
    [InlineData("3.0", "~=2.2", false)]
    [InlineData("1.4.9", "~=1.4.5", true)]
    [InlineData("1.5.0", "~=1.4.5", false)]
    [InlineData("1.0", "<=1.0", true)]
    [InlineData("2.0a1", "<2.0", false)]
    [InlineData("2.0a1", "<2.0b1", true)]
    [InlineData("2.0.post1", ">2.0", false)]
    [InlineData("2.1", ">2.0", true)]
    [InlineData("1.0+local", "==1.0", true)]
    [InlineData("1.0", "===1.0", true)]
    [InlineData("1.0.0", "===1.0", false)]
    public void RF_024_a_cataloged_version_satisfies_a_specifier_set(string version, string specifiers, bool expected) =>
        Assert.Equal(expected, PythonVersion.TryParse(version)!.Satisfies(specifiers));

    [Theory]
    [InlineData("1.0", "=>1.0")]
    [InlineData("1.0", "~=1")]
    [InlineData("1.0", "==x.*")]
    [InlineData("1.0", ">=abc")]
    public void RF_024_a_broken_specifier_is_an_error(string version, string specifiers) =>
        Assert.Throws<FormatException>(() => PythonVersion.TryParse(version)!.Satisfies(specifiers));

    [Theory]
    [InlineData("charset-normalizer (<4,>=2)", "charset-normalizer", "<4,>=2", "")]
    [InlineData("idna<4,>=2.5", "idna", "<4,>=2.5", "")]
    [InlineData("PySocks!=1.5.7,>=1.5.6; extra == \"socks\"", "pysocks", "!=1.5.7,>=1.5.6", "extra == \"socks\"")]
    [InlineData("Typing_Extensions", "typing-extensions", "", "")]
    [InlineData("colorama ; platform_system == 'Windows'", "colorama", "", "platform_system == 'Windows'")]
    [InlineData("requests[security] >= 2.8.1, == 2.8.*", "requests", ">=2.8.1,==2.8.*", "")]
    public void RF_024_requirements_parse_their_name_specifiers_and_marker(string line, string name, string specifiers, string marker)
    {
        var requirement = Requirement.Parse(line);

        Assert.Equal((name, specifiers, marker), (requirement.Name, requirement.Specifiers, requirement.Marker));
    }

    [Theory]
    [InlineData("pip @ https://example.invalid/pip.whl")]
    [InlineData("not a requirement !!!")]
    [InlineData("name; os_name = 'nt'")]
    [InlineData("name; unknown_variable == 'x'")]
    [InlineData("name; (os_name == 'nt'")]
    [InlineData("name; os_name == 'nt")]
    [InlineData("name; os_name")]
    public void RF_024_a_url_reference_or_a_broken_requirement_is_refused(string line) =>
        Assert.Throws<FormatException>(() => Requirement.Parse(line));

    [Theory]
    [InlineData("", true)]
    [InlineData("platform_system == 'Windows'", true)]
    [InlineData("sys_platform == \"linux\"", false)]
    [InlineData("os_name == 'nt' and python_version >= '3.8'", true)]
    [InlineData("python_version < '3.11'", false)]
    [InlineData("python_version < \"3.13\" and (platform_machine == 'x86_64' or platform_machine == 'AMD64')", true)]
    [InlineData("extra == 'socks'", false)]
    [InlineData("'win' in sys_platform", true)]
    [InlineData("'linux' not in sys_platform", true)]
    [InlineData("python_full_version >= '3.12.0'", true)]
    [InlineData("implementation_name != 'pypy'", true)]
    [InlineData("platform_python_implementation === 'CPython'", true)]
    [InlineData("os.name == 'nt'", true)]
    [InlineData("platform_machine > 'A'", false)]
    [InlineData("python_version ~= '3'", false)]
    public void RF_024_markers_are_evaluated_for_a_windows_x64_cpython(string marker, bool expected)
    {
        var requirement = Requirement.Parse("package" + (marker.Length > 0 ? "; " + marker : string.Empty));

        Assert.Equal(expected, requirement.AppliesTo(Requirement.WindowsEnvironment("3.12")));
    }

    [Fact]
    public void RF_024_the_marker_environment_follows_the_interpreter_version()
    {
        var environment = Requirement.WindowsEnvironment("3.12.8");

        Assert.Equal(("3.12", "3.12.8"), (environment["python_version"], environment["python_full_version"]));
        Assert.Equal("3.11.0", Requirement.WindowsEnvironment("3.11")["python_full_version"]);
    }

    [Fact]
    public void RF_024_core_metadata_gives_the_name_version_license_and_requirements()
    {
        var metadata = WheelMetadata.Parse("""
            Metadata-Version: 2.4
            Name: Fake_Http.Lib
            Version: 2.31.0
            License-Expression: Apache-2.0
            Requires-Dist: idna<4,>=2.5
            Requires-Dist: PySocks>=1.5.6; extra == "socks"
            Summary: a fake library for the tests
             with a continuation line

            Requires-Dist: not-a-header-this-is-the-body
            """.Replace("            ", string.Empty, StringComparison.Ordinal));

        Assert.Equal(("fake-http-lib", "2.31.0", "Apache-2.0"), (metadata.Name, metadata.Version, metadata.License));
        Assert.Equal(["idna", "pysocks"], metadata.Requires.Select(r => r.Name));
    }

    [Theory]
    [InlineData("Name: a\nVersion: 1.0\nLicense: MIT\n", "MIT")]
    [InlineData("Name: a\nVersion: 1.0\nLicense: a very long license text\n that spans lines\nClassifier: License :: OSI Approved :: BSD License\n", "BSD License")]
    [InlineData("Name: a\nVersion: 1.0\n", null)]
    public void RF_024_the_license_comes_from_the_expression_the_short_field_or_the_classifiers(string text, string? license) =>
        Assert.Equal(license, WheelMetadata.Parse(text).License);

    [Theory]
    [InlineData("Version: 1.0\n")]
    [InlineData("Name: a\n")]
    [InlineData("Name: a\nVersion: one\n")]
    public void RF_024_metadata_without_a_name_or_a_pep_440_version_is_refused(string text) =>
        Assert.Throws<FormatException>(() => WheelMetadata.Parse(text));

    [Fact]
    public void RF_024_a_file_that_is_not_a_wheel_is_refused()
    {
        using var notZip = new MemoryStream("not a zip"u8.ToArray());
        Assert.Throws<FormatException>(() => WheelMetadata.Read(notZip));

        using var noMetadata = new MemoryStream(Wheels.Zip(("pkg/__init__.py", "x = 1")));
        Assert.Throws<FormatException>(() => WheelMetadata.Read(noMetadata));

        using var twoMetadata = new MemoryStream(Wheels.Zip(("a-1.dist-info/METADATA", "Name: a\nVersion: 1\n"), ("b-1.dist-info/METADATA", "Name: b\nVersion: 1\n")));
        Assert.Throws<FormatException>(() => WheelMetadata.Read(twoMetadata));

        using var notUtf8 = new MemoryStream(Wheels.ZipBytes(("a-1.dist-info/METADATA", [0x4E, 0x61, 0xFF, 0x3A])));
        Assert.Throws<FormatException>(() => WheelMetadata.Read(notUtf8));

        using var good = new MemoryStream(Wheels.Zip(("a-1.dist-info/METADATA", "Name: a\nVersion: 1\n")));
        Assert.Equal("a", WheelMetadata.Read(good).Name);
    }
}
