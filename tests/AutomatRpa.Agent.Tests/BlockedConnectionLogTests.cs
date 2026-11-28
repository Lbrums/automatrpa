using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent reads the Security log of Windows for the connections the slot rule blocked (RF-029, CA-029.1,
/// DEC-143), as an account that may read it: an administrator, or the agent's account in Event Log Readers. The
/// block itself and its tie to an attempt run in the containment suite, as SYSTEM.</summary>
public sealed class BlockedConnectionLogTests
{
    [Fact]
    public void CA_029_1_the_security_log_is_read_from_its_newest_record_onwards()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the Security log is Windows only");
            return;
        }

        Assert.SkipUnless(Environment.IsPrivilegedProcess, "reading the Security log needs an administrator or a member of Event Log Readers");
        var log = new BlockedConnectionLog();

        var newest = log.Latest();
        Assert.True(newest >= 0);
        // The blocks recorded lately, if any, read as outbound connections with their address and port.
        foreach (var blocked in log.After(Math.Max(0, newest - 500), 100))
        {
            Assert.True(blocked.RecordId > newest - 500);
            Assert.True(System.Net.IPAddress.TryParse(blocked.Destination, out _), blocked.Destination);
            Assert.InRange(blocked.Port, 0, 65535);
            Assert.False(string.IsNullOrEmpty(blocked.Protocol));
        }

        // Nothing comes after the newest record but what was written since.
        Assert.All(log.After(newest, 10), blocked => Assert.True(blocked.RecordId > newest));
    }
}
