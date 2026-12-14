using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Receiver;

using SyncSamurai.Protocol;

namespace SyncSamurai.App.ViewModels;

/// <summary>Looks, sounds, settings, the background service and what happens when the app closes.</summary>
public sealed partial class MainViewModel
{
    // ---------------- About the Developer ----------------

    /// <summary>The header's "About the Developer" button is shown on every 3rd start of the app.</summary>
    public bool ShowDonateButton => Settings.LaunchCount > 0 && Settings.LaunchCount % 3 == 0;

    /// <summary>On every 6th start it also glows now and then, until the donation screen has been opened once.</summary>
    public bool DonateGlows => Settings.LaunchCount > 0 && Settings.LaunchCount % 6 == 0 && !Settings.DonationVisited;

    /// <summary>Preferences → Look: changes and saves the colour mode straight away.</summary>
    public void SetTheme(ThemeChoice choice)
    {
        ClickSound.Play();
        Settings.Theme = choice;
        ThemeManager.Apply(choice, Settings.ProgressColor);
        Settings.Save(_paths);
    }

    public void SetLogo(string id)
    {
        ClickSound.Play();
        Settings.Logo = id;
        LogoManager.Apply(id);
        Settings.Save(_paths);
    }

    /// <summary>Right-click on a progress bar: changes and saves its colour straight away.</summary>
    public void SetProgressColor(string id)
    {
        ClickSound.Play();
        Settings.ProgressColor = id;
        ThemeManager.Apply(Settings.Theme, id);
        Settings.Save(_paths);
    }

    // ---------------- automation ----------------

    public AppSettings Settings { get; private set; }

    public event Action<string, string, bool>? Notify;

    /// <summary>A tray balloon from outside a job (for example "an update is available").</summary>
    public void Announce(string title, string text) => Notify?.Invoke(title, text, false);

    public ICommand SettingsCommand { get; private set; } = null!;

    // ---------------- sound effects ----------------

    public bool SoundsEnabled
    {
        get => Settings.SoundsEnabled;
        set
        {
            if (Settings.SoundsEnabled == value) return;
            Settings.SoundsEnabled = value;
            try { Settings.Save(_paths); } catch { /* not important */ }
            if (!value) SoundFx.Stop();
            Raise(nameof(SoundsEnabled)); Raise(nameof(SoundTip));
        }
    }

    public string SoundTip => SoundsEnabled ? "Sound effects are on: click to turn them off (Preferences → Sound FX to choose them)"
                                            : "Sound effects are off: click to turn them on";

    /// <summary>The Updates window and the automatic check save their settings through here.</summary>
    public void SaveUpdateSettings()
    {
        try { Settings.Save(_paths); } catch { /* not important */ }
    }

    public bool NothingRunning => !IsAnythingRunning;

    public void SaveSounds()
    {
        try { Settings.Save(_paths); } catch { /* not important */ }
        Raise(nameof(SoundsEnabled)); Raise(nameof(SoundTip));
    }

    /// <summary>The success sound for a job that finished something cleanly, the error sound for one that didn't.</summary>
    private void PlayResult(bool problem)
    {
        if (!Settings.SoundsEnabled) return;
        SoundFx.Play(problem ? Settings.ErrorSound : Settings.SuccessSound);
    }
    public ICommand DevicesCommand { get; private set; } = null!;
    /// <summary>The data folder, for the Device Monitor.</summary>
    public SyncSamurai.Core.AppPaths Paths => _paths;
    public ICommand ToggleAutomationCommand { get; private set; } = null!;

    public bool AutomationPaused
    {
        get => Settings.AutomationPaused;
        set
        {
            if (Settings.AutomationPaused == value) return;
            Settings.AutomationPaused = value;
            _scheduler.Paused = value || ServiceActive;
            Settings.Save(_paths);
            Raise(); Raise(nameof(AutomationLabel)); Raise(nameof(TrayText));
            Log(value ? "Automation paused: no job will start by itself." : "Automation resumed.");
            RefreshAutoTexts();
        }
    }

    public string AutomationLabel => ServiceActive ? "Auto: Service" : AutomationPaused ? "Auto: Off" : "Auto: On";

    /// <summary>True while the background service runs the automatic jobs; this window's own scheduler then stays off.</summary>
    public bool ServiceActive
    {
        get => _serviceActive;
        private set
        {
            if (!Set(ref _serviceActive, value)) return;
            _scheduler.Paused = Settings.AutomationPaused || value;
            Raise(nameof(AutomationLabel)); Raise(nameof(TrayText));
            Log(value ? "The background service is running the automatic jobs (this window's scheduler is off)."
                      : "The background service isn't running: this window runs the automatic jobs again.");
            RefreshAutoTexts();
        }
    }

    private void CheckService()
    {
        ServiceActive = ServiceStatus.IsRunning(_paths);
        _ = _receiver.CheckAsync(allowed: !ServiceActive);
        // Runs finished by the service: show them like our own automatic runs.
        foreach (var e in ServiceEvents.ReadSince(_paths, _serviceEventsSeenUtc))
        {
            _serviceEventsSeenUtc = e.TimeUtc;
            var job = Jobs.FirstOrDefault(j => j.Job.Id == e.JobId);
            if (job is not null)
            {
                job.StatusText = $"Service {e.TimeUtc.ToLocalTime():HH:mm}: {e.Summary}";
                job.State = e.Problem ? JobState.Warning : JobState.Ok;
                job.AnalysisIsFresh = false;
            }
            if (!e.NothingToDo || e.Problem) { Log($"[{e.JobName}] service run: {e.Summary}"); PlayResult(e.Problem); }
            if (ShouldNotify(job?.Job, e.NothingToDo, e.Problem)) Notify?.Invoke(e.JobName, e.Summary, e.Problem);
        }
    }

    /// <summary>The job's own notification choice, or the app setting when it says "use the app setting".</summary>
    private bool ShouldNotify(JobDefinition? job, bool nothingToDo, bool problem) => (job?.Notify ?? NotifyChoice.AppDefault) switch
    {
        NotifyChoice.Always => !nothingToDo || problem,
        NotifyChoice.ProblemsOnly => problem,
        NotifyChoice.Never => false,
        _ => Settings.Notify switch
        {
            NotifyLevel.Always => !nothingToDo || problem,
            NotifyLevel.ProblemsOnly => problem,
            _ => false,
        },
    };

    /// <summary>
    /// "Shut down the PC when done": after a job's sync finishes (run by hand or automatically, not stopped), a 60-second
    /// countdown the user can cancel. Not while anything else is still running.
    /// </summary>
    private void MaybeShutDown(JobDefinition job)
    {
        if (!job.ShutdownWhenDone) return;
        if (IsAnythingRunning) { Log($"[{job.Name}] finished, but another job is still running, so the PC stays on."); return; }
        Log($"[{job.Name}] finished: shutting down the computer in 60 seconds unless cancelled.");
        if (ShutdownCountdownWindow.Confirm(job.Name, 60))
        {
            try { Process.Start(new ProcessStartInfo("shutdown.exe", ["/s", "/t", "0"]) { CreateNoWindow = true, UseShellExecute = false }); }
            catch (Exception ex) { Log("Could not shut down: " + ex.Message); }
        }
        else Log("Shutdown cancelled.");
    }

    /// <summary>
    /// Runs the jobs marked "when I sign out or shut down", one after another, before Windows ends the session.
    /// Called from the session-ending event; Windows shows our reason while it waits.
    /// </summary>
    public void RunSignOutJobs(Action<string> showReason)
    {
        if (ServiceActive) return; // the service is still there after sign-out and keeps its own schedule
        var jobs = _jobSnapshot.Where(j => j.Automation.Enabled && j.Automation.OnLogoff).ToList();
        if (jobs.Count == 0 || AutomationPaused) return;
        _cts?.Cancel(); // a manual run would be cut off by sign-out anyway
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        foreach (var job in jobs)
        {
            showReason($"SyncSamurai Pro is syncing '{job.Name}' before you sign out…");
            try
            {
                var report = AutoRunner.Run(_engine, job, "sign-out", limit.Token);
                Log($"[{job.Name}] sign-out run: {report.Summary}");
            }
            catch (Exception ex) { Log($"[{job.Name}] sign-out run failed: {ex.Message}"); }
        }
    }

    public string TrayText
    {
        get
        {
            int auto = _jobSnapshot.Count(j => j.Automation.Enabled && j.Automation.HasAnyTrigger);
            string text = $"SyncSamurai Pro · {auto} automatic job{(auto == 1 ? "" : "s")}";
            if (ServiceActive) text += " · run by the service";
            else if (AutomationPaused) text += " · paused";
            if (_autoRunning > 0 || IsBusy) text += " · syncing…";
            return text;
        }
    }

    public bool IsAnythingRunning => IsBusy || _autoRunning > 0;

    public void RunAutomaticJobsNow()
    {
        int n = 0;
        foreach (var j in _jobSnapshot.Where(j => j.Automation.Enabled))
            if (_scheduler.RunNow(j, "run now")) n++;
        Log(n == 0 ? "No automatic jobs to run (or they're already running)." : $"Started {n} automatic job(s).");
    }

    public void RememberCloseChoice(bool tray, bool firstTime, bool dontAsk)
    {
        // The first answer after installing becomes the Close Button Behavior. "Ask me every time" (chosen in Settings)
        // answers for that time only, unless "don't ask again" is ticked.
        if (firstTime || dontAsk)
        {
            Settings.CloseToTray = tray;
            Settings.SkipCloseWarning = true;
        }
        Settings.CloseChoiceMade = true;
        Settings.CloseAskedInstall = AppSettings.InstallStamp();
        Settings.Save(_paths);
    }

    /// <summary>The empty screen's button waits until a first start has made its own offer, after the pin-to-taskbar step.</summary>
    public bool ShowsFirstJobButton => !Settings.FirstJobOfferPending;

    public void FirstJobOffered()
    {
        Settings.FirstJobOfferPending = false;
        Raise(nameof(ShowsFirstJobButton));
        Settings.Save(_paths);
    }

    public void SetupGuideOffered()
    {
        Settings.SetupGuidePending = false;
        Settings.Save(_paths);
    }

    /// <summary>The Windows startup choices made in the quick setup guide.</summary>
    public void ApplyStartup(bool? atSignIn, bool? closeToTray)
    {
        var wanted = Copy(Settings);
        wanted.StartWithWindows = atSignIn ?? StartupRegistration.IsEnabled();
        if (closeToTray is bool tray)
        {
            // Decided here, so closing the window does not ask again.
            wanted.CloseToTray = tray;
            wanted.CloseChoiceMade = true;
            wanted.SkipCloseWarning = true;
        }
        ApplySettings(wanted);
    }

    public bool DeviceBackupsEnabled => SyncSamurai.Receiver.ReceiverConfig.Load(_paths).Enabled;

    public void SetDeviceBackups(bool on)
    {
        var cfg = SyncSamurai.Receiver.ReceiverConfig.Update(_paths, c => c.Enabled = on);
        if (on)
        {
            try { Directory.CreateDirectory(cfg.BackupRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Couldn't create the device backup folder: " + ex.Message); }
        }
        if (!ServiceActive) _ = _receiver.CheckAsync(allowed: true);
        Log(on ? "Mobile & Remote Devices syncing and backing up is on." : "Mobile & Remote Devices syncing and backing up is off.");
    }

    public void OnHiddenToTray()
    {
        if (Settings.TrayHintShown) return;
        Settings.TrayHintShown = true;
        Settings.Save(_paths);
        Notify?.Invoke("SyncSamurai Pro is still running",
            "Automatic jobs keep running from here. Right-click the tray icon to exit.", false);
    }

    public void Shutdown()
    {
        _cts?.Cancel();
        _pauseGate.Set();
        _timer.Stop();
        _serviceTimer.Stop();
        _scheduler.Dispose();
        _receiver.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(6));
    }
}
