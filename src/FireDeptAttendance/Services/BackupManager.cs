using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FireDeptAttendance.Core;

namespace FireDeptAttendance.Services;

/// <summary>
/// App-side glue for <see cref="BackupService"/>: the automatic schedule (checked shortly after startup and
/// every 30 minutes), protective backups before risky operations, and a status line for the main window.
/// All backup work runs on a background thread; the core service guarantees only one runs at a time.
/// </summary>
public static class BackupManager
{
    private static DispatcherTimer? _timer;
    private static string? _version;
    private static bool _autoRunning;

    /// <summary>Short status for the status bar ("" = nothing to say).</summary>
    public static string StatusText { get; private set; } = "";
    /// <summary>True when <see cref="StatusText"/> is a warning (last backup failed / overdue / fallback used).</summary>
    public static bool StatusIsWarning { get; private set; }
    public static event Action? StatusChanged;

    public static string AppVersion => _version ??= UpdateService.CurrentVersion;

    public static BackupService CreateService() =>
        BackupService.FromSettings(AppPaths.DataDir, App.Settings, AppVersion);

    private static void SetStatus(string text, bool warning)
    {
        StatusText = text;
        StatusIsWarning = warning;
        StatusChanged?.Invoke();
    }

    /// <summary>Start the schedule (call once the main window has loaded).</summary>
    public static void Start()
    {
        RefreshStatus(startup: true);
        _timer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(30) };
        _timer.Tick += async (_, _) => await RunAutomaticIfDueAsync();
        _timer.Start();
        Application.Current.Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8)); // let the UI settle and the update check go first
            await RunAutomaticIfDueAsync();
        }, DispatcherPriority.Background);
    }

    /// <summary>Recompute the status line from the saved state; optionally warn once at startup.</summary>
    public static void RefreshStatus(bool startup = false)
    {
        try
        {
            var s = App.Settings;
            var st = BackupState.Load(AppPaths.DataDir);
            var interval = BackupService.ParseInterval(s.BackupInterval);
            var last = st.LastSuccessUtc is { } t ? $"Last backup {t.ToLocalTime():g}" : "No backup yet";
            if (st.LastError != null)
            {
                SetStatus($"⚠ Last backup failed — {st.LastError}", true);
                if (startup)
                    Ui.Warn("Backup problem",
                        $"The last backup attempt failed:\n\n{st.LastError}\n\n" +
                        "Open Data & Storage → Backups & Recovery to check the backup folder or make a backup now.");
            }
            else if (s.BackupEnabled && BackupService.IsOverdue(interval, st.LastAutoUtc ?? st.LastSuccessUtc, DateTime.UtcNow))
                SetStatus($"⚠ Backup overdue — {last}", true);
            else if (st.UsedFallback && st.FallbackReason != null)
                SetStatus($"⚠ Backups going to the default folder — {st.FallbackReason}", true);
            else if (!s.BackupEnabled)
                SetStatus($"Automatic backups off — {last}", false);
            else
                SetStatus(last, false);
        }
        catch (Exception) { SetStatus("", false); }
    }

    /// <summary>Run an automatic backup if one is due. Never throws, never blocks the UI.</summary>
    public static async Task RunAutomaticIfDueAsync()
    {
        if (_autoRunning) return;
        var s = App.Settings;
        if (s == null || !s.BackupEnabled) return;
        _autoRunning = true;
        try
        {
            var svc = CreateService();
            var st = svc.LoadState();
            if (!BackupService.IsDue(BackupService.ParseInterval(s.BackupInterval), st.LastAutoUtc, DateTime.UtcNow)) return;
            SetStatus("Backing up…", false);
            var r = await Task.Run(() => svc.Create(BackupType.Automatic, waitForOthers: false));
            ReportAutomatic(r);
        }
        catch (Exception ex) { SetStatus("⚠ Automatic backup failed — " + ex.Message, true); }
        finally { _autoRunning = false; }
    }

    private static void ReportAutomatic(BackupResult r)
    {
        RefreshStatus();
        if (r.Success && r.UsedFallback)
            SetStatus($"⚠ Backup saved to the default folder — {r.FallbackReason}", true);
        else if (r.Success && !r.Skipped)
            SetStatus($"Backed up {DateTime.Now:t} (verified)", false);
    }

    /// <summary>
    /// Make a protective backup before a risky operation. Returns true to go ahead. If the backup fails the user
    /// is asked whether to continue without it. The window is disabled (not frozen) while the backup runs.
    /// </summary>
    public static async Task<bool> ProtectAsync(Window? owner, BackupType type, string what)
    {
        BackupResult r;
        var prevCursor = owner?.Cursor;
        try
        {
            if (owner != null) { owner.IsEnabled = false; owner.Cursor = Cursors.Wait; }
            SetStatus($"Saving a {BackupService.TypeText(type)} backup…", false);
            var svc = CreateService();
            r = await Task.Run(() => svc.Create(type));
        }
        catch (Exception ex) { r = BackupResult.Fail(ex.Message); }
        finally
        {
            if (owner != null) { owner.IsEnabled = true; owner.Cursor = prevCursor; }
        }
        RefreshStatus();
        if (r.Success)
        {
            if (r.UsedFallback)
                SetStatus($"⚠ Backup saved to the default folder — {r.FallbackReason}", true);
            return true;
        }
        return Ui.Confirm("Backup failed",
            $"A safety backup could not be made before you {what}:\n\n{r.Error}\n\n" +
            "Continue anyway? (Choose No to cancel and check the backup folder in Data & Storage.)");
    }

    /// <summary>Synchronous variant for code paths that can't await (runs on a worker thread, waits for it).</summary>
    public static BackupResult ProtectBlocking(BackupType type)
    {
        try
        {
            var svc = CreateService();
            var r = Task.Run(() => svc.Create(type)).GetAwaiter().GetResult();
            Application.Current?.Dispatcher.BeginInvoke(() => RefreshStatus());
            return r;
        }
        catch (Exception ex) { return BackupResult.Fail(ex.Message); }
    }
}
