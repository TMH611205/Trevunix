using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Trevunix.Core.Common;
using Trevunix.Core.Monitoring;
using Trevunix.Core.Performance;
using Trevunix.Core.SystemInfo;
using Trevunix.Localization;
using Trevunix.Services;
using Wpf.Ui.Controls;

namespace Trevunix.ViewModels;

/// <summary>The "Free up resources" page: RAM, left-behind processes, CPU, GPU and game mode in one place.</summary>
public sealed class ResourcesViewModel : SectionPage
{
    public ResourcesViewModel(
        MemoryViewModel memory,
        OrphansViewModel orphans,
        GameBoosterViewModel booster
    )
    {
        Memory = memory;
        Booster = booster;
        Sections = [memory, orphans, Cpu, Gpu, booster];
        Selected = memory;
    }

    public MemoryViewModel Memory { get; }
    public GameBoosterViewModel Booster { get; }
    public CpuFreeViewModel Cpu { get; } = new();
    public GpuFreeViewModel Gpu { get; } = new();
    public IReadOnlyList<PageSection> Sections { get; }

    // The section list shows CPU and GPU use, so both keep reading that while the page is open.
    public override void OnShown()
    {
        base.OnShown();
        Cpu.Start();
        Gpu.Start();
    }

    public override void OnHidden()
    {
        base.OnHidden();
        Cpu.Stop();
        Gpu.Stop();
    }
}

/// <summary>Priorities Trevunix lowered, so they can be put back. Shared by the CPU and GPU sections.</summary>
internal static class LoweredPriorities
{
    private static readonly Dictionary<int, ProcessPriorityClass> Original = [];

    public static bool IsLowered(int id) => Original.ContainsKey(id);

    public static bool Lower(int id)
    {
        if (Original.ContainsKey(id))
            return true;
        if (ProcessControl.SetPriority(id, ProcessPriorityClass.BelowNormal) is not { } before)
            return false;
        Original[id] = before;
        return true;
    }

    public static void Restore(int id)
    {
        if (Original.Remove(id, out var before))
            ProcessControl.SetPriority(id, before);
    }

    public static int RestoreAll()
    {
        var ids = Original.Keys.ToList();
        foreach (var id in ids)
            Restore(id);
        return ids.Count;
    }

    public static int Count => Original.Count;
}

/// <summary>
///     One process. A row belongs to the same process for as long as it exists; only its numbers
///     change, so a click or an open question about it can never end up at another process.
/// </summary>
public sealed partial class ResourceRow(int id, string name, string? path) : ObservableObject
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public string Path { get; } = path ?? "";
    public bool IsProtected { get; } = ProcessControl.IsProtected(name);
    public bool CanAct => !IsProtected;
    public bool CanLower => !IsProtected && !IsLowered;
    public ImageSource? Icon => IconService.ForFile(path, () => OnPropertyChanged(nameof(Icon)));

    [ObservableProperty]
    private string _usage = "";

    [ObservableProperty]
    private long _memory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLower))]
    private bool _isLowered;
}

/// <summary>What the CPU and GPU sections share: the timer, the process rows and their actions.</summary>
public abstract partial class ProcessSection : PageSection
{
    private const int MaxRows = 15;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _sampling;

    protected ProcessSection(string key, SymbolRegular icon)
        : base(key, icon) => _timer.Tick += async (_, _) => await RefreshAsync();

    /// <summary>Processes are measured only while the section is open; otherwise just the total.</summary>
    protected bool IsOpen { get; private set; }

    public ObservableCollection<ResourceRow> Rows { get; } = [];

    public void Start()
    {
        _timer.Start();
        _ = RefreshAsync();
    }

    public void Stop() => _timer.Stop();

    public override void OnShown()
    {
        IsOpen = true;
        _ = RefreshAsync();
    }

    public override void OnHidden() => IsOpen = false;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FreeCommand))]
    private bool _isBusy;

    protected abstract Task SampleAsync();

    protected abstract Task FreeAsync();

    private async Task RefreshAsync()
    {
        if (_sampling)
            return;
        _sampling = true;
        try
        {
            await SampleAsync();
        }
        finally
        {
            _sampling = false;
        }
    }

    /// <summary>Shows the first processes of the list, busiest first, and leaves out Trevunix itself.</summary>
    protected void ShowRows(
        IEnumerable<(int Id, string Name, string? Path, double Percent, long Memory)> processes
    ) =>
        ListSync.Update(
            Rows,
            [.. processes.Where(p => p.Id != Environment.ProcessId).Take(MaxRows)],
            (row, p) => row.Id == p.Id && row.Name == p.Name,
            p => new ResourceRow(p.Id, p.Name, p.Path),
            (row, p) =>
            {
                row.Usage = p.Percent.ToString("0.0", Tr.Culture) + "%";
                row.Memory = p.Memory;
                row.IsLowered = LoweredPriorities.IsLowered(p.Id);
            }
        );

    private bool CanFree => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanFree))]
    private async Task Free()
    {
        IsBusy = true;
        try
        {
            await FreeAsync();
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task Lower(ResourceRow row)
    {
        Status = LoweredPriorities.Lower(row.Id)
            ? Tr.Format("Resources.Lowered", row.Name)
            : Tr.Format("Resources.LowerFailed", row.Name);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task Restore(ResourceRow row)
    {
        LoweredPriorities.Restore(row.Id);
        Status = Tr.Format("Resources.Restored", row.Name);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RestoreAll()
    {
        Status = Tr.Format("Resources.RestoredAll", LoweredPriorities.RestoreAll());
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task End(ResourceRow row)
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Tr.Get("Processes.Confirm.Title"),
            Tr.Format("Processes.Confirm.Message", row.Name, row.Id),
            Tr.Get("Processes.End")
        );
        if (!confirmed)
            return;

        Status = await Task.Run(() => ProcessSampler.Kill(row.Id))
            ? Tr.Format("Resources.Ended", row.Name)
            : Tr.Format("Processes.Failed", row.Name);
        await RefreshAsync();
    }
}

public sealed partial class CpuFreeViewModel()
    : ProcessSection("Cpu", SymbolRegular.DeveloperBoard24)
{
    private const double HogPercent = 5;

    private readonly SystemMonitor _monitor = new();
    private readonly ProcessSampler _sampler = new();
    private IReadOnlyList<ProcessSample> _last = [];

    [ObservableProperty]
    private double _cpuPercent;

    [ObservableProperty]
    private string _cpuText = "";

    [ObservableProperty]
    private string _cpuName = "";

    public override void OnShown()
    {
        base.OnShown();
        if (CpuName.Length == 0)
            _ = LoadNameAsync();
    }

    private async Task LoadNameAsync()
    {
        var info = await Task.Run(HardwareInfo.Read);
        CpuName = info.Cpu is { } cpu
            ? Tr.Format("Resources.CpuName", cpu.Name, cpu.Cores, cpu.Threads)
            : "";
    }

    protected override async Task SampleAsync()
    {
        CpuPercent = _monitor.SampleCpu();
        CpuText = CpuPercent.ToString("0", Tr.Culture) + "%";
        Badge = CpuText;
        if (!IsOpen)
            return;

        _last = await Task.Run(_sampler.Sample);
        ShowRows(
            _last
                .Where(s => s.Name != "Idle")
                .OrderByDescending(s => s.CpuPercent)
                .Select(s => (s.Id, s.Name, s.Path, s.CpuPercent, s.MemoryBytes))
        );
    }

    protected override Task FreeAsync()
    {
        var hogs = ProcessControl.PickCpuHogs(_last, HogPercent, Environment.ProcessId);
        var lowered = hogs.Count(h => LoweredPriorities.Lower(h.Id));
        Status =
            hogs.Count == 0
                ? Tr.Get("Resources.Cpu.Nothing")
                : Tr.Format(
                    "Resources.Cpu.Freed",
                    lowered,
                    string.Join(", ", hogs.Select(h => h.Name).Distinct())
                );
        return Task.CompletedTask;
    }
}

public sealed partial class GpuFreeViewModel() : ProcessSection("Gpu", SymbolRegular.Video24)
{
    private const double BusyPercent = 1;
    private const long BusyMemory = 100L * 1024 * 1024;

    private readonly GpuMonitor _monitor = new();
    private IReadOnlyList<GpuProcessSample> _last = [];
    private long _totalMemory;
    private bool _checked;

    [ObservableProperty]
    private bool _isSupported = true;

    [ObservableProperty]
    private double _gpuPercent;

    [ObservableProperty]
    private string _gpuText = "";

    [ObservableProperty]
    private string _gpuName = "";

    [ObservableProperty]
    private string _memoryText = "";

    [ObservableProperty]
    private double _memoryPercent;

    public override void OnShown()
    {
        base.OnShown();
        if (_totalMemory == 0)
            _ = LoadNameAsync();
    }

    private async Task LoadNameAsync()
    {
        var info = await Task.Run(HardwareInfo.Read);
        var gpu = info.Gpus.OrderByDescending(g => g.MemoryBytes).FirstOrDefault();
        GpuName = gpu?.Name ?? "";
        _totalMemory = gpu?.MemoryBytes ?? 0;
    }

    protected override async Task SampleAsync()
    {
        if (!_checked)
        {
            // The first look at Windows' performance counters takes about half a second.
            IsSupported = await Task.Run(() => GpuMonitor.IsAvailable);
            _checked = true;
        }
        if (!IsSupported)
            return;

        var sample = await Task.Run(_monitor.Sample);
        _last = sample.Processes;
        GpuPercent = sample.UsagePercent;
        GpuText = sample.UsagePercent.ToString("0", Tr.Culture) + "%";
        Badge = GpuText;
        MemoryPercent =
            _totalMemory > 0 ? Math.Min(100, 100d * sample.DedicatedBytes / _totalMemory) : 0;
        MemoryText =
            _totalMemory > 0
                ? Tr.Format(
                    "Resources.Gpu.Memory",
                    ByteSize.Format(sample.DedicatedBytes, Tr.Culture),
                    ByteSize.Format(_totalMemory, Tr.Culture)
                )
                : ByteSize.Format(sample.DedicatedBytes, Tr.Culture);
        if (!IsOpen)
            return;

        ShowRows(
            sample
                .Processes.Where(p =>
                    p.UsagePercent >= 0.1 || p.DedicatedBytes >= 16L * 1024 * 1024
                )
                .OrderByDescending(p => p.UsagePercent)
                .ThenByDescending(p => p.DedicatedBytes)
                .Select(p => (p.Id, p.Name, p.Path, p.UsagePercent, p.DedicatedBytes))
        );
    }

    /// <summary>
    ///     VRAM only comes back when the app holding it closes, so this closes background apps
    ///     using the GPU, after showing the owner exactly which ones.
    /// </summary>
    protected override async Task FreeAsync()
    {
        var targets = _last
            .Where(p =>
                p.Id != Environment.ProcessId
                && !ProcessControl.IsProtected(p.Name)
                && (p.UsagePercent >= BusyPercent || p.DedicatedBytes >= BusyMemory)
            )
            .OrderByDescending(p => p.DedicatedBytes)
            .ToList();

        if (targets.Count == 0)
        {
            Status = Tr.Get("Resources.Gpu.Nothing");
            return;
        }

        var list = string.Join(
            "\n",
            targets.Select(t =>
                $"• {t.Name} ({ByteSize.Format(t.DedicatedBytes, Tr.Culture)}, {t.UsagePercent.ToString("0", Tr.Culture)}%)"
            )
        );
        var confirmed = await Dialogs.ConfirmAsync(
            Tr.Get("Resources.Gpu.Confirm.Title"),
            Tr.Format("Resources.Gpu.Confirm.Message", list),
            Tr.Get("Resources.Gpu.Confirm.Primary")
        );
        if (!confirmed)
            return;

        var closed = await Task.Run(() => targets.Count(t => ProcessSampler.Kill(t.Id)));
        Status = Tr.Format("Resources.Gpu.Freed", closed, targets.Count);
    }
}
