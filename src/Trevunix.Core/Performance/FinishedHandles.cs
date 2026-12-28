using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Trevunix.Core.Performance;

/// <summary>A running program that still holds on to processes and threads that have ended.</summary>
/// <param name="Processes">Ended processes it never let go of.</param>
/// <param name="Threads">Ended threads it never let go of.</param>
public sealed record FinishedHolder(int Id, string Name, int Processes, int Threads)
{
    public int Total => Processes + Threads;
}

/// <summary>
///     Finds what Task Manager does not show: processes and threads that have ended, but that
///     Windows cannot clear from memory because a program forgot to close its handle to them.
///     Only that program can let go safely. Closing a handle for it from outside may make it crash
///     or write to the wrong file, so this only names the program; restarting it frees them all.
/// </summary>
public static class FinishedHandles
{
    /// <summary>Holding a few is normal, such as a program that reads the exit code later.</summary>
    public const int WorthMentioning = 50;

    /// <summary>Process and thread ids are multiples of 4 from one shared list.</summary>
    private const int IdStep = 4;

    /// <summary>Ids are handed out from low to high; this far past the last one there are no more.</summary>
    private const int IdGap = 0x40000;

    /// <summary>Holders of at least <paramref name="atLeast"/> ended processes and threads, worst first.</summary>
    public static IReadOnlyList<FinishedHolder> Find(int atLeast = WorthMentioning)
    {
        // Since Windows 11 24H2 only a debugger may see which object a handle belongs to. A policy
        // can deny that even to administrators; then nothing is found.
        var debugging = TryEnterDebugMode();

        var opened = new Dictionary<nint, bool>();
        try
        {
            OpenFinished(opened);
            var handles = opened.Count < atLeast ? [] : ReadAllHandles();
            return
            [
                .. Count(handles, Environment.ProcessId, opened)
                    .Where(h => h.Processes + h.Threads >= atLeast)
                    .OrderByDescending(h => h.Processes + h.Threads)
                    .Select(h => new FinishedHolder(h.Id, NameOf(h.Id), h.Processes, h.Threads)),
            ];
        }
        finally
        {
            foreach (var handle in opened.Keys)
                CloseHandle(handle);
            if (debugging)
                Process.LeaveDebugMode();
        }
    }

    /// <summary>
    ///     Which process holds how many of the ended processes and threads Trevunix has just opened
    ///     itself (<paramref name="opened"/>, true for a thread). Two handles to the same thing
    ///     count once.
    /// </summary>
    internal static IEnumerable<(int Id, int Processes, int Threads)> Count(
        ReadOnlySpan<HandleEntry> handles,
        int selfId,
        IReadOnlyDictionary<nint, bool> opened
    )
    {
        // Trevunix's own handles tell which object is which.
        var finished = new Dictionary<nint, bool>();
        foreach (ref readonly var handle in handles)
            if (
                handle.ProcessId == selfId
                && handle.Object != 0
                && opened.TryGetValue(handle.Value, out var isThread)
            )
                finished[handle.Object] = isThread;

        var held = new Dictionary<int, HashSet<nint>>();
        foreach (ref readonly var handle in handles)
        {
            if (handle.ProcessId == selfId || !finished.ContainsKey(handle.Object))
                continue;
            var id = (int)handle.ProcessId;
            if (!held.TryGetValue(id, out var objects))
                held[id] = objects = [];
            objects.Add(handle.Object);
        }

        return held.Select(h =>
        {
            var threads = h.Value.Count(o => finished[o]);
            return (h.Key, h.Value.Count - threads, threads);
        });
    }

    /// <summary>
    ///     Opens every ended process and thread. They are in no list, but Windows keeps their id
    ///     taken for as long as something holds on to them, so trying each id finds them.
    /// </summary>
    private static void OpenFinished(Dictionary<nint, bool> opened)
    {
        var last = 0;
        for (var id = IdStep; id - last < IdGap; id += IdStep)
        {
            var handle = OpenProcess(Synchronize, false, id);
            var isThread = handle == 0 && Marshal.GetLastWin32Error() != AccessDenied;
            if (isThread)
                handle = OpenThread(Synchronize, false, id);
            if (handle == 0)
            {
                if (Marshal.GetLastWin32Error() == AccessDenied)
                    last = id;
                continue;
            }

            last = id;
            if (WaitForSingleObject(handle, 0) == Signaled)
                opened[handle] = isThread;
            else
                CloseHandle(handle);
        }
    }

    private static bool TryEnterDebugMode()
    {
        try
        {
            Process.EnterDebugMode();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static HandleEntry[] ReadAllHandles()
    {
        // Two pointer-sized fields, the count and a reserved one, come before the entries.
        var header = 2 * IntPtr.Size;
        var size = 1 << 24;
        while (true)
        {
            var buffer = new byte[size];
            var status = NtQuerySystemInformation(
                SystemExtendedHandleInformation,
                buffer,
                buffer.Length,
                out var needed
            );
            if (status == InfoLengthMismatch && size < MaxTable)
            {
                // More handles may open before the next try.
                size = Math.Min(MaxTable, Math.Max(size, needed) + (1 << 22));
                continue;
            }
            if (status != 0)
                return [];

            var count = (int)MemoryMarshal.Read<nint>(buffer);
            return MemoryMarshal.Cast<byte, HandleEntry>(buffer.AsSpan(header))[..count].ToArray();
        }
    }

    private static string NameOf(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return $"PID {id}";
        }
    }

    private const uint Synchronize = 0x00100000;
    private const uint Signaled = 0;
    private const int AccessDenied = 5;
    private const int SystemExtendedHandleInformation = 64;
    private const int InfoLengthMismatch = unchecked((int)0xC0000004);
    private const int MaxTable = 1 << 30;

    [StructLayout(LayoutKind.Sequential)]
    internal struct HandleEntry
    {
        public nint Object;
        public nint ProcessId;
        public nint Value;
        public uint Access;
        public ushort CreatorBackTrace;
        public ushort ObjectType;
        public uint Attributes;
        public uint Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenThread(uint access, bool inherit, int id);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int infoClass,
        byte[] buffer,
        int length,
        out int needed
    );
}
