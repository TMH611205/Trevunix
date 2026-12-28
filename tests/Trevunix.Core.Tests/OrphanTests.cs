using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Trevunix.Core.Performance;

namespace Trevunix.Core.Tests;

public class OrphanTests
{
    private const int Session = 1;
    private const int Gone = 999;
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0);
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(3);
    private static readonly HashSet<string> NoStartup = new(StringComparer.OrdinalIgnoreCase);

    private static ProcessFacts Facts(int id, int parent = Gone, string name = "worker") =>
        new(
            id,
            parent,
            name,
            $@"C:\Apps\{name}.exe",
            Now.AddHours(-1).AddSeconds(id),
            TimeSpan.FromSeconds(8),
            100,
            Session,
            HasWindow: false,
            IsConnected: false
        );

    /// <summary>Two looks at the same processes, a few seconds apart.</summary>
    private static IReadOnlyList<OrphanProcess> Find(params ProcessFacts[] processes) =>
        Find(NoStartup, processes);

    private static IReadOnlyList<OrphanProcess> Find(
        HashSet<string> startup,
        params ProcessFacts[] processes
    )
    {
        var finder = new OrphanFinder(Session, @"C:\Windows");
        finder.Update(processes, startup, Now - Gap);
        return finder.Update(processes, startup, Now);
    }

    [Fact]
    public void Idle_process_without_its_starter_is_left_behind()
    {
        var orphan = Assert.Single(Find(Facts(8)));

        Assert.Equal(8, orphan.Id);
        Assert.Equal(Now - Gap, orphan.IdleSince);
    }

    [Fact]
    public void One_look_is_not_enough() =>
        Assert.Empty(new OrphanFinder(Session, @"C:\Windows").Update([Facts(8)], NoStartup, Now));

    [Fact]
    public void Process_with_a_living_starter_is_kept()
    {
        var starter = Facts(4) with { HasWindow = true };

        Assert.Empty(Find(starter, Facts(8, parent: 4)));
    }

    [Fact]
    public void Starter_id_taken_by_a_younger_process_counts_as_gone()
    {
        var younger = Facts(4) with { HasWindow = true, StartedAt = Now.AddMinutes(-1) };

        Assert.Equal([8], Find(younger, Facts(8, parent: 4)).Select(o => o.Id));
    }

    public static TheoryData<string, ProcessFacts> InUse =>
        new()
        {
            { "window", Facts(8) with { HasWindow = true } },
            { "network", Facts(8) with { IsConnected = true } },
            { "service or other user", Facts(8) with { SessionId = 0 } },
            { "just started", Facts(8) with { StartedAt = Now.AddMinutes(-1) } },
            { "unreadable", Facts(8) with { Path = null } },
            { "part of Windows", Facts(8) with { Path = @"C:\WINDOWS\System32\worker.exe" } },
            { "protected", Facts(8, name: "sihost") },
        };

    [Theory]
    [MemberData(nameof(InUse), DisableDiscoveryEnumeration = true)]
    public void Anything_that_may_be_in_use_is_kept(string why, ProcessFacts process) =>
        Assert.True(Find(process).Count == 0, why);

    [Fact]
    public void Program_that_starts_with_Windows_is_kept() =>
        Assert.Empty(
            Find(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"c:\apps\WORKER.exe" },
                Facts(8)
            )
        );

    [Fact]
    public void Working_process_is_kept_and_its_idle_time_starts_over()
    {
        var finder = new OrphanFinder(Session, @"C:\Windows");
        var process = Facts(8);
        finder.Update([process], NoStartup, Now.AddMinutes(-20));
        process = process with { CpuTime = process.CpuTime + TimeSpan.FromSeconds(1) };
        Assert.Empty(finder.Update([process], NoStartup, Now.AddMinutes(-10)));

        // A timer that ticks now and then is not work.
        process = process with
        {
            CpuTime = process.CpuTime + TimeSpan.FromMilliseconds(100),
        };
        var orphan = Assert.Single(finder.Update([process], NoStartup, Now));

        Assert.Equal(Now.AddMinutes(-10), orphan.IdleSince);
    }

    [Fact]
    public void Script_and_what_it_started_count_as_one()
    {
        var shell = Facts(8, name: "cmd") with { Path = @"C:\Windows\System32\cmd.exe" };
        var console = Facts(12, parent: 8, name: "conhost");
        var child = Facts(16, parent: 8, name: "node");

        var orphan = Assert.Single(Find(shell, console, child));

        Assert.Equal((8, 2, 200), (orphan.Id, orphan.Count, orphan.MemoryBytes));
    }

    [Fact]
    public void Script_whose_child_is_in_use_is_kept() =>
        Assert.Empty(
            Find(Facts(8), Facts(12, parent: 8), Facts(16, parent: 12) with { IsConnected = true })
        );

    [Fact]
    public void Look_sees_this_process_and_its_network_use()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var all = ProcessLook.Take();
        var self = Assert.Single(all, p => p.Id == Environment.ProcessId);

        Assert.True(self.IsConnected);
        Assert.True(self.CpuTime > TimeSpan.Zero);
        Assert.InRange(self.StartedAt, DateTime.Now.AddHours(-1), DateTime.Now);
    }

    [Fact]
    public void End_checks_that_the_id_still_means_the_same_process()
    {
        using var child = Process.Start(
            new ProcessStartInfo("cmd.exe", "/c pause")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            }
        )!;
        try
        {
            var facts = Assert.Single(ProcessLook.Take(), p => p.Id == child.Id);
            Assert.Equal(Environment.ProcessId, facts.ParentId);
            var orphan = new OrphanProcess(
                facts.Id,
                facts.Name,
                facts.Path,
                facts.StartedAt,
                facts.MemoryBytes,
                1,
                Now
            );

            Assert.False(OrphanFinder.End(orphan with { StartedAt = Now.AddYears(-1) }));
            Assert.False(child.HasExited);
            Assert.True(OrphanFinder.End(orphan));
            Assert.True(child.WaitForExit(5000));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>The whole way on real processes: found while idle, then ended.</summary>
    [Fact]
    public async Task Real_process_whose_starter_left_is_found_and_ended()
    {
        // The outer cmd leaves at once; the inner one waits for a key that never comes.
        using var starter = Process.Start(
            new ProcessStartInfo("cmd.exe", "/c start /b cmd /c pause")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            }
        )!;
        Assert.True(starter.WaitForExit(10_000));
        // Starting up is work too.
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        var first = ProcessLook.Take();
        var left = Assert.Single(first, p => p.ParentId == starter.Id && p.Name == "cmd");
        try
        {
            // Looked at from later on, or it would be too young.
            var later = DateTime.Now + OrphanFinder.MinAge;
            var finder = ProcessLook.CreateFinder();
            finder.Update(first, NoStartup, later);
            await Task.Delay(Gap, TestContext.Current.CancellationToken);

            var found = finder.Update(ProcessLook.Take(), NoStartup, later + Gap);

            var orphan = Assert.Single(found, o => o.Id == left.Id);
            Assert.True(OrphanFinder.End(orphan));
            Assert.DoesNotContain(ProcessLook.Take(), p => p.Id == left.Id);
        }
        finally
        {
            Core.Monitoring.ProcessSampler.Kill(left.Id);
        }
    }

    [Fact]
    public void Owners_are_the_last_field_of_each_row()
    {
        // Two rows of 12 bytes, as in the UDP table, and a count that promises one more.
        int[] table = [3, 0, 53, 700, 0, 68, 900];
        var bytes = new byte[table.Length * sizeof(int)];
        Buffer.BlockCopy(table, 0, bytes, 0, bytes.Length);

        Assert.Equal([700, 900], ProcessLook.OwnersIn(bytes, 12));
        Assert.Empty(ProcessLook.OwnersIn([], 12));
    }

    [Fact]
    public void Finished_handles_are_counted_per_holder_and_once_per_object()
    {
        const int self = 40;
        FinishedHandles.HandleEntry[] handles =
        [
            Handle(0xA, self, 1),
            Handle(0xB, self, 2),
            Handle(0xC, self, 3), // still running, so not opened as finished
            Handle(0xA, 80, 1),
            Handle(0xA, 80, 2),
            Handle(0xB, 80, 3),
            Handle(0xC, 80, 4),
            Handle(0xB, 84, 1),
            Handle(0, 88, 1),
        ];
        var opened = new Dictionary<nint, bool> { [1] = false, [2] = true };

        Assert.Equal(
            [(80, 1, 1), (84, 0, 1)],
            FinishedHandles.Count(handles, self, opened).OrderBy(h => h.Id)
        );
    }

    [Fact]
    public void Finding_finished_handles_works_on_this_machine() =>
        Assert.All(FinishedHandles.Find(), h => Assert.True(h.Total >= 50));

    [Fact]
    public async Task Program_that_keeps_ended_processes_is_named_WhenElevated()
    {
        Admin.SkipIfNotElevated();
        const int kept = 5;
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(
            $"$i = New-Object Diagnostics.ProcessStartInfo 'cmd.exe', '/c exit'; "
                + "$i.UseShellExecute = $false; "
                + $"$keep = 1..{kept} | ForEach-Object {{ $p = [Diagnostics.Process]::Start($i); "
                + "$null = $p.Handle; $p.WaitForExit(); $p }; 'ready'; Start-Sleep 120"
        );
        using var holder = Process.Start(info)!;
        try
        {
            var ready = await holder
                .StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.Equal("ready", ready);

            var found = Assert.Single(FinishedHandles.Find(kept), h => h.Id == holder.Id);

            Assert.Equal("powershell", found.Name);
            Assert.True(found.Processes >= kept);
        }
        finally
        {
            holder.Kill();
        }
    }

    private static FinishedHandles.HandleEntry Handle(nint target, nint process, nint value) =>
        new()
        {
            Object = target,
            ProcessId = process,
            Value = value,
        };
}
