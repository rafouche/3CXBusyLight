using System.Diagnostics;
using BusyLight.Core;
using BusyLight.Core.Logging;
using Microsoft.Win32;

namespace BusyLight.App;

/// <summary>
/// Per-user install, update and uninstall done by the exe itself. No admin rights:
/// program in %LOCALAPPDATA%\Programs\3CXBusyLight, start-with-Windows in HKCU\...\Run,
/// and an entry in Settings > Apps > Installed apps (HKCU\...\Uninstall).
/// </summary>
internal static class SelfInstaller
{
    private const string Title = "3CX Busy Light";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\3CXBusyLight";

    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppPaths.AppName);

    public static string InstalledExe => Path.Combine(InstallDirectory, "3CXBusyLight.exe");

    public static string CurrentExe => Environment.ProcessPath ?? Application.ExecutablePath;

    public static bool RunningInstalledCopy =>
        string.Equals(Path.GetFullPath(CurrentExe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public enum Choice { RunFromHere, HandedOver, Cancelled }

    /// <summary>
    /// Called when the exe is started from somewhere other than the install folder (a download,
    /// a USB stick). Offers to install or update, then starts the installed copy.
    /// </summary>
    public static Choice OfferInstall(ILog log)
    {
        var installedVersion = File.Exists(InstalledExe)
            ? FileVersionInfo.GetVersionInfo(InstalledExe).ProductVersion ?? ""
            : null;

        if (installedVersion == Application.ProductVersion)
        {
            // Same version is already installed: just bring up the installed copy's Settings.
            StartInstalled("--settings");
            return Choice.HandedOver;
        }

        var text = installedVersion == null
            ? "Install 3CX Busy Light for this Windows user?\n\n" +
              "Yes - copy it to your profile, start it with Windows, and open Settings.\n" +
              "No - run it once from here without installing.\n\n" +
              "No administrator rights are needed."
            : $"3CX Busy Light {installedVersion} is installed.\n\n" +
              $"Yes - replace it with this version ({Application.ProductVersion}). Settings are kept.\n" +
              "No - run this copy once without installing.";
        var answer = MessageBox.Show(text, Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (answer == DialogResult.Cancel) return Choice.Cancelled;
        if (answer == DialogResult.No)
        {
            InstanceSignals.StopOtherInstances();
            return Choice.RunFromHere;
        }

        try
        {
            Install(log, enableAutoStart: installedVersion == null || AutoStart.IsEnabled);
            StartInstalled("--settings");
            return Choice.HandedOver;
        }
        catch (Exception ex)
        {
            log.Error("Install failed.", ex);
            MessageBox.Show("Could not install:\n\n" + ex.Message + "\n\nRunning from this location instead.",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return Choice.RunFromHere;
        }
    }

    /// <summary>Copy this exe to the install folder and register it. Throws on failure.</summary>
    public static void Install(ILog log, bool enableAutoStart)
    {
        InstanceSignals.StopOtherInstances();
        if (!RunningInstalledCopy)
        {
            Directory.CreateDirectory(InstallDirectory);
            CopyWithRetry(CurrentExe, InstalledExe);
        }
        if (enableAutoStart) AutoStart.Set(true, InstalledExe);
        RegisterUninstallEntry();
        log.Info($"Installed {Application.ProductVersion} to {InstalledExe}.");
    }

    /// <summary>Idempotent. Also run at each start of the installed copy, so script installs get the entry too.</summary>
    public static void RegisterUninstallEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", Title);
        key.SetValue("DisplayVersion", Application.ProductVersion);
        key.SetValue("Publisher", "Altec Solutions Group, Inc.");
        key.SetValue("InstallLocation", InstallDirectory);
        key.SetValue("DisplayIcon", InstalledExe);
        key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>Remove the program and its registrations. Settings and logs go only with removeData.</summary>
    public static int Uninstall(ILog log, bool quiet, bool removeData)
    {
        if (!quiet)
        {
            var answer = MessageBox.Show(
                "Remove 3CX Busy Light from this Windows user?\n\n" +
                "Yes - remove the program and delete its settings and logs.\n" +
                "No - remove the program but keep the settings.",
                Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return 0;
            removeData = answer == DialogResult.Yes;
        }

        try
        {
            InstanceSignals.StopOtherInstances();
            AutoStart.Set(false);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
            log.Info("Uninstalled" + (removeData ? " (settings and logs removed)." : " (settings kept)."));

            // A running exe cannot delete itself, so a short-lived cmd does it after this process exits.
            var targets = new List<string>();
            if (Directory.Exists(InstallDirectory)) targets.Add(InstallDirectory);
            if (removeData && Directory.Exists(AppPaths.DataDirectory)) targets.Add(AppPaths.DataDirectory);
            if (targets.Count > 0)
            {
                var commands = string.Join(" & ", targets.Select(t => $"rd /s /q \"{t}\""));
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & {commands}")
                {
                    CreateNoWindow = true, UseShellExecute = false,
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                });
            }
            if (!quiet) MessageBox.Show("3CX Busy Light was removed.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("Uninstall failed.", ex);
            if (!quiet) MessageBox.Show("Could not uninstall:\n\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 4;
        }
    }

    public static void StartInstalled(string arguments) =>
        Process.Start(new ProcessStartInfo(InstalledExe, arguments) { UseShellExecute = false, WorkingDirectory = InstallDirectory });

    private static void CopyWithRetry(string source, string destination)
    {
        // The old copy can stay locked for a moment after its process exits.
        for (var attempt = 1; ; attempt++)
        {
            try { File.Copy(source, destination, overwrite: true); return; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(500); }
        }
    }
}

/// <summary>Lets a second launch talk to the copy already running in this Windows session.</summary>
internal static class InstanceSignals
{
    private const string SettingsEventName = @"Local\3CXBusyLight.OpenSettings";
    private const string QuitEventName = @"Local\3CXBusyLight.Quit";

    /// <summary>Ask the running copy to open its Settings window. False if none answered.</summary>
    public static bool AskRunningCopyToOpenSettings() => Signal(SettingsEventName);

    private static bool Signal(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var handle)) return false;
        using (handle) handle.Set();
        return true;
    }

    /// <summary>Close every other copy in this session: ask nicely (the light is switched off), then end it.</summary>
    public static void StopOtherInstances()
    {
        Signal(QuitEventName);
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("3CXBusyLight"))
        {
            using (process)
            {
                try
                {
                    if (process.Id == self.Id || process.SessionId != self.SessionId) continue;
                    if (!process.WaitForExit(5000)) { process.Kill(); process.WaitForExit(5000); }
                }
                catch (Exception) { /* already gone, or not ours to stop */ }
            }
        }
    }

    /// <summary>Called by the running copy: react to requests from later launches until disposed.</summary>
    public static IDisposable Listen(Action openSettings, Action quit)
    {
        var settings = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsEventName);
        var quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        var stop = new ManualResetEvent(false);
        var thread = new Thread(() =>
        {
            while (true)
            {
                var index = WaitHandle.WaitAny(new WaitHandle[] { stop, settings, quitEvent });
                if (index == 0) return;
                if (index == 1) openSettings(); else quit();
            }
        })
        { IsBackground = true, Name = "InstanceSignals" };
        thread.Start();
        return new Listener(stop, settings, quitEvent);
    }

    private sealed class Listener(ManualResetEvent stop, EventWaitHandle settings, EventWaitHandle quit) : IDisposable
    {
        public void Dispose()
        {
            stop.Set();
            settings.Dispose();
            quit.Dispose();
        }
    }
}
