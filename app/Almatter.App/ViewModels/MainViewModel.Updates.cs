using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Almatter.App.Interop;
using Almatter.App.Localization;

namespace Almatter.App.ViewModels;

/// <summary>
/// "A newer version is out": a banner above the conversation, and a switch
/// plus a "check now" button in the settings. The asking is done by the core
/// (see almatter-core's updates.rs), through the same guarded client as link
/// previews, so the app loads no second network stack for it.
///
/// On Windows, in an installed copy, the core then downloads the new
/// installer in the background and checks its Ed25519 signature; once that
/// passes, the banner offers "Restart to update", which checks the file once
/// more, runs it silently and quits — the installer starts Almatter again.
/// On Linux, in a copy started from its AppImage, the same click puts the
/// new AppImage in place of the running one and starts it (AppImageUpdate).
/// Nothing is installed without that click. Anywhere else, or when any step
/// fails, the banner's button opens the release's page on GitHub as before.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Asks the window to close, which quits the app, so the installer can replace its files.</summary>
    public event EventHandler? QuitForUpdateRequested;

    /// <summary>
    /// Only a copy installed by the installer updates itself: one run from a
    /// build folder (a developer's) would install over the real one. The
    /// installer always puts Almatter in %LOCALAPPDATA%\Programs\Almatter.
    /// On Linux, a copy started from its AppImage replaces that file.
    /// </summary>
    private static readonly bool CanInstallUpdates =
        (OperatingSystem.IsWindows() && IsInstalledCopy())
        || (OperatingSystem.IsLinux() && Services.AppImageUpdate.Running is not null);

    private static bool IsInstalledCopy()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        var installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Almatter");
        return exeDir is not null && string.Equals(Path.GetFullPath(exeDir).TrimEnd('\\'), Path.GetFullPath(installDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The version whose installer is downloaded and checked. Null while there is none.</summary>
    private string? _readyUpdateVersion;

    /// <summary>The version being downloaded, so two checks don't fetch it twice.</summary>
    private string? _downloadingUpdateVersion;

    private bool _isRestartingForUpdate;

    /// <summary>Set when the installer could not be run after all: the banner goes back to the GitHub page.</summary>
    private bool _updateInstallFailed;

    /// <summary>The banner offers "Restart to update" rather than "View on GitHub".</summary>
    public bool IsUpdateReady => AvailableUpdate is { } update && update.Version == _readyUpdateVersion && !_updateInstallFailed;

    public bool IsUpdateNotReady => !IsUpdateReady;

    public string UpdateRestartText => _isRestartingForUpdate ? Loc.S.UpdateRestarting : Loc.S.UpdateRestart;

    public bool CanRestartToUpdate => !_isRestartingForUpdate;

    private void RefreshUpdateReadiness()
    {
        OnPropertyChanged(nameof(IsUpdateReady));
        OnPropertyChanged(nameof(IsUpdateNotReady));
        OnPropertyChanged(nameof(UpdateBannerTitle));
        OnPropertyChanged(nameof(UpdateBannerDetail));
        OnPropertyChanged(nameof(UpdateRestartText));
        OnPropertyChanged(nameof(CanRestartToUpdate));
        OnPropertyChanged(nameof(UpdateCheckStatusText));
        OnPropertyChanged(nameof(HasUpdateCheckStatus));
        OnPropertyChanged(nameof(HasUpdateInstallFailed));
        OnPropertyChanged(nameof(UpdateInstallFailedText));
    }

    partial void OnAvailableUpdateChanged(NewerReleaseDto? value)
    {
        RefreshUpdateReadiness();
        if (value is not null)
        {
            _ = DownloadUpdateInBackgroundAsync(value.Version);
        }
    }

    /// <summary>
    /// Fetches and checks the installer while the banner says "available";
    /// once it passes, the banner says "ready". A failure is only logged:
    /// the banner keeps offering the GitHub page, and the next check tries
    /// again.
    /// </summary>
    private async Task DownloadUpdateInBackgroundAsync(string version)
    {
        if (!CanInstallUpdates || version == _readyUpdateVersion || version == _downloadingUpdateVersion)
        {
            return;
        }
        _downloadingUpdateVersion = version;
        try
        {
            await _service.DownloadUpdateAsync(version);
            _readyUpdateVersion = version;
            _updateInstallFailed = false;
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLogger.Write($"update: download of {version} failed", ex.Message);
        }
        finally
        {
            _downloadingUpdateVersion = null;
            RefreshUpdateReadiness();
        }
    }

    [RelayCommand]
    private async Task RestartToUpdate()
    {
        if (AvailableUpdate is not { } update || !IsUpdateReady || _isRestartingForUpdate)
        {
            return;
        }
        _isRestartingForUpdate = true;
        RefreshUpdateReadiness();
        try
        {
            // Checked again now rather than trusted from the download: this
            // path is about to be run.
            var installer = await _service.DownloadUpdateAsync(update.Version);
            if (OperatingSystem.IsLinux())
            {
                // The new AppImage replaces this one and is started at once;
                // it waits for this copy to close (Program.Main).
                Services.AppImageUpdate.InstallAndRestart(installer);
                QuitForUpdateRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            var start = new ProcessStartInfo(installer) { UseShellExecute = false };
            // Progress window only, no questions; /AUTOUPDATE=1 has the
            // installer start Almatter again at the end (Almatter.iss).
            foreach (var argument in new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/AUTOUPDATE=1" })
            {
                start.ArgumentList.Add(argument);
            }
            using (Process.Start(start) ?? throw new InvalidOperationException("the installer did not start"))
            {
            }
            QuitForUpdateRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLogger.Write($"update: installing {update.Version} failed", ex.Message);
            _updateInstallFailed = true;
            _isRestartingForUpdate = false;
            RefreshUpdateReadiness();
        }
    }
    /// <summary>Long enough after startup not to compete with loading the channels.</summary>
    private static readonly TimeSpan FirstUpdateCheckDelay = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(24);

    /// <summary>"0.14.0" — the version the project file sets, without .NET's fourth number.</summary>
    public string AppVersion { get; } = typeof(MainViewModel).Assembly.GetName().Version is { } v
        ? $"{v.Major}.{v.Minor}.{v.Build}"
        : "0.0.0";

    /// <summary>What the banner offers. Null: no banner.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateBanner), nameof(UpdateBannerTitle),
        nameof(UpdateCheckStatusText), nameof(HasUpdateCheckStatus), nameof(ShowUpdateCheckLink))]
    public partial NewerReleaseDto? AvailableUpdate { get; set; }

    public bool ShowUpdateBanner => AvailableUpdate is not null;

    public string UpdateBannerTitle => AvailableUpdate is not { } update ? ""
        : IsUpdateReady ? Loc.S.UpdateReady(update.Version)
        : Loc.S.UpdateAvailable(update.Version);

    public string UpdateBannerDetail => Loc.S.UpdateYouHave(AppVersion);

    /// <summary>
    /// The installer could not be run after all. Shown on a line of its own,
    /// in the alert colour, in the banner and the settings: in the banner's
    /// ink it read as one more line of news, and the click seemed to do nothing.
    /// </summary>
    public bool HasUpdateInstallFailed => _updateInstallFailed && AvailableUpdate is not null;

    public string UpdateInstallFailedText => HasUpdateInstallFailed ? Loc.S.UpdateInstallFailed : "";

    public string InstalledVersionText => Loc.S.InstalledVersion(AppVersion);

    private enum UpdateCheckOutcome { None, Checking, UpToDate, Failed, Found }

    private UpdateCheckOutcome _updateCheckOutcome;

    /// <summary>
    /// The line under "Vérifier maintenant": a check the user asked for, or,
    /// whenever the banner is up, the banner's own news ("disponible", then
    /// "prête"). Empty otherwise.
    /// </summary>
    public string UpdateCheckStatusText => _updateCheckOutcome switch
    {
        UpdateCheckOutcome.Checking => Loc.S.UpdateChecking,
        _ when AvailableUpdate is not null => UpdateBannerTitle,
        UpdateCheckOutcome.UpToDate => Loc.S.UpdateUpToDate,
        UpdateCheckOutcome.Failed => Loc.S.UpdateCheckFailed,
        _ => "",
    };

    public bool HasUpdateCheckStatus => UpdateCheckStatusText.Length > 0;

    /// <summary>
    /// The banner's buttons, repeated under that line so that an update can
    /// be installed from the settings without going back to the main
    /// window. They go with the banner: skipping or closing it there takes
    /// them away here too.
    /// </summary>
    public bool ShowUpdateCheckLink => AvailableUpdate is not null && _updateCheckOutcome != UpdateCheckOutcome.Checking;

    /// <summary>The version whose banner was closed with the cross: hidden until the next launch, or until a later version.</summary>
    private string? _updateDismissedVersion;

    private bool _isCheckingForUpdate;

    /// <summary>Started with the polling loop, stopped with it on sign-out.</summary>
    private void StartUpdateCheckLoop(CancellationToken cancellationToken) =>
        Dispatcher.UIThread.Post(() => _ = RunUpdateCheckLoopAsync(cancellationToken));

    /// <summary>Runs on the UI thread; the core call itself goes off it (MattermostService).</summary>
    private async Task RunUpdateCheckLoopAsync(CancellationToken cancellationToken)
    {
        var delay = FirstUpdateCheckDelay;
        while (true)
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = UpdateCheckInterval;
            // Read each time round, so switching it off stops the next check
            // without having to stop the loop.
            if (Settings.CheckForUpdates)
            {
                await CheckForUpdateAsync(askedByUser: false);
            }
        }
    }

    private async Task CheckForUpdateAsync(bool askedByUser)
    {
        if (_isCheckingForUpdate)
        {
            return;
        }
        _isCheckingForUpdate = true;
        if (askedByUser)
        {
            SetUpdateCheckOutcome(UpdateCheckOutcome.Checking);
        }

        try
        {
            var newer = await _service.CheckForUpdateAsync(AppVersion);
            if (newer is null)
            {
                AvailableUpdate = null;
                if (askedByUser)
                {
                    SetUpdateCheckOutcome(UpdateCheckOutcome.UpToDate);
                }
            }
            else if (askedByUser)
            {
                // Asked for in so many words: shown even if skipped or closed before.
                AvailableUpdate = newer;
                SetUpdateCheckOutcome(UpdateCheckOutcome.Found);
            }
            else if (newer.Version != Settings.SkippedUpdateVersion && newer.Version != _updateDismissedVersion)
            {
                AvailableUpdate = newer;
            }
        }
        catch
        {
            // GitHub unreachable or answering oddly. Unasked, that is not
            // worth interrupting anyone for: tomorrow's check will tell.
            if (askedByUser)
            {
                SetUpdateCheckOutcome(UpdateCheckOutcome.Failed);
            }
        }
        finally
        {
            _isCheckingForUpdate = false;
        }
    }

    private void SetUpdateCheckOutcome(UpdateCheckOutcome outcome)
    {
        _updateCheckOutcome = outcome;
        OnPropertyChanged(nameof(UpdateCheckStatusText));
        OnPropertyChanged(nameof(HasUpdateCheckStatus));
        OnPropertyChanged(nameof(ShowUpdateCheckLink));
    }

    /// <summary>Switched on: check straight away rather than tomorrow. Switched off: the banner goes too.</summary>
    private void OnCheckForUpdatesSettingChanged()
    {
        if (Settings.CheckForUpdates)
        {
            _ = CheckForUpdateAsync(askedByUser: false);
        }
        else
        {
            AvailableUpdate = null;
        }
    }

    /// <summary>Rewords what is on screen in the new interface language.</summary>
    private void RefreshUpdateTexts()
    {
        OnPropertyChanged(nameof(UpdateBannerTitle));
        OnPropertyChanged(nameof(UpdateBannerDetail));
        OnPropertyChanged(nameof(InstalledVersionText));
        OnPropertyChanged(nameof(UpdateCheckStatusText));
        OnPropertyChanged(nameof(UpdateRestartText));
        OnPropertyChanged(nameof(UpdateInstallFailedText));
    }

    [RelayCommand]
    private void ToggleCheckForUpdates() => Settings.CheckForUpdates = !Settings.CheckForUpdates;

    [RelayCommand]
    private Task CheckForUpdatesNow() => CheckForUpdateAsync(askedByUser: true);

    [RelayCommand]
    private void OpenUpdatePage()
    {
        if (AvailableUpdate is { } update)
        {
            OpenInBrowser(update.Url);
        }
    }

    [RelayCommand]
    private void SkipUpdate()
    {
        if (AvailableUpdate is { } update)
        {
            Settings.SkippedUpdateVersion = update.Version;
        }
        AvailableUpdate = null;
    }

    [RelayCommand]
    private void DismissUpdate()
    {
        _updateDismissedVersion = AvailableUpdate?.Version;
        AvailableUpdate = null;
    }
}
