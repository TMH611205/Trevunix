using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Trevunix.Core.Monitoring;

namespace Trevunix.Core.Performance;

/// <summary>
///     Lowers or restores process priority and picks which processes are safe to touch.
///     Windows processes the system cannot run without are never offered.
/// </summary>
public static class ProcessControl
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "Secure System",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "lsaiso",
        "svchost",
        "fontdrvhost",
        "dwm",
        "explorer",
        "audiodg",
        "MsMpEng",
        "NisSrv",
        "SecurityHealthService",
        "sihost",
        "ctfmon",
        "conhost",
        "spoolsv",
        "WUDFHost",
        "Trevunix",
    };

    /// <summary>Parts of the Windows shell that may be slowed down but should not be closed.</summary>
    private static readonly HashSet<string> Shell = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "TextInputHost",
        "LockApp",
        "SystemSettings",
        "Widgets",
        "WidgetService",
        "PhoneExperienceHost",
        "RuntimeBroker",
        "dllhost",
        "taskhostw",
        "SecurityHealthSystray",
    };

    public static bool IsProtected(string processName) => Protected.Contains(processName);

    /// <summary>Whether ending the process is safe: not protected and not part of the shell.</summary>
    public static bool CanClose(string processName) =>
        !Protected.Contains(processName) && !Shell.Contains(processName);

    /// <summary>
    ///     Background processes busy enough to be worth slowing down: at least
    ///     <paramref name="minCpuPercent" />, not protected, not this app, busiest first.
    /// </summary>
    public static IReadOnlyList<ProcessSample> PickCpuHogs(
        IEnumerable<ProcessSample> samples,
        double minCpuPercent,
        int selfId
    ) =>
        samples
            .Where(s => s.Id != selfId && s.CpuPercent >= minCpuPercent && !IsProtected(s.Name))
            .OrderByDescending(s => s.CpuPercent)
            .ToList();

    /// <summary>Sets the priority and returns the one it had, or null when Windows refused.</summary>
    public static ProcessPriorityClass? SetPriority(int processId, ProcessPriorityClass priority)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            var previous = process.PriorityClass;
            process.PriorityClass = priority;
            return previous;
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public static ProcessPriorityClass? GetPriority(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.PriorityClass;
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    ///     Low CPU, disk and memory priority while Trevunix only sits in the notification area,
    ///     normal while its window is open. Task Scheduler starts it at low priority and Windows
    ///     never raises that later: pages would load slowly, and whatever Trevunix starts
    ///     (uninstallers, Explorer) would inherit it.
    /// </summary>
    public static void RunInBackground(bool background)
    {
        using var self = Process.GetCurrentProcess();
        self.PriorityClass = background
            ? ProcessPriorityClass.BelowNormal
            : ProcessPriorityClass.Normal;
        var io = background ? LowIoPriority : NormalIoPriority;
        NtSetInformationProcess(self.Handle, ProcessIoPriority, ref io, sizeof(int));
        var page = background ? LowPagePriority : NormalPagePriority;
        NtSetInformationProcess(self.Handle, ProcessPagePriority, ref page, sizeof(int));
    }

    /// <summary>
    ///     Restarts the Windows shell. Windows brings Explorer back by itself after it is killed,
    ///     without admin rights and at normal priority, so this only starts one when it does not.
    /// </summary>
    public static void RestartExplorer()
    {
        // Someone else signed in on this PC has an Explorer too; leave that one alone.
        using var self = Process.GetCurrentProcess();
        IEnumerable<Process> Shells() =>
            Process.GetProcessesByName("explorer").Where(p => p.SessionId == self.SessionId);

        foreach (var explorer in Shells())
        {
            using (explorer)
            {
                try
                {
                    explorer.Kill();
                    explorer.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }

        for (var i = 0; i < 30; i++)
        {
            Thread.Sleep(100);
            if (Shells().Any())
                return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
    }

    private const int ProcessIoPriority = 33;
    private const int ProcessPagePriority = 39;
    private const int LowIoPriority = 1;
    private const int NormalIoPriority = 2;
    private const int LowPagePriority = 2;
    private const int NormalPagePriority = 5;

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(
        IntPtr process,
        int infoClass,
        ref int info,
        int length
    );
}
