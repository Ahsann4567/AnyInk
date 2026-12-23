using System.Diagnostics;
using System.IO;
using System.Windows;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// In-app updating: silent background check shortly after startup, manual
/// "Check for updates" in the About dialog, non-blocking banner (hidden in
/// fullscreen, reappears after), download with progress + cancel, then the
/// downloaded exe itself runs once as a detached swap helper
/// ("--apply-update", no PowerShell) and relaunches. Annotations are
/// autosaved and the session journal is marked RestoreAfterUpdate
/// before exit, so the relaunched app silently reopens the same
/// tabs (library, project and blank) with no crash prompt.
/// </summary>
public partial class MainWindow
{
    private UpdateInfo? _pendingUpdate;
    private string? _downloadedUpdatePath;
    private CancellationTokenSource? _downloadCts;
    private bool _updateDownloadRunning; // single-flight download guard
    private bool _updateCheckRunning;
    private bool _updateBannerWanted; // re-show after fullscreen

    private void InitUpdate()
    {
        string version = "v" + UpdateService.CurrentVersion;
        StartVersionText.Text = $"Free and open source (MIT) · by AhsAn · {version}";
        if (AboutVersionText != null) AboutVersionText.Text = "Version " + UpdateService.CurrentVersion;
        if (AboutUpdateStatus != null)
            AboutUpdateStatus.Text = $"Current version {version}";

        // Clear update leftovers (partial downloads, the applied
        // download the helper could not delete while running from
        // it, any old PowerShell helper script) off the UI thread.
        _ = Task.Run(() =>
        {
            try
            {
                UpdateService.CleanupStaleDownloads(
                    UpdateService.UpdatesDir, UpdateService.CurrentVersion);
            }
            catch (Exception ex) { ErrorLog.Append(ex, "UpdateCleanup"); }
        });

        // Automatic check once, a few seconds after startup, fully silent:
        // offline or any failure simply shows nothing.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
                if (_closing) return;
                var result = await UpdateService.CheckAsync();
                if (_closing || result.Status != UpdateCheckStatus.UpdateAvailable ||
                    result.Info == null) return;
                var dismissed = UpdateService.LoadDismissedVersion(UpdateService.AppDataDir);
                if (!UpdateService.ShouldShowBanner(result.Info, UpdateService.CurrentVersion, dismissed))
                    return;
                var info = result.Info;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!_closing) ShowUpdateBanner(info);
                });
            }
            catch (Exception ex)
            {
                // Silent for the user, but never invisible to us.
                ErrorLog.Append(ex, "AutoUpdateCheck");
            }
        });
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCheckRunning || _closing) return;
        _updateCheckRunning = true;
        if (AboutCheckUpdatesBtn != null) AboutCheckUpdatesBtn.IsEnabled = false;
        if (AboutUpdateStatus != null) AboutUpdateStatus.Text = "Checking for updates...";
        try
        {
            var result = await UpdateService.CheckAsync();
            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when result.Info != null:
                    // Manual check ignores the dismissed version.
                    if (AboutUpdateStatus != null)
                        AboutUpdateStatus.Text = $"New version v{result.Info.Version} available — see the update banner.";
                    ShowUpdateBanner(result.Info);
                    break;
                case UpdateCheckStatus.NoAsset:
                    if (MessageBox.Show(this,
                            $"A new version (v{result.LatestVersion}) is available, but it has " +
                            "no downloadable AnyInk.exe.\n\nOpen the GitHub release page?",
                            "AnyInk update", MessageBoxButton.YesNo,
                            MessageBoxImage.Information) == MessageBoxResult.Yes)
                        OpenInBrowser(result.ReleasePageUrl ?? UpdateService.ReleasesPageUrl);
                    break;
                case UpdateCheckStatus.UpToDate:
                    if (AboutUpdateStatus != null)
                        AboutUpdateStatus.Text =
                            $"You are up to date — v{UpdateService.CurrentVersion} is the latest. সর্বশেষ version-ই চলছে।";
                    break;
                default:
                    if (AboutUpdateStatus != null)
                        AboutUpdateStatus.Text =
                            UpdateService.FailureMessage(result.Failure);
                    break;
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ManualUpdateCheck");
            if (!_closing && AboutUpdateStatus != null)
                AboutUpdateStatus.Text = "Could not check for updates. " + ex.Message;
        }
        finally
        {
            _updateCheckRunning = false;
            if (!_closing && AboutCheckUpdatesBtn != null) AboutCheckUpdatesBtn.IsEnabled = true;
        }
    }

    // ----- Banner states -----

    private void ShowUpdateBanner(UpdateInfo? info)
    {
        if (info == null || _closing) return;
        if (_updateDownloadRunning)
        {
            // A download is already in flight (e.g. manual check from
            // About): keep its banner/progress, don't reset state.
            _updateBannerWanted = true;
            if (!_fullscreen) UpdateBanner.Visibility = Visibility.Visible;
            return;
        }
        _pendingUpdate = info;
        _downloadedUpdatePath = null;
        UpdateBannerText.Text =
            $"নতুন version v{info.Version} এসেছে — এখনই update করবেন? " +
            $"(current v{UpdateService.CurrentVersion})";
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateNowBtn.Visibility = Visibility.Visible;
        UpdateNowBtn.Content = "Update now";
        UpdateCancelBtn.Visibility = Visibility.Collapsed;
        UpdateLaterBtn.Visibility = Visibility.Visible;
        _updateBannerWanted = true;
        UpdateBanner.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HideUpdateBanner()
    {
        _updateBannerWanted = false;
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    /// <summary>Called when leaving fullscreen so a pending banner reappears.</summary>
    private void RestoreUpdateBanner()
    {
        if (_updateBannerWanted && _pendingUpdate != null)
            UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        // Remember the dismissed version so it does not nag every launch;
        // a still-newer release will show again. (After download, "Later"
        // only hides it for this session and keeps the downloaded file.)
        if (_pendingUpdate != null && _downloadedUpdatePath == null)
            UpdateService.SaveDismissedVersion(UpdateService.AppDataDir, _pendingUpdate.Version);
        HideUpdateBanner();
    }

    private void UpdateCancel_Click(object sender, RoutedEventArgs e) => _downloadCts?.Cancel();

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null || _closing) return;

        if (_downloadedUpdatePath != null)
        {
            RestartForUpdate();
            return;
        }

        if (_updateDownloadRunning) return; // single-flight
        _updateDownloadRunning = true;
        var info = _pendingUpdate;
        _downloadCts = new CancellationTokenSource();
        var cts = _downloadCts;
        UpdateNowBtn.Visibility = Visibility.Collapsed;
        UpdateLaterBtn.Visibility = Visibility.Collapsed;
        UpdateCancelBtn.Visibility = Visibility.Visible;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;
        UpdateBannerText.Text = $"Downloading v{info.Version}... 0%";
        try
        {
            var progress = new Progress<int>(pct =>
            {
                if (_closing) return;
                UpdateProgress.Value = pct;
                UpdateBannerText.Text = $"Downloading v{info.Version}... {pct}%";
            });
            _downloadedUpdatePath = await UpdateService.DownloadAsync(
                info, UpdateService.UpdatesDir, progress, cts.Token);
            if (_closing) return;

            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateCancelBtn.Visibility = Visibility.Collapsed;
            UpdateBannerText.Text =
                $"Download complete — restart now to update to v{info.Version}?";
            UpdateNowBtn.Content = "Restart now";
            UpdateNowBtn.Visibility = Visibility.Visible;
            UpdateLaterBtn.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            if (!_closing) ShowUpdateBanner(info); // back to "Update now" state
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "UpdateDownload");
            if (_closing) return;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateCancelBtn.Visibility = Visibility.Collapsed;
            UpdateBannerText.Text = "Update download failed: " + ex.Message;
            UpdateNowBtn.Content = "Try again";
            UpdateNowBtn.Visibility = Visibility.Visible;
            UpdateLaterBtn.Visibility = Visibility.Visible;
        }
        finally
        {
            _updateDownloadRunning = false;
            if (ReferenceEquals(_downloadCts, cts)) _downloadCts = null;
            cts.Dispose();
        }
    }

    // ----- Replace + relaunch -----

    /// <summary>
    /// Restart-to-update, bulletproofed after the v0.2.2 → v0.2.3 crash:
    /// every step is guarded and logged; any failure shows a clear message
    /// with the manual-download fallback instead of the generic crash
    /// dialog, and the app keeps running with annotations autosaved.
    /// </summary>
    private void RestartForUpdate()
    {
        var info = _pendingUpdate;
        string? downloaded = _downloadedUpdatePath;
        if (info == null || downloaded == null || _closing) return;

        string step = "checking the downloaded file";
        try
        {
            if (!File.Exists(downloaded) || !UpdateService.IsMzFile(downloaded) ||
                (info.Sha256Digest != null &&
                 !UpdateService.Sha256MatchesFile(downloaded, info.Sha256Digest)))
            {
                // Downloaded file vanished/corrupt (cleaner/antivirus):
                // offer re-download instead of failing in the helper.
                _downloadedUpdatePath = null;
                ShowUpdateBanner(info);
                return;
            }

            step = "checking the app folder";
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) ||
                !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !IsDirectoryWritable(Path.GetDirectoryName(exePath)))
            {
                // E.g. installed under Program Files without admin rights.
                ShowUpdateFallback(info, downloaded,
                    "AnyInk cannot replace its own file here (the folder is not writable).");
                return;
            }

            step = "autosaving annotations";
            try { SaveCurrentSync(); }
            catch (Exception ex) { ErrorLog.Append(ex, "RestartForUpdate:autosave"); }
            // Background tabs too: their ink was autosaved when they
            // were switched away from, but an update restart is the
            // one moment to re-verify every tab before exit.
            try
            {
                CaptureActiveTab();
                foreach (var tab in _tabs.ToList())
                    SaveTabAutosave(tab);
            }
            catch (Exception ex) { ErrorLog.Append(ex, "RestartForUpdate:tab-autosave"); }

            step = "saving the session";
            // Not a clean shutdown: journal every open tab with
            // RestoreAfterUpdate so the new version reopens them
            // silently. If the helper never relaunches, the next
            // manual start still restores instead of losing tabs.
            try { SaveSession(cleanShutdown: false, restoreAfterUpdate: true); }
            catch (Exception ex) { ErrorLog.Append(ex, "RestartForUpdate:session"); }

            step = "starting the update helper";
            // The downloaded exe runs once as the swap helper
            // (--apply-update; handled in App.OnStartup before any
            // window opens). It validates the download, waits for
            // this process to exit, swaps with a .old backup, and
            // relaunches. No PowerShell, no execution-policy bypass.
            // Fallback only (journal restore is primary): the
            // active tab's project/library file, else the file this
            // run was launched with. A blank tab has no real file.
            string? relaunchArg = ActiveTabRelaunchPath ?? _initialFile;
            if (!string.IsNullOrEmpty(relaunchArg) && !File.Exists(relaunchArg))
                relaunchArg = null;
            var helperStart = new ProcessStartInfo
            {
                FileName = downloaded,
                WorkingDirectory = UpdateService.UpdatesDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string arg in UpdateService.BuildApplyUpdateArguments(
                         Environment.ProcessId, exePath, downloaded,
                         info.Sha256Digest, relaunchArg))
                helperStart.ArgumentList.Add(arg);
            var helper = Process.Start(helperStart);
            if (helper == null)
                throw new InvalidOperationException("Update helper process did not start.");
            // A healthy helper stays alive waiting for this process
            // to exit. If it dies within the grace period (bad
            // download, blocked by antivirus), stay open and show
            // the manual fallback instead of closing into nothing.
            if (helper.WaitForExit(1000))
                throw new InvalidOperationException(
                    "Update helper exited before the update could start.");

            step = "closing for the update";
            // Stop every timer/continuation before shutdown so nothing can
            // touch UI (or throw) while the window is going away.
            _closing = true;
            try
            {
                _renderTimer.Stop();
                _autosaveTimer.Stop();
                _sessionTimer?.Stop();
                _renderCts?.Cancel();
                _prefetchCts?.Cancel();
                _thumbCts?.Cancel();
                _downloadCts?.Cancel();
            }
            catch (Exception ex) { ErrorLog.Append(ex, "RestartForUpdate:stop-timers"); }

            var app = Application.Current;
            if (app != null) app.Shutdown();
            else Close();
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "RestartForUpdate:" + step);
            _closing = false; // app is still running; keep it fully usable
            // Session was marked RestoreAfterUpdate for the restart
            // that never happened: back to crash-recovery journaling
            // (this also clears the restore flag).
            ClearUpdateRestoreJournal();
            try { SaveSession(cleanShutdown: false); } catch { }
            ShowUpdateFallback(info, downloaded,
                $"Update could not restart (failed while {step}).\n\n{ex.Message}");
        }
    }

    /// <summary>Clear manual fallback: where the downloaded exe is, how to
    /// apply it by hand, and a button to the GitHub release page.</summary>
    private void ShowUpdateFallback(UpdateInfo info, string downloaded, string reason)
    {
        try
        {
            var answer = MessageBox.Show(this,
                reason + "\n\n" +
                "Your annotations are autosaved. To update manually:\n" +
                "1. Close AnyInk.\n" +
                $"2. Replace the old AnyInk.exe with this downloaded file:\n{downloaded}\n" +
                "3. Open AnyInk again.\n\n" +
                "Or download the latest version from GitHub.\n\nOpen the release page?",
                "AnyInk update", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
                OpenInBrowser(info.ReleasePageUrl);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ShowUpdateFallback");
        }
    }

    private static bool IsDirectoryWritable(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            string probe = Path.Combine(dir, ".anyink-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private static void OpenInBrowser(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) url = UpdateService.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { /* no browser available; nothing else to do */ }
    }
}
