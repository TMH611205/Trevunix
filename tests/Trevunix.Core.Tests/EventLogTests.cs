using System.Diagnostics;
using Trevunix.Core.Cleanup;

namespace Trevunix.Core.Tests;

public class EventLogTests
{
    [Theory]
    [InlineData("System", EventLogSet.General)]
    [InlineData("Application", EventLogSet.General)]
    [InlineData("Setup", EventLogSet.General)]
    [InlineData("Microsoft-Windows-Kernel-PnP/Configuration", EventLogSet.General)]
    [InlineData("Security", EventLogSet.Security)]
    [InlineData("windows powershell", EventLogSet.Security)]
    [InlineData("Microsoft-Windows-PowerShell/Operational", EventLogSet.Security)]
    [InlineData("Microsoft-Windows-Windows Defender/Operational", EventLogSet.Security)]
    [InlineData("Microsoft-Windows-Sysmon/Operational", EventLogSet.Security)]
    [InlineData(
        "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational",
        EventLogSet.Security
    )]
    public void Logs_an_attack_is_traced_with_are_apart(string name, EventLogSet expected) =>
        Assert.Equal(expected, EventLogs.SetOf(name));

    [Fact]
    public void System_is_cleared_last()
    {
        FoundLog[] logs = [new("System", 1, 1), new("Application", 1, 1), new("Setup", 1, 1)];

        Assert.Equal(
            ["Application", "Setup", "System"],
            EventLogs.InClearingOrder(logs).Select(l => l.Name)
        );
    }

    [Fact]
    public void Listed_logs_hold_events_of_their_own_set() =>
        Assert.All(
            EventLogs.List(EventLogSet.General),
            log =>
            {
                Assert.True(log.Records > 0);
                Assert.Equal(EventLogSet.General, EventLogs.SetOf(log.Name));
            }
        );

    [Fact]
    public void Clearing_a_log_that_does_not_exist_is_refused_not_thrown() =>
        Assert.False(EventLogs.Clear("Trevunix-No-Such-Log/Operational"));

    /// <summary>On a log of its own, so nothing real is lost.</summary>
    [Fact]
    public void Cleanup_empties_a_real_log_WhenElevated()
    {
        Admin.SkipIfNotElevated();
        var name = $"Trevunix-Test-{Guid.NewGuid():N}";
        FoundLog? Find() =>
            EventLogs.List(EventLogSet.General).SingleOrDefault(l => l.Name == name);

        var source = name + "-Source";
        EventLog.CreateEventSource(source, name);
        try
        {
            // Windows takes a moment to notice a new log.
            Assert.True(
                SpinWait.SpinUntil(
                    () =>
                    {
                        EventLog.WriteEntry(source, "test");
                        Thread.Sleep(500);
                        return Find() is not null;
                    },
                    TimeSpan.FromSeconds(30)
                )
            );

            Assert.True(EventLogs.Clear(name));

            Assert.Null(Find());
        }
        finally
        {
            EventLog.Delete(name);
        }
    }
}
