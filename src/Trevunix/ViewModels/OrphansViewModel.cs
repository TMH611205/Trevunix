using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Trevunix.Core.Common;
using Trevunix.Core.Performance;
using Trevunix.Core.Settings;
using Trevunix.Localization;
using Trevunix.Services;
using Wpf.Ui.Controls;

namespace Trevunix.ViewModels;

public sealed class OrphanRow(OrphanProcess process) : ObservableObject
{
    public OrphanProcess Process { get; } = process;

    public string Name { get; } =
        process.Count > 1
            ? Tr.Format("Orphans.NameAndMore", process.Name, process.Count - 1)
            : process.Name;

    public string Path => Process.Path ?? "";

    public string StartedText { get; } =
        Tr.Format("Orphans.Started", process.StartedAt.ToString("g", Tr.Culture));

    public string MemoryText { get; } = ByteSize.Format(process.MemoryBytes, Tr.Culture);

    public ImageSource? Icon =>
        IconService.ForFile(Process.Path, () => OnPropertyChanged(nameof(Icon)));
}

public sealed record HolderRow(string Name, string Text);

/// <summary>
///     Left-behind processes on the resources page. Created with the main window, because it also
///     looks for them now and then while Trevunix sits in the tray. It only ever tells about them:
///     what ends is up to the owner.
/// </summary>
public sealed partial class OrphansViewModel : PageSection
{
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(10);

    /// <summary>The two looks of a scan are this far apart, to see who is working.</summary>
    private static readonly TimeSpan ScanGap = TimeSpan.FromSeconds(3);

    /// <summary>A notification is about processes this long idle, holding at least this much.</summary>
    private static readonly TimeSpan NoticeIdle = TimeSpan.FromMinutes(30);
    private const long NoticeBytes = 50L * 1024 * 1024;

    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly OrphanFinder _finder = ProcessLook.CreateFinder();
    private readonly DispatcherTimer _timer = new() { Interval = LookEvery };
    private readonly HashSet<(int, DateTime)> _noticed = [];

    public OrphansViewModel(AppSettings settings, SettingsStore store)
        : base("Orphans", SymbolRegular.PlugDisconnected24)
    {
        _settings = settings;
        _store = store;
        _notices = settings.OrphanNotices;
        _timer.Tick += async (_, _) => await LookInBackgroundAsync();
        _timer.IsEnabled = _notices;
    }

    /// <summary>Title and message about processes found while nobody was looking.</summary>
    public event Action<string, string>? Noticed;

    public ObservableCollection<OrphanRow> Rows { get; } = [];

    public ObservableCollection<HolderRow> Holders { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(EndCommand), nameof(EndAllCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _notices;

    partial void OnNoticesChanged(bool value)
    {
        _timer.IsEnabled = value;
        _settings.OrphanNotices = value;
        _store.TrySave(_settings);
    }

    private bool CanRun => !IsBusy;

    private bool CanEndAll => !IsBusy && Rows.Count > 0;

    public override void OnShown()
    {
        if (ScanCommand.CanExecute(null))
            ScanCommand.Execute(null);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ScanAsync()
    {
        IsBusy = true;
        Summary = Tr.Get("Orphans.Scanning");
        try
        {
            var holders = Task.Run(() => FinishedHandles.Find());
            await Task.Run(Look);
            await Task.Delay(ScanGap);
            Show(await Task.Run(Look));

            Holders.Clear();
            foreach (var h in await holders)
                Holders.Add(
                    new HolderRow(h.Name, Tr.Format("Orphans.Holder", h.Processes, h.Threads))
                );
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task End(OrphanRow row) => EndAsync([row]);

    [RelayCommand(CanExecute = nameof(CanEndAll))]
    private Task EndAll() => EndAsync([.. Rows]);

    private async Task EndAsync(IReadOnlyList<OrphanRow> rows)
    {
        var confirmed = await Dialogs.ConfirmAsync(
            Tr.Get("Orphans.Confirm.Title"),
            Tr.Format(
                "Orphans.Confirm.Message",
                string.Join("\n", rows.Select(r => $"• {r.Name} ({r.MemoryText})"))
            ),
            Tr.Get("Processes.End")
        );
        if (!confirmed || IsBusy)
            return;

        IsBusy = true;
        try
        {
            var ended = await Task.Run(() => rows.Where(r => OrphanFinder.End(r.Process)).ToList());
            foreach (var row in ended)
                Rows.Remove(row);
            Status = Tr.Format(
                "Orphans.Ended",
                ended.Count,
                rows.Count,
                ByteSize.Format(ended.Sum(r => r.Process.MemoryBytes), Tr.Culture)
            );
            Summarize();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LookInBackgroundAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        try
        {
            var idleBefore = DateTime.Now - NoticeIdle;
            var news = (await Task.Run(Look))
                .Where(o => o.IdleSince <= idleBefore && !_noticed.Contains((o.Id, o.StartedAt)))
                .ToList();
            var memory = news.Sum(o => o.MemoryBytes);
            if (memory < NoticeBytes)
                return;

            foreach (var orphan in news)
                _noticed.Add((orphan.Id, orphan.StartedAt));
            Noticed?.Invoke(
                Tr.Get("Orphans.Notice.Title"),
                Tr.Format("Orphans.Notice", news.Count, ByteSize.Format(memory, Tr.Culture))
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    private IReadOnlyList<OrphanProcess> Look() =>
        _finder.Update(ProcessLook.Take(), ProcessLook.StartupPaths(), DateTime.Now);

    private void Show(IReadOnlyList<OrphanProcess> orphans)
    {
        Rows.Clear();
        foreach (var orphan in orphans)
            Rows.Add(new OrphanRow(orphan));
        Status = "";
        Summarize();
    }

    private void Summarize()
    {
        Summary =
            Rows.Count == 0
                ? Tr.Get("Orphans.None")
                : Tr.Format(
                    "Orphans.Found",
                    Rows.Count,
                    ByteSize.Format(Rows.Sum(r => r.Process.MemoryBytes), Tr.Culture)
                );
        Badge = Rows.Count == 0 ? "" : Rows.Count.ToString(Tr.Culture);
    }
}
