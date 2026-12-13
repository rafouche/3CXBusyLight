using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;

namespace BusyLight.App;

internal static class Program
{
    /// <summary>
    /// 3CXBusyLight.exe                      start the tray app
    /// 3CXBusyLight.exe --set key=value ...  write settings and exit (used by the install script).
    /// Exit codes: 0 ok, 2 bad argument, 3 could not write settings.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var log = new RollingFileLog(AppPaths.LogDirectory);
        var store = new ConfigStore(AppPaths.DatabasePath, new DpapiProtector());

        if (args.Length > 0) return RunCommandLine(args, store, log);

        using var mutex = new Mutex(initiallyOwned: true, @"Local\3CXBusyLight", out var isFirstInstance);
        if (!isFirstInstance) return 0; // already running in this session

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => log.Error("Unhandled UI error.", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error("Unhandled error.", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { log.Error("Unobserved task error.", e.Exception); e.SetObserved(); };

        try
        {
            var firstRun = store.EnsureCreated();
            log.Info($"3CX Busy Light {Application.ProductVersion} starting. Data folder: {AppPaths.DataDirectory}");
            Application.Run(new TrayAppContext(store, log, firstRun));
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
