using Trevunix.Core.Cleanup;
using Trevunix.Core.Tweaks;

namespace Trevunix.Core.Maintenance;

/// <param name="NeedsRestart">Some change shows only after Explorer or the PC restarts.</param>
public sealed record TweakBatchResult(int Applied, int Failed, bool NeedsRestart);

/// <summary>
///     The safe, hands-off parts of Trevunix in one place, shared by the one-click optimize on
///     the home page and the scheduled cleanup: the cleanup targets that are on by default
///     (never the Recycle Bin, which may hold something the owner still wants, and no Event
///     Viewer logs when the owner keeps those) and the recommended tweaks.
/// </summary>
public static class QuickMaintenance
{
    /// <param name="keepEventLogs"><see cref="Settings.AppSettings.KeepEventLogs"/>.</param>
    public static IReadOnlyList<CleanupTarget> CleanupTargets(bool keepEventLogs) =>
        CleanupCatalog
            .All.Where(t => t.SelectedByDefault && !t.IsRecycleBin)
            .Where(t => !keepEventLogs || t.EventLogs is null)
            .ToList();

    public static async Task<CleanupResult> CleanAsync(
        CleanupEngine engine,
        bool keepEventLogs,
        CancellationToken cancellationToken = default
    )
    {
        var scans = await engine.ScanAsync(CleanupTargets(keepEventLogs), cancellationToken);
        return await engine.CleanAsync(scans, cancellationToken: cancellationToken);
    }

    /// <summary>Recommended tweaks for this Windows build that are not fully applied yet.</summary>
    public static IReadOnlyList<Tweak> PendingTweaks(TweakEngine engine) =>
        TweakCatalog
            .All.Where(t => t.Risk == TweakRisk.Recommended && t.IsSupported)
            .Where(t => engine.GetStatus(t) != TweakStatus.Applied)
            .ToList();

    public static TweakBatchResult ApplyTweaks(TweakEngine engine, IEnumerable<Tweak> tweaks)
    {
        int applied = 0,
            failed = 0;
        var restart = false;
        foreach (var tweak in tweaks)
        {
            if (engine.Apply(tweak).Success)
                applied++;
            else
                failed++;
            restart |= tweak.After != TweakAfter.Nothing;
        }
        return new TweakBatchResult(applied, failed, restart);
    }
}
