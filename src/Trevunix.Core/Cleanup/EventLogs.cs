using System.Diagnostics.Eventing.Reader;

namespace Trevunix.Core.Cleanup;

public enum EventLogSet
{
    /// <summary>What Windows and apps note down while running; only of use after a problem.</summary>
    General,

    /// <summary>Sign-ins, Defender, PowerShell, remote access: what an attack is traced with.</summary>
    Security,
}

/// <summary>One Event Viewer log that has something in it.</summary>
/// <param name="Size">Bytes the disk gets back once the log is cleared.</param>
public sealed record FoundLog(string Name, long Size, long Records);

/// <summary>
///     The Event Viewer logs. Windows can only empty a whole log, not its older part, and keeps
///     no copy, so the logs an attack is traced with are a set of their own.
/// </summary>
public static class EventLogs
{
    /// <summary>The file of a log just cleared: Windows never makes one smaller.</summary>
    private const long EmptyFileSize = 68 * 1024;

    private const string SystemLog = "System";

    /// <summary>Starts of log names. A log not listed here counts as <see cref="EventLogSet.General"/>.</summary>
    private static readonly string[] SecurityLogs =
    [
        "Security",
        "Windows PowerShell",
        "PowerShellCore/",
        "ForwardedEvents",
        "Microsoft-Windows-PowerShell",
        "Microsoft-Windows-Security-",
        "Microsoft-Windows-Windows Defender",
        "Microsoft-Windows-Windows Firewall",
        "Microsoft-Windows-Sysmon",
        "Microsoft-Windows-AppLocker",
        "Microsoft-Windows-CodeIntegrity",
        "Microsoft-Windows-NTLM",
        "Microsoft-Windows-LSA",
        "Microsoft-Windows-Authentication",
        "Microsoft-Windows-TerminalServices",
        "Microsoft-Windows-RemoteDesktopServices",
        "Microsoft-Windows-WinRM",
        "Microsoft-Windows-WMI-Activity",
        "Microsoft-Windows-TaskScheduler",
        "Microsoft-Windows-Bits-Client",
        "Microsoft-Windows-SMBClient",
        "Microsoft-Windows-SMBServer",
        "OpenSSH",
    ];

    public static EventLogSet SetOf(string name) =>
        SecurityLogs.Any(start => name.StartsWith(start, StringComparison.OrdinalIgnoreCase))
            ? EventLogSet.Security
            : EventLogSet.General;

    /// <summary>The logs of a set that hold events, in the order to clear them.</summary>
    public static IReadOnlyList<FoundLog> List(EventLogSet set)
    {
        try
        {
            return InClearingOrder(
                EventLogSession
                    .GlobalSession.GetLogNames()
                    .Where(name => SetOf(name) == set)
                    .Select(Read)
                    .OfType<FoundLog>()
            );
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return [];
        }
    }

    /// <summary>Empties a log for good. False when Windows refused.</summary>
    public static bool Clear(string name)
    {
        try
        {
            EventLogSession.GlobalSession.ClearLog(name);
            return true;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return false;
        }
    }

    /// <summary>System goes last: Windows notes each cleared log there.</summary>
    internal static IReadOnlyList<FoundLog> InClearingOrder(IEnumerable<FoundLog> logs) =>
        [.. logs.OrderBy(log => log.Name == SystemLog)];

    /// <summary>Null for an empty log, and for a trace log that Windows does not let anyone read.</summary>
    private static FoundLog? Read(string name)
    {
        try
        {
            var info = EventLogSession.GlobalSession.GetLogInformation(name, PathType.LogName);
            return info.RecordCount is > 0 and var records
                ? new FoundLog(name, Math.Max(0, (info.FileSize ?? 0) - EmptyFileSize), records)
                : null;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return null;
        }
    }

    private static bool IsRefusal(Exception ex) =>
        ex is EventLogException or UnauthorizedAccessException or InvalidOperationException;
}
