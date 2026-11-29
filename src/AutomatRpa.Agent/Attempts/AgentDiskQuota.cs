using System.Globalization;

namespace AutomatRpa.Agent.Attempts;

/// <summary>The disk quotas of an agent (RF-010, P-05, T-10; P1 in the v1 by DEC-146; provisional DEC-147).</summary>
public sealed record AgentDiskLimits
{
    /// <summary>The files of all the attempts on this agent together, in <c>attempts</c> and <c>attempt-files</c>
    /// of its state folder; default 50 GiB.</summary>
    public long WorkBytes { get; init; } = 50L << 30;

    /// <summary>The free space the agent keeps on the volume of its state folder; default 2 GiB.</summary>
    public long MinFreeBytes { get; init; } = 2L << 30;
}

/// <summary>Whether this agent may start one more attempt by its disk quota (RF-010, provisional DEC-147). While the
/// work folders are over <see cref="AgentDiskLimits.WorkBytes"/>, or the volume has less than
/// <see cref="AgentDiskLimits.MinFreeBytes"/> free, every dispatch is refused with
/// <c>REFUSAL_REASON_DISK_QUOTA</c> and the core gives the agent no new step for a while. The measure is kept for a few
/// seconds, so a burst of dispatches walks the folders once.</summary>
public sealed class AgentDiskQuota(string stateDirectory, AgentDiskLimits limits, TimeProvider clock, Func<string, long?>? freeSpace = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);
    private readonly Lock gate = new();
    private readonly Func<string, long?> free = freeSpace ?? FreeSpace;
    private long measuredAt = long.MinValue;
    private string? last;

    /// <summary>Why a new attempt may not start, or null when it may.</summary>
    public string? Refusal()
    {
        lock (gate)
        {
            if (measuredAt != long.MinValue && clock.GetElapsedTime(measuredAt) < Fresh)
            {
                return last;
            }

            var used = DirectorySize(Path.Combine(stateDirectory, "attempts")) + DirectorySize(Path.Combine(stateDirectory, "attempt-files"));
            var available = free(stateDirectory);
            last = limits.WorkBytes > 0 && used > limits.WorkBytes
                ? string.Create(CultureInfo.InvariantCulture, $"the attempts on this agent use {used} bytes, over its disk quota of {limits.WorkBytes}")
                : limits.MinFreeBytes > 0 && available is { } bytes && bytes < limits.MinFreeBytes
                    ? string.Create(CultureInfo.InvariantCulture, $"the agent's volume has {bytes} bytes free, under the {limits.MinFreeBytes} it keeps")
                    : null;
            measuredAt = clock.GetTimestamp();
            return last;
        }
    }

    /// <summary>The bytes of the files under <paramref name="folder"/>; files that go away while it is walked, or
    /// that cannot be read, count as nothing.</summary>
    public static long DirectorySize(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }))
            {
                try
                {
                    total += file.Length;
                }
                catch (Exception gone) when (gone is FileNotFoundException or IOException)
                {
                    // Removed while walked.
                }
            }
        }
        catch (Exception gone) when (gone is DirectoryNotFoundException or IOException)
        {
            // The folder went away while walked.
        }

        return total;
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception unknown) when (unknown is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
