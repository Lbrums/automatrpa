using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The removal of the attempt directory (CA-012.4) where it cannot be removed at once, and the
/// directory of a start that fails.</summary>
public sealed class AttemptDirectoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("arp-attempt-dir-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task CA_012_4_a_directory_still_held_is_removed_on_a_later_try()
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "held")).FullName;
        var calls = 0;

        var failure = await AttemptDirectory.RemoveAsync(path, TimeProvider.System, p =>
        {
            if (++calls < 3)
            {
                throw new IOException("fake: still held by the ended process");
            }

            Directory.Delete(p, recursive: true);
        });

        Assert.Null(failure);
        Assert.Equal(3, calls);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task CA_012_4_a_directory_that_cannot_be_removed_is_reported_after_the_last_try()
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "stuck")).FullName;
        var calls = 0;

        var failure = await AttemptDirectory.RemoveAsync(path, TimeProvider.System, _ =>
        {
            calls++;
            throw new UnauthorizedAccessException("fake: denied");
        });

        Assert.Equal((nameof(UnauthorizedAccessException), AttemptDirectory.Tries), (failure, calls));
        Assert.Null(await AttemptDirectory.RemoveAsync(Path.Combine(root, "never-made"), TimeProvider.System));
    }

    [Fact]
    public async Task CA_012_4_a_start_that_fails_leaves_no_directory()
    {
        var launcher = new StepProcessLauncher(new MissingProgram(), root, new StepLogs(), TimeProvider.System);
        var dispatch = new Dispatch { Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 }, InputsJson = "{}" };

        await Assert.ThrowsAnyAsync<Exception>(() => launcher.StartAsync(dispatch, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    private sealed class MissingProgram : IStepProgramResolver
    {
        public StepProgram Resolve(Dispatch dispatch) => new(Path.Combine(Path.GetTempPath(), "automatrpa-no-such-program-" + Guid.NewGuid().ToString("N")), []);
    }
}
