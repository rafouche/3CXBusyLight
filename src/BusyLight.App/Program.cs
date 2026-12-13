using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;

namespace BusyLight.App;

internal static class Program
{
    /// <summary>
    /// 3CXBusyLight.exe                      start the tray app. Started from outside the install folder it
    ///                                       offers to install first; if a copy is already running it opens
    ///                                       that copy's Settings window instead.
    /// 3CXBusyLight.exe --settings           start (or signal the running copy) and open Settings
    /// 3CXBusyLight.exe --portable           run from the current location without the install prompt
    /// 3CXBusyLight.exe --install [--set key=value ...]   silent per-user install, then start (for RMM)
    /// 3CXBusyLight.exe --uninstall [--quiet] [--remove-data]
    /// 3CXBusyLight.exe --set key=value ...  write settings and exit
    /// Exit codes: 0 ok, 1 fatal, 2 bad argument, 3 could not write settings, 4 install/uninstall failed.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var log = new RollingFileLog(AppPaths.LogDirectory);
        var store = new ConfigStore(AppPaths.DatabasePath, new DpapiProtector());

        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        var openSettings = Has("--settings");
        var portable = Has("--portable") || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BUSYLIGHT_DATA_DIR"));

        if (Has("--uninstall") || Has("--install"))
        {
            ApplicationConfiguration.Initialize();
            if (Has("--uninstall")) return SelfInstaller.Uninstall(log, Has("--quiet"), Has("--remove-data"));
            var setArgs = args.Where(a => !a.Equals("--install", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (setArgs.Length > 0)
            {
                var result = RunCommandLine(setArgs, store, log);
                if (result != 0) return result;
            }
            try
            {
                SelfInstaller.Install(log, enableAutoStart: true);
                SelfInstaller.StartInstalled("");
                return 0;
            }
            catch (Exception ex)
            {
                log.Error("Install failed.", ex);
                return 4;
            }
        }
        if (args.Length > 0 && !openSettings && !Has("--portable")) return RunCommandLine(args, store, log);

        ApplicationConfiguration.Initialize();

        // Double-clicking a downloaded copy: offer to install it, then hand over to the installed copy.
        if (!portable && !SelfInstaller.RunningInstalledCopy)
        {
            var choice = SelfInstaller.OfferInstall(log);
            if (choice != SelfInstaller.Choice.RunFromHere) return 0;
        }

        using var mutex = new Mutex(initiallyOwned: true, @"Local\3CXBusyLight", out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Already running in this session: starting it again is how a user asks for Settings.
            InstanceSignals.AskRunningCopyToOpenSettings();
            return 0;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => log.Error("Unhandled UI error.", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error("Unhandled error.", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { log.Error("Unobserved task error.", e.Exception); e.SetObserved(); };

        try
        {
            var firstRun = store.EnsureCreated();
            log.Info($"3CX Busy Light {Application.ProductVersion} starting. Data folder: {AppPaths.DataDirectory}");
            if (SelfInstaller.RunningInstalledCopy) SelfInstaller.RegisterUninstallEntry();
            var context = new TrayAppContext(store, log, firstRun || openSettings);
            using var signals = InstanceSignals.Listen(context.RequestOpenSettings, context.RequestQuit);
            Application.Run(context);
            log.Info("Exited.");
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("Fatal startup error.", ex);
            MessageBox.Show("3CX Busy Light could not start:\n\n" + ex.Message, "3CX Busy Light",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int RunCommandLine(string[] args, ConfigStore store, ILog log)
    {
        var pairs = new List<(string Key, string Value)>();
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--set", StringComparison.OrdinalIgnoreCase) || i + 1 >= args.Length) return 2;
            var pair = args[++i];
            var equals = pair.IndexOf('=');
            if (equals <= 0) return 2;
            var key = pair[..equals].Trim();
            if (SettingDefinitions.Find(key) == null) return 2;
            pairs.Add((key, pair[(equals + 1)..]));
        }

        try
        {
            store.EnsureCreated();
            foreach (var (key, value) in pairs) store.Set(key, value);

            // Choosing a make/model also selects its driver and, for network lights, its ready-made
            // requests - unless the caller set those explicitly in the same command.
            bool WasSet(string key) => pairs.Any(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (WasSet(SettingDefinitions.DeviceModel))
            {
                var model = DriverCatalog.Find(store.Get(SettingDefinitions.DeviceModel));
                store.Set(SettingDefinitions.DeviceModel, model.Id);
                if (!WasSet(SettingDefinitions.DriverType)) store.Set(SettingDefinitions.DriverType, model.DriverType);
                if (model.WebhookPreset != null && !WasSet(SettingDefinitions.WebhookTemplates))
                {
                    store.Set(SettingDefinitions.WebhookPreset, model.WebhookPreset);
                    store.Set(SettingDefinitions.WebhookTemplates, WebhookPresets.Get(model.WebhookPreset));
                }
            }
            log.Info($"Settings updated from the command line: {string.Join(", ", pairs.Select(p => p.Key))}.");
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("Could not write settings from the command line.", ex);
            return 3;
        }
    }
}
