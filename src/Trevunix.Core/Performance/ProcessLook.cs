using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Trevunix.Core.Apps;
using Trevunix.Core.Monitoring;
using Trevunix.Core.Startup;

namespace Trevunix.Core.Performance;

/// <summary>Reads from Windows what <see cref="OrphanFinder"/> judges by.</summary>
public static class ProcessLook
{
    public static OrphanFinder CreateFinder() =>
        new(OwnSession(), Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    private static int OwnSession()
    {
        using var self = Process.GetCurrentProcess();
        return self.SessionId;
    }

    /// <summary>Exe paths of everything that starts with Windows, turned off or not.</summary>
    public static IReadOnlySet<string> StartupPaths() =>
        new StartupManager()
            .List()
            .Select(e => e.FilePath)
            .OfType<string>()
            .Select(path =>
                path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ShortcutFile.Target(path) ?? path
                    : path
            )
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ProcessFacts> Take()
    {
        var session = OwnSession();
        var parents = ReadParents();
        var windows = ReadWindowOwners();
        var connected = ReadNetworkUsers();
        var result = new List<ProcessFacts>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (!parents.TryGetValue(process.Id, out var parent))
                        continue;
                    var (started, cpu) = ReadTimes(process);
                    var hasWindow = windows.Contains(process.Id);
                    var isConnected = connected.Contains(process.Id);
                    // The path is slow to read and only matters for what could be left behind.
                    var path =
                        process.SessionId == session && !hasWindow && !isConnected
                            ? ProcessSampler.TryPath(process)
                            : null;
                    result.Add(
                        new ProcessFacts(
                            process.Id,
                            parent,
                            process.ProcessName,
                            path,
                            started,
                            cpu,
                            process.WorkingSet64,
                            process.SessionId,
                            hasWindow,
                            isConnected
                        )
                    );
                }
                catch (InvalidOperationException)
                {
                    // Exited while we were reading it.
                }
            }
        }
        return result;
    }

    /// <summary>
    ///     A process Windows guards still has to be listed, or its children would seem to have lost
    ///     their parent. With no start time to go by, it counts as older than any of them.
    /// </summary>
    private static (DateTime Started, TimeSpan Cpu) ReadTimes(Process process)
    {
        try
        {
            return (process.StartTime, process.TotalProcessorTime);
        }
        catch (Win32Exception)
        {
            return (DateTime.MinValue, TimeSpan.Zero);
        }
    }

    private static Dictionary<int, int> ReadParents()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == InvalidHandle)
            return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (
                var more = Process32First(snapshot, ref entry);
                more;
                more = Process32Next(snapshot, ref entry)
            )
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return parents;
    }

    /// <summary>Owners of any window on the desktop, message-only ones included.</summary>
    private static HashSet<int> ReadWindowOwners()
    {
        var owners = new HashSet<int>();
        void Add(IntPtr window)
        {
            _ = GetWindowThreadProcessId(window, out var id);
            owners.Add(id);
        }

        EnumWindows(
            (window, _) =>
            {
                Add(window);
                return true;
            },
            IntPtr.Zero
        );
        // Windows can close while they are walked, which ends the walk early; the cap is for a
        // window that moved back in the list.
        var next = IntPtr.Zero;
        for (var i = 0; i < 100_000; i++)
        {
            next = FindWindowEx(MessageOnlyWindows, next, null, null);
            if (next == IntPtr.Zero)
                break;
            Add(next);
        }
        return owners;
    }

    private static HashSet<int> ReadNetworkUsers()
    {
        var users = new HashSet<int>();
        foreach (var family in new[] { InterNetwork, InterNetworkV6 })
        {
            var v6 = family == InterNetworkV6;
            users.UnionWith(
                ReadOwners(
                    (byte[]? table, ref int size) =>
                        GetExtendedTcpTable(table, ref size, false, family, TcpOwnerPidAll, 0),
                    v6 ? 56 : 24
                )
            );
            users.UnionWith(
                ReadOwners(
                    (byte[]? table, ref int size) =>
                        GetExtendedUdpTable(table, ref size, false, family, UdpOwnerPid, 0),
                    v6 ? 28 : 12
                )
            );
        }
        return users;
    }

    private delegate uint ReadTable(byte[]? table, ref int size);

    private static List<int> ReadOwners(ReadTable read, int rowSize)
    {
        var size = 0;
        _ = read(null, ref size);
        // The table can grow between asking for its size and reading it.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var table = new byte[size];
            var error = read(table, ref size);
            if (error == 0)
                return OwnersIn(table, rowSize);
            if (error != ErrorInsufficientBuffer)
                break;
        }
        return [];
    }

    /// <summary>A row count, then the rows; the process id is the last field of each.</summary>
    internal static List<int> OwnersIn(ReadOnlySpan<byte> table, int rowSize)
    {
        var owners = new List<int>();
        if (table.Length < sizeof(int))
            return owners;
        var rows = BitConverter.ToInt32(table);
        for (var i = 1; i <= rows && sizeof(int) + i * rowSize <= table.Length; i++)
            owners.Add(BitConverter.ToInt32(table[(i * rowSize)..]));
        return owners;
    }

    private const uint SnapProcess = 0x2;
    private const int InterNetwork = 2;
    private const int InterNetworkV6 = 23;
    private const int TcpOwnerPidAll = 5;
    private const int UdpOwnerPid = 1;
    private const uint ErrorInsufficientBuffer = 122;
    private static readonly IntPtr InvalidHandle = -1;
    private static readonly IntPtr MessageOnlyWindows = -3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr parent,
        IntPtr after,
        string? className,
        string? title
    );

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        byte[]? table,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool sorted,
        int family,
        int tableClass,
        uint reserved
    );

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(
        byte[]? table,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool sorted,
        int family,
        int tableClass,
        uint reserved
    );
}
