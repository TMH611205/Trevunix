using Trevunix.Core.Monitoring;

namespace Trevunix.Core.Performance;

/// <summary>What one look at a running process shows.</summary>
/// <param name="ParentId">The process that started it; that id may belong to another one by now.</param>
/// <param name="Path">Null when Windows does not let Trevunix read it.</param>
/// <param name="HasWindow">Any window, also a hidden one such as a tray icon needs.</param>
/// <param name="IsConnected">Listens on a network port or has a connection open.</param>
public sealed record ProcessFacts(
    int Id,
    int ParentId,
    string Name,
    string? Path,
    DateTime StartedAt,
    TimeSpan CpuTime,
    long MemoryBytes,
    int SessionId,
    bool HasWindow,
    bool IsConnected
);

/// <summary>A left-behind process, together with the ones it started.</summary>
/// <param name="MemoryBytes">RAM of all of them.</param>
/// <param name="IdleSince">None of them did any work since then, as far as Trevunix has watched.</param>
public sealed record OrphanProcess(
    int Id,
    string Name,
    string? Path,
    DateTime StartedAt,
    long MemoryBytes,
    int Count,
    DateTime IdleSince
);

/// <summary>
///     Finds processes that finished their job but still sit in RAM: the program that started them
///     is gone, and they have no window, no network connection and no work. Windows has no such
///     notion, and plenty of healthy programs outlive their starter, so every rule has to hold and
///     the owner decides what ends. Keeps the CPU time of earlier looks to tell who is idle.
/// </summary>
/// <param name="sessionId">The owner's sign-in session; services live in another one.</param>
/// <param name="windowsFolder">Programs in it belong to Windows and are left alone.</param>
public sealed class OrphanFinder(int sessionId, string windowsFolder)
{
    /// <summary>Younger ones may still be starting, such as the second step of an installer.</summary>
    public static TimeSpan MinAge { get; } = TimeSpan.FromMinutes(5);

    /// <summary>A timer that wakes up now and then stays under this share of one core.</summary>
    private const double IdleShare = 0.001;

    /// <summary>In the Windows folder, but what they run is the owner's: scripts and build tools.</summary>
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd",
        "powershell",
    };

    /// <summary>Comes with every console program and leaves with it.</summary>
    private const string ConsoleHost = "conhost";

    private sealed record Activity(TimeSpan CpuTime, DateTime SeenAt, DateTime IdleSince);

    private Dictionary<(int, DateTime), Activity> _seen = [];

    /// <summary>
    ///     Takes in a new look and returns the left-behind processes, largest first. Needs two
    ///     looks: a process seen for the first time counts as busy.
    /// </summary>
    /// <param name="startupPaths">Programs that start with Windows are meant to keep running.</param>
    public IReadOnlyList<OrphanProcess> Update(
        IReadOnlyList<ProcessFacts> processes,
        IReadOnlySet<string> startupPaths,
        DateTime now
    )
    {
        var before = _seen;
        _seen = processes.ToDictionary(Key, p => Track(before.GetValueOrDefault(Key(p)), p, now));

        var byId = processes.ToDictionary(p => p.Id);
        var children = processes
            .Where(p => ParentOf(p, byId) is not null)
            .ToLookup(p => p.ParentId);

        var found = new List<OrphanProcess>();
        foreach (var root in processes)
        {
            if (ParentOf(root, byId) is not null || now - root.StartedAt < MinAge)
                continue;

            var family = Family(root, children);
            if (
                !family.All(p =>
                    IsQuiet(p) && !startupPaths.Contains(p.Path!) && _seen[Key(p)].IdleSince < now
                )
            )
                continue;

            found.Add(
                new OrphanProcess(
                    root.Id,
                    root.Name,
                    root.Path,
                    root.StartedAt,
                    family.Sum(p => p.MemoryBytes),
                    family.Count,
                    family.Max(p => _seen[Key(p)].IdleSince)
                )
            );
        }
        return [.. found.OrderByDescending(o => o.MemoryBytes)];
    }

    /// <summary>Ends it and what it started, unless its id went to another process meanwhile.</summary>
    public static bool End(OrphanProcess orphan)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(orphan.Id);
            if (process.StartTime != orphan.StartedAt)
                return false;
        }
        catch (Exception ex)
            when (ex
                    is ArgumentException
                        or InvalidOperationException
                        or System.ComponentModel.Win32Exception
            )
        {
            return false;
        }
        return ProcessSampler.Kill(orphan.Id);
    }

    private static (int, DateTime) Key(ProcessFacts process) => (process.Id, process.StartedAt);

    private static Activity Track(Activity? before, ProcessFacts process, DateTime now)
    {
        var worked =
            before is null
            || (process.CpuTime - before.CpuTime) > (now - before.SeenAt) * IdleShare;
        return new Activity(process.CpuTime, now, worked ? now : before!.IdleSince);
    }

    /// <summary>Null when the starter is gone. One younger than its child only got the old id.</summary>
    private static ProcessFacts? ParentOf(
        ProcessFacts process,
        Dictionary<int, ProcessFacts> byId
    ) =>
        byId.TryGetValue(process.ParentId, out var parent)
        && parent.Id != process.Id
        && parent.StartedAt <= process.StartedAt
            ? parent
            : null;

    private static List<ProcessFacts> Family(ProcessFacts root, ILookup<int, ProcessFacts> children)
    {
        var family = new List<ProcessFacts> { root };
        for (var i = 0; i < family.Count; i++)
            family.AddRange(
                children[family[i].Id]
                    .Where(c => !c.Name.Equals(ConsoleHost, StringComparison.OrdinalIgnoreCase))
                    // Two processes made in the same instant could each look like the other's parent.
                    .Where(c => !family.Contains(c))
            );
        return family;
    }

    private bool IsQuiet(ProcessFacts process) =>
        process.SessionId == sessionId
        && !process.HasWindow
        && !process.IsConnected
        && ProcessControl.CanClose(process.Name)
        && process.Path is { } path
        && (Shells.Contains(process.Name) || !IsInside(path, windowsFolder));

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
