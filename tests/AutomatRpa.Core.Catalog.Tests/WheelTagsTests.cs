using AutomatRpa.Abstractions.Catalog;

namespace AutomatRpa.Core.Catalog.Tests;

/// <summary>Which wheel a CPython interpreter of the agents imports on Windows x64 (RF-024, DEC-128, finding V-7 of
/// the Windows validation).</summary>
public sealed class WheelTagsTests
{
    [Theory]
    [InlineData("fake-1.0-py3-none-any.whl", true)]
    [InlineData("fake-1.0-py2.py3-none-any.whl", true)]
    [InlineData("fake-1.0-py312-none-any.whl", true)]
    [InlineData("fake-1.0-1-py3-none-any.whl", true)]
    [InlineData("fake-1.0-cp312-cp312-win_amd64.whl", true)]
    [InlineData("fake-1.0-cp39-abi3-win_amd64.whl", true)]
    [InlineData("fake-1.0-cp311-abi3-win_amd64.whl", true)]
    [InlineData("fake-1.0-py313-none-any.whl", false)]
    [InlineData("fake-1.0-cp310-cp310-win_amd64.whl", false)]
    [InlineData("fake-1.0-cp313-cp313-win_amd64.whl", false)]
    [InlineData("fake-1.0-cp313-abi3-win_amd64.whl", false)]
    [InlineData("fake-1.0-cp314-cp314t-win_amd64.whl", false)]
    [InlineData("fake-1.0-pp311-pypy311_pp73-win_amd64.whl", false)]
    [InlineData("fake-1.0-cp312-cp312-win32.whl", false)]
    [InlineData("fake-1.0-cp312-cp312-manylinux_2_28_x86_64.whl", false)]
    [InlineData("fake-1.0.tar.gz", false)]
    [InlineData("fake-1.0-any.whl", false)]
    public void RF_024_a_wheel_fits_cpython_3_12_on_windows_x64_only_with_matching_tags(string file, bool fits) =>
        Assert.Equal(fits, WheelTags.Fits(file, "3.12"));

    [Fact]
    public void RF_024_the_interpreter_version_may_carry_a_patch_and_must_be_python_3() =>
        Assert.Equal((true, false), (WheelTags.Fits("fake-1.0-cp312-cp312-win_amd64.whl", "3.12.10"), WheelTags.Fits("fake-1.0-py3-none-any.whl", "2.7")));

    [Fact]
    public void RF_024_an_interpreter_build_is_preferred_to_the_stable_abi_and_the_stable_abi_to_a_pure_wheel()
    {
        string[] files = ["fake-1.0-py3-none-any.whl", "fake-1.0-cp39-abi3-win_amd64.whl", "fake-1.0-cp311-abi3-win_amd64.whl", "fake-1.0-cp312-cp312-win_amd64.whl"];
        Assert.Equal(files.Reverse(), files.OrderByDescending(WheelTags.Preference));
    }
}
