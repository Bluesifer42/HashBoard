using System.IO;
using System.Windows;
using HashBoard.Core;
using HashBoard.Pages;
using HashBoard.Services;

namespace HashBoard;

public partial class App : Application
{
    public static AppHost Host { get; private set; } = null!;
    public static bool Quitting { get; set; }
    /// <summary>True while the screen check runs (throwaway data; nothing real is installed, fetched or restarted).</summary>
    public static bool ScreenCheck { get; private set; }
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = CliArgs.Parse(e.Args, "tray", "handed-over");

        // Started from inside a packaged app (an agent's shell in the Claude app, a script it ran)? Then everything
        // saved under AppData would land in that app's private copy, and a HashBoard started by Windows itself would
        // find the real folder empty (this happened on 2026-12-01). Hand over to the desktop before touching any data:
        // it starts HashBoard again as the user's own program, and this copy closes. A test copy with its own folder
        // is left alone, and a copy the desktop was already asked to start never asks again.
        bool ownFolder = args.Get("data") != null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HASHBOARD_DATA"));
        bool tool = args.Has("write-icon") || args.Has("mic-test") || args.Has("snap");
        if (!ownFolder && !tool && !args.Has("handed-over") && DesktopStart.Redirected())
        {
            string? self = Environment.ProcessPath;
            if (self == null || !DesktopStart.Start(self, e.Args.Append("--handed-over")))
                MessageBox.Show("HashBoard was started from inside another app (an agent's shell), where Windows would keep its data " +
                                "in that app's private storage instead of your own.\n\nIt couldn't hand itself over to Windows, so it " +
                                "has not started. Start HashBoard from the Start menu instead.", "HashBoard", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        AppPaths.Use(args.Get("data"));

        // Writes the .exe icon file: the owner's artwork if it is built in, else the drawn mark.
        if (args.Get("write-icon") is string iconPath)
        {
            File.WriteAllBytes(iconPath, IconFactory.Art("hashboard.ico") ?? IconFactory.Ico(new[] { 16, 24, 32, 48, 64, 256 }, false));
            Shutdown();
            return;
        }

        // A 3-second microphone check for setting up voice notes: it counts what arrives and keeps no audio.
        if (args.Get("mic-test") is string micOut)
        {
            var lines = new List<string>();
            try
            {
                lines.Add("microphones: " + string.Join(" | ", Native.WaveIn.Devices()));
                long frames = 0;
                double loudest = 0;
                var chunker = new VoiceChunker();
                using (var mic = new Native.WaveIn(args.Get("mic"), f => { frames++; chunker.Add(f); loudest = Math.Max(loudest, chunker.Level); }))
                {
                    mic.Start();
                    Thread.Sleep(3000);
                    mic.Stop();
                    lines.Add("recorded from: " + mic.DeviceName);
                }
                lines.Add($"frames: {frames} (about 30 expected for 3 seconds)");
                lines.Add($"loudest: {(loudest > 0 ? 20 * Math.Log10(loudest) : -120):0} dBFS");
            }
            catch (Exception ex) { lines.Add("error: " + ex.Message); }
            File.WriteAllLines(micOut, lines);
            Shutdown();
            return;
        }

        // Only one HashBoard at a time: a second launch just brings the first one's window up (or the restore screen).
        string? restoreFile = args.Get("restore");
        _single = new Mutex(true, AppPaths.MutexName, out bool first);
        if (!first)
        {
            try { IpcClient.Send(new IpcRequest { Args = restoreFile != null ? new[] { "restore-open", restoreFile } : new[] { "show" } }, 3000); } catch { }
            _single = null;
            Shutdown();
            return;
        }

        // An always-on app must survive a bug in one screen: log it, say so, carry on.
        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Write("UNHANDLED: " + ev.Exception);
            ev.Handled = true;
            try { Host?.Notifier.Add("app", "HashBoard hit an error and carried on", ev.Exception.Message, toast: false); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log.Write("FATAL: " + ev.ExceptionObject);

        // A restore waiting from last time is swapped in now, before anything is loaded.
        AppliedRestore? restored = null;
        string? restoreError = null;
        try { restored = BackupService.ApplyPendingRestore(); }
        catch (Exception ex) { restoreError = ex.Message; Log.Write("restore did not finish: " + ex.Message); }

        string? snapDir = args.Get("snap");
        ScreenCheck = snapDir != null;
        if (snapDir != null) Snapshotter.PrepareFakeSessions();      // before anything loads: the real session store is never looked at
        if (snapDir != null) StartMenu.FolderOverride = Path.Combine(AppPaths.DataDir, "start-menu-check");
        // Modules (app\modules\<id>\*.dll; --modules adds a test build's folder) load before anything that lists them.
        ModuleLoader.LoadAll(args.Get("modules"));
        if (snapDir != null) ModuleLoader.Add(new Snapshotter.SampleModule());
        Host = new AppHost();
        Host.Start(withTray: snapDir == null);
        if (restored != null)
            Host.Notifier.Add("backup", "Your backup was restored", restored.Aside.Length > 0
                ? $"Your data from before the restore is kept in {restored.Aside}."
                : "HashBoard is set up from your backup.", toast: false);
        if (restoreError != null)
            Host.Notifier.Add("backup", "The restore didn't finish", restoreError + " Your data is unchanged, and the restore will be tried again the next time HashBoard starts.", toast: true);
        MainWindow = new MainWindow();

        if (snapDir != null) { Snapshotter.Run((MainWindow)MainWindow, snapDir); return; }
        // The real copy keeps its Start menu shortcut (a test copy with --data leaves the Start menu alone).
        if (args.Get("data") == null)
        {
            try { StartMenu.KeepCurrent(Host.Settings.StartMenu); }
            catch (Exception ex) { Log.Write("start menu: " + ex.Message); }
        }
        if (restoreFile != null)
        {
            var main = (MainWindow)MainWindow;
            main.Navigate("settings");
            main.Page<SettingsPage>("settings").OfferRestore(restoreFile);
            MainWindow.Show();
            return;
        }
        // Open where you keep it. After an update (--restore) it comes back exactly as it was: open or in the tray.
        var place = WindowMemory.Load();
        bool restore = args.Has("restore");
        WindowMemory.Apply((MainWindow)MainWindow, place, restorePage: restore);
        bool show = restore ? place.Open : !args.Has("tray") && !Host.Settings.StartMinimized;
        if (show)
        {
            MainWindow.Show();
            if (restore && place.Minimized) MainWindow.WindowState = WindowState.Minimized;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Host?.Dispose(); } catch (Exception ex) { Log.Write("shutdown: " + ex.Message); }
        if (_single != null) { try { _single.ReleaseMutex(); } catch { } _single.Dispose(); }
        base.OnExit(e);
    }
}
