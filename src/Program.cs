using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KeyboardRepeatFilter
{
    internal static class Program
    {
        private static KeyboardHookFilter _filter;
        private static MouseHookFilter _mouseFilter;
        private static NotifyIcon _notifyIcon;
        private static FilterConfig _config;
        // The config file currently in effect; saves are written back here so tray
        // toggles persist into whichever profile is active. Defaults to config.json.
        private static string _activeConfigPath;
        private static DateTime _startedAtUtc;
        private static bool _shutdownLogged;
        private static Mutex _mutex;

        private static Icon _normalIcon;
        private static Icon _warningIcon;
        private static System.Windows.Forms.Timer _bypassTimer;
        private static bool _bypassActive;
        private static uint _lastToastPid;
        private static ToastForm _toast;

        // Result of the startup update check, set on a background thread and read on
        // the UI thread (volatile so the read sees the write). Null until the check
        // finishes; afterwards it carries an explicit status (up to date, newer
        // available, or could-not-check). _updateCheckComplete flips true once the
        // background check finishes, whatever the outcome. The UI only ever reads
        // these cached fields, so it never blocks on the network, even in an airtight
        // (offline) environment where the check runs until its timeout.
        private static volatile UpdateChecker.Result _updateResult;
        private static volatile bool _updateCheckComplete;
        private static bool _updateToastShown;
        private static System.Windows.Forms.Timer _updateToastTimer;

        private const string TooltipNormal = "Keyboard Repeat Filter";
        private const string TooltipBypassed = "Keyboard Repeat Filter - paused for this admin window";

        // --- Game-profile switching (feature contributed by GitHub user Timmaykc) ---
        // Watches for a known game process and swaps to a matching profile while it
        // runs, reverting to the base profile when it exits. All of this state is
        // touched only on the UI thread (the watcher polls on a WinForms timer).
        private static GameProfileWatcher _gameWatcher;
        // Exe name of the currently detected game, or null when none is running.
        private static string _runningGameExe;
        // The profile to restore when the current game exits: whatever was active
        // before the game (or a manual in-game pick) changed it.
        private static string _preGameProfilePath;
        // True while a game-triggered (or in-game manual) profile is overlaid on the
        // base profile, so game exit knows to revert.
        private static bool _gameProfileActive;
        // Set when the user manually picks a profile while a game is running: the
        // watcher then stops auto-swapping until the game exits (least surprise), and
        // the pick is treated as transient rather than saved as the startup default.
        private static bool _manualOverrideDuringGame;
        // Result handoff for the background game-list update run (see StartGameListUpdate).
        private static volatile GameListUpdateResult _gameListResult;
        private static bool _gameListCheckRunning;

        // Tray items updated from the game-switch handlers, captured when the menu is
        // built in Main.
        private static List<KeyValuePair<string, MenuItem>> _profileMenuItems;
        private static MenuItem _repressItem;
        private static MenuItem _releaseItem;
        private static MenuItem _mouseItem;
        private static MenuItem _noticeItem;
        private static MenuItem _adminItem;
        private static MenuItem _autoGameItem;
        private static MenuItem _gameStatusItem;

        private sealed class GameListUpdateResult
        {
            public int Code;
            public string Output;
            public string Error;
        }

        [STAThread]
        private static void Main()
        {
            const string appName = "KeyboardRepeatFilter";

            _mutex = new Mutex(false, appName);

            bool acquired;
            try
            {
                // Wait briefly rather than bailing immediately. During a "Restart as
                // administrator" handoff the old instance is still releasing the mutex
                // as the elevated one starts; this lets the new instance wait that out
                // instead of dying. A genuine second launch simply waits the timeout
                // and then exits below.
                acquired = _mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                // The previous owner exited without releasing; we now hold it.
                acquired = true;
            }

            if (!acquired)
            {
                MessageBox.Show("Another instance of Keyboard Repeat Filter is already running.", "Keyboard Repeat Filter", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            _config = LoadConfig();
            _activeConfigPath = ConfigFilePath;
            _startedAtUtc = DateTime.UtcNow;

            // Before anything logs. Every later _config swap re-points this, because
            // a profile may carry a different LogFilePath.
            FilterLog.Configure(_config.LogFilePath);

            // Honor a configured default profile before anything observes the config:
            // this runs ahead of the elevation check and the hook creation so the
            // profile's RunAsAdmin and filter settings take effect from launch, and
            // the tray menu builds against the profile that is actually live.
            ApplyDefaultProfileAtStartup();
            RegisterGlobalExceptionHandlers();
            Application.ApplicationExit += (_, __) => LogShutdown("ApplicationExit");

            // Sticky elevation: if the user asked to always run as administrator and
            // we are not elevated yet, relaunch elevated before doing any work. The
            // elevated instance re-enters Main, finds itself elevated, and continues
            // normally. Done here (before any UI/hook is created) so there is nothing
            // to tear down on the unelevated instance.
            if (_config.RunAsAdmin && !IsElevated())
            {
                LogLifecycle("Elevating", "RunAsAdmin is set; relaunching with administrator rights at startup");
                if (TryStartElevatedProcess())
                {
                    // Release the singleton so the elevated instance (which waits for
                    // the mutex) can take over, then stand down. Flush first: this
                    // path exits Main without reaching Application.Run.
                    FilterLog.Shutdown();
                    try { _mutex.ReleaseMutex(); } catch { /* not owned / already released */ }
                    return;
                }

                // UAC declined or failed: run unelevated this session; the preference
                // stays set and will prompt again next launch.
                LogLifecycle("ElevationDeclined", "continuing unelevated; RunAsAdmin remains set for next launch");
            }

            LogLifecycle("Startup",
                $"version={Assembly.GetExecutingAssembly().GetName().Version}, pid={Process.GetCurrentProcess().Id}, minRepeatIntervalMs={_config.MinRepeatIntervalMs}");

            _filter = new KeyboardHookFilter(_config);
            _filter.Start();

            StartMouseFilter();

            // Build tray menu
            var contextMenu = new ContextMenu();

            // --- Start with Windows toggle ---
            var startupItem = new MenuItem("Autostart")
            {
                Checked = StartupManager.IsInStartup()
            };
            startupItem.Click += (s, e) =>
            {
                StartupManager.ToggleStartup();
                startupItem.Checked = StartupManager.IsInStartup();
            };
            contextMenu.MenuItems.Add(startupItem);

            // --- Run as administrator (sticky preference, persisted to config.json) ---
            // A medium-integrity hook is bypassed (UIPI) for elevated windows, so
            // running elevated is the only way to filter their keystrokes. When
            // checked, the app relaunches elevated now (if not already) and
            // auto-elevates on every future launch. Shown in both states so it can be
            // switched back off while elevated.
            var adminItem = new MenuItem("Always run as administrator")
            {
                Checked = _config.RunAsAdmin
            };
            adminItem.Click += (s, e) =>
            {
                _config.RunAsAdmin = !_config.RunAsAdmin;
                adminItem.Checked = _config.RunAsAdmin;
                SaveConfig();

                // Honor it immediately: if just turned on while unelevated, relaunch
                // now (a UAC prompt appears). Turning it off takes effect next launch;
                // we do not drop privileges mid-session.
                if (_config.RunAsAdmin && !IsElevated())
                {
                    RestartAsAdmin();
                }
            };
            contextMenu.MenuItems.Add(adminItem);

            // --- Filter mode (radio choice, persisted to config.json) ---
            bool isReleaseMode = string.Equals(_config.FilterMode, "BlockRelease", StringComparison.OrdinalIgnoreCase);
            var filterModeMenu = new MenuItem("Filter mode");
            var repressItem = new MenuItem("Block double presses (default)") { RadioCheck = true, Checked = !isReleaseMode };
            var releaseItem = new MenuItem("Protect held keys (Ctrl, Shift)") { RadioCheck = true, Checked = isReleaseMode };
            repressItem.Click += (s, e) => ApplyFilterMode("BlockRepress", repressItem, releaseItem);
            releaseItem.Click += (s, e) => ApplyFilterMode("BlockRelease", repressItem, releaseItem);
            filterModeMenu.MenuItems.Add(repressItem);
            filterModeMenu.MenuItems.Add(releaseItem);
            contextMenu.MenuItems.Add(filterModeMenu);

            // --- Mouse-button debouncing toggle (persisted to config.json) ---
            var mouseItem = new MenuItem("Enable mouse click debounce")
            {
                Checked = _config.FilterMouseButtons
            };
            mouseItem.Click += (s, e) =>
            {
                _config.FilterMouseButtons = !_config.FilterMouseButtons;
                mouseItem.Checked = _config.FilterMouseButtons;
                SaveConfig();
                if (_config.FilterMouseButtons)
                {
                    StartMouseFilter();
                }
                else
                {
                    StopMouseFilter();
                }
            };
            contextMenu.MenuItems.Add(mouseItem);

            // --- Toggle the elevated-window popup (persisted to config.json) ---
            // Labelled as a "disable" action, so a checkmark means popups are off.
            var noticeItem = new MenuItem("Disable nag popups")
            {
                Checked = !_config.ShowElevatedWindowNotice
            };
            noticeItem.Click += (s, e) =>
            {
                _config.ShowElevatedWindowNotice = !_config.ShowElevatedWindowNotice;
                noticeItem.Checked = !_config.ShowElevatedWindowNotice;
                SaveConfig();
            };
            contextMenu.MenuItems.Add(noticeItem);

            // Capture the toggle items so the game-profile handlers can refresh their
            // checkmarks when a profile is swapped automatically.
            _repressItem = repressItem;
            _releaseItem = releaseItem;
            _mouseItem = mouseItem;
            _noticeItem = noticeItem;
            _adminItem = adminItem;

            // --- Profiles: activate another matching config file from this folder ---
            // Any *.json next to the app that looks like one of our config files is
            // offered as a profile. Selecting one loads it as the live config and
            // applies it immediately; later tray toggles save back into whichever
            // profile is active. The list is built at startup.
            var profileMenu = new MenuItem("Profile");
            _profileMenuItems = new List<KeyValuePair<string, MenuItem>>();
            foreach (var pf in FindProfileFiles())
            {
                string filePath = pf.Path;
                // config.json is the base config; selecting it clears any startup
                // default. Flag it in the menu so that role is clear.
                string displayName = PathsEqual(filePath, ConfigFilePath) ? "(default) " + pf.Name : pf.Name;
                var item = new MenuItem(displayName) { RadioCheck = true, Checked = PathsEqual(filePath, _activeConfigPath) };
                item.Click += (s, e) => OnProfilePicked(filePath);
                _profileMenuItems.Add(new KeyValuePair<string, MenuItem>(filePath, item));
                profileMenu.MenuItems.Add(item);
            }
            profileMenu.Enabled = _profileMenuItems.Count > 0;
            contextMenu.MenuItems.Add(profileMenu);

            // --- Game-profile switching (contributed by GitHub user Timmaykc) ---
            // Auto-swaps to a matching profile while a detected game runs and reverts
            // when it exits; the game list is fetched on demand by GameListUpdater.exe.
            var gamesMenu = new MenuItem("Game profile switching");
            _autoGameItem = new MenuItem("Auto-switch profiles for games") { Checked = _config.AutoSwitchProfilesForGames };
            _autoGameItem.Click += (s, e) => ToggleAutoGameSwitch();
            gamesMenu.MenuItems.Add(_autoGameItem);
            gamesMenu.MenuItems.Add(new MenuItem("Add custom executable...", (s, e) => AddCustomExecutable()));
            // A MenuItem with no children is not a submenu: clicking it does nothing
            // and its Popup event never runs. Fill it now, and again when this menu
            // opens, so the list exists before Windows creates the submenu.
            var mappedMenu = new MenuItem("Mapped executables");
            RebuildMappedExeMenu(mappedMenu);
            gamesMenu.MenuItems.Add(mappedMenu);
            gamesMenu.Popup += (s, e) => RebuildMappedExeMenu(mappedMenu);
            gamesMenu.MenuItems.Add(new MenuItem("Check for game list update", (s, e) => StartGameListUpdate()));
            _gameStatusItem = new MenuItem("-") { Enabled = false };
            gamesMenu.MenuItems.Add(_gameStatusItem);
            contextMenu.MenuItems.Add(gamesMenu);

            // --- Heatmap launchers ---
            var heatmapMenu = new MenuItem("Heatmap");
            heatmapMenu.MenuItems.Add(new MenuItem("Generate report", (s, e) => LaunchHeatmap(classic: false)));
            heatmapMenu.MenuItems.Add(new MenuItem("Generate report (classic)", (s, e) => LaunchHeatmap(classic: true)));
            contextMenu.MenuItems.Add(heatmapMenu);

            // --- About item ---
            var aboutMenuItem = new MenuItem("About...", OnAbout);
            contextMenu.MenuItems.Add(aboutMenuItem);

            // --- Exit item ---
            var exitMenuItem = new MenuItem("Exit", OnExit);
            contextMenu.MenuItems.Add(exitMenuItem);

            // Create tray icon
            _normalIcon = new Icon(Assembly.GetExecutingAssembly().GetManifestResourceStream("KeyboardRepeatFilter.app.ico"));
            _warningIcon = BuildWarningIcon(_normalIcon);

            _notifyIcon = new NotifyIcon
            {
                Icon = _normalIcon,
                Text = TooltipNormal,
                ContextMenu = contextMenu,
                Visible = true
            };

            // Ambient detection: while an elevated window is focused, our hook is
            // bypassed for it. Reflect that silently in the tray icon and tooltip.
            _bypassTimer = new System.Windows.Forms.Timer { Interval = 750 };
            _bypassTimer.Tick += (_, __) => UpdateBypassIndicator();
            _bypassTimer.Start();
            UpdateBypassIndicator();

            // Game-profile switching: start watching only when the feature is enabled.
            _gameWatcher = new GameProfileWatcher();
            _gameWatcher.GameStarted += OnGameStarted;
            _gameWatcher.GameStopped += OnGameStopped;
            if (_config.AutoSwitchProfilesForGames)
            {
                _gameWatcher.SetKnownGames(LoadKnownGameExes());
                _gameWatcher.Start();
            }
            UpdateGameStatusItem();

            StartUpdateCheck();

            Application.Run();

            // After Application.Run returns, so the ApplicationExit handler's own
            // Shutdown line is already queued. Flushes what is left and stops the
            // writer for good.
            FilterLog.Shutdown();

            // Release the mutex when the application exits so a relaunch (e.g. the
            // elevated handoff) can acquire it promptly.
            try { _mutex.ReleaseMutex(); } catch { /* not owned / already released */ }
        }


        // True when this process is already running with administrator rights, in
        // which case the hook is not bypassed and no elevation is needed.
        private static bool IsElevated()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        // Launches an elevated copy of this app via the UAC "runas" verb. Returns
        // true if the elevated process was started (the caller should stand down so
        // the singleton mutex is freed), false if the user declined the prompt or it
        // failed (the caller keeps running unelevated).
        private static bool TryStartElevatedProcess()
        {
            var psi = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = true, // required to invoke a shell verb
                Verb = "runas"          // triggers the UAC consent prompt
            };

            try
            {
                Process.Start(psi);
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // User declined the UAC prompt (ERROR_CANCELLED, 1223).
                return false;
            }
            catch (Exception ex)
            {
                LogLifecycle("ElevationError", ex.Message);
                return false;
            }
        }

        // Relaunches the app elevated (UAC) so the keyboard hook can filter input
        // for administrator windows, then stands the current instance down so the
        // new one is not blocked by the single-instance mutex.
        private static void RestartAsAdmin()
        {
            if (IsElevated())
            {
                return;
            }

            if (!TryStartElevatedProcess())
            {
                // User declined the UAC prompt or it failed. Keep running unelevated
                // rather than exiting.
                return;
            }

            // The elevated instance is launching; release our hold so it can take
            // over without tripping the "already running" guard.
            LogLifecycle("Elevating", "relaunching with administrator rights at user request");
            _bypassTimer?.Stop();
            _updateToastTimer?.Stop();
            _gameWatcher?.Stop();
            try { _toast?.Close(); } catch { /* ignore */ }
            _notifyIcon.Visible = false;
            _filter?.Stop();
            StopMouseFilter();
            // The mutex is released by the tail of Main once Application.Run returns;
            // the elevated instance waits (see Main) for that release before starting.
            Application.Exit();
        }

        private static void OnExit(object sender, EventArgs e)
        {
            _bypassTimer?.Stop();
            _updateToastTimer?.Stop();
            _gameWatcher?.Stop();
            try { _toast?.Close(); } catch { /* ignore */ }
            _notifyIcon.Visible = false;
            _filter.Stop();
            StopMouseFilter();
            LogShutdown("UserExit");
            _warningIcon?.Dispose();
            _normalIcon?.Dispose();
            Application.Exit();
        }

        // Switches the active filter mode, updates the radio checkmarks, persists
        // the choice, and restarts the hook so the change takes effect at once.
        private static void ApplyFilterMode(string mode, MenuItem repressItem, MenuItem releaseItem)
        {
            if (string.Equals(_config.FilterMode, mode, StringComparison.OrdinalIgnoreCase))
            {
                return; // already in this mode
            }

            _config.FilterMode = mode;
            bool isRelease = string.Equals(mode, "BlockRelease", StringComparison.OrdinalIgnoreCase);
            releaseItem.Checked = isRelease;
            repressItem.Checked = !isRelease;

            SaveConfig();
            RestartFilter();
        }

        private static void RestartFilter()
        {
            try
            {
                _filter?.Stop();
                _filter = new KeyboardHookFilter(_config);
                _filter.Start();
            }
            catch (Exception ex)
            {
                LogLifecycle("FilterRestartError", ex.Message);
            }
        }

        // Starts the low-level mouse hook when mouse debouncing is enabled. A no-op
        // when disabled or already running, so it is safe to call from both startup
        // and the tray toggle.
        private static void StartMouseFilter()
        {
            if (!_config.FilterMouseButtons || _mouseFilter != null)
            {
                return;
            }

            try
            {
                _mouseFilter = new MouseHookFilter(_config);
                _mouseFilter.Start();
            }
            catch (Exception ex)
            {
                _mouseFilter = null;
                LogLifecycle("MouseFilterStartError", ex.Message);
            }
        }

        private static void StopMouseFilter()
        {
            try
            {
                _mouseFilter?.Stop();
            }
            catch (Exception ex)
            {
                LogLifecycle("MouseFilterStopError", ex.Message);
            }
            finally
            {
                _mouseFilter = null;
            }
        }

        private static void UpdateBypassIndicator()
        {
            bool outranks = ElevationDetector.ForegroundOutranksSelf(out string processName, out uint processId);

            if (outranks)
            {
                // Toast on each focus into an elevated window: the first time we
                // enter the bypass state, or when focus moves to a *different*
                // elevated process while still bypassed.
                bool newElevatedFocus = !_bypassActive || processId != _lastToastPid;

                if (!_bypassActive)
                {
                    _notifyIcon.Icon = _warningIcon;
                    _notifyIcon.Text = TooltipBypassed;
                    LogLifecycle("HookBypass",
                        $"foreground process '{processName}' runs with higher privileges (administrator); " +
                        "its keystrokes bypass the filter until a normal window is focused");
                    _bypassActive = true;
                }

                if (newElevatedFocus)
                {
                    _lastToastPid = processId;
                    ShowBypassToast();
                }
            }
            else if (_bypassActive)
            {
                _notifyIcon.Icon = _normalIcon;
                _notifyIcon.Text = TooltipNormal;
                LogLifecycle("HookActive", "foreground window no longer outranks the filter; filtering is active");
                _bypassActive = false;
                _lastToastPid = 0;
            }
        }

        // Brief, focus-safe corner toast shown each time focus moves to an elevated
        // window (where filtering is inactive). Suppressed when disabled in config.
        private static void ShowBypassToast()
        {
            if (_config != null && !_config.ShowElevatedWindowNotice)
            {
                return;
            }

            try { _toast?.Close(); }
            catch { /* a previous toast may already be gone */ }

            // Long-lived because it is actionable: the user needs time to read it and
            // click to elevate. Hovering pauses this countdown (see ToastForm), and
            // moving the pointer away restarts it, so it stays as long as it is needed.
            _toast = new ToastForm(
                "Keyboard Repeat Filter",
                "Paused while an administrator window is active. Click here to run as administrator, or click the close button.",
                10000,
                RestartAsAdmin);
            _toast.FormClosed += (_, __) =>
            {
                _toast?.Dispose();
                _toast = null;
            };
            _toast.Show(); // non-activating; does not take focus
        }

        // Starts the best-effort "newer version available" check. The network call
        // runs on a background thread so it never delays the tray icon or blocks the
        // UI; a short UI timer then surfaces the result (a toast) once it completes.
        private static void StartUpdateCheck()
        {
            if (_config != null && !_config.CheckForUpdates)
            {
                // Fully offline by choice: skip the only network call the app makes.
                return;
            }

            var current = Assembly.GetExecutingAssembly().GetName().Version;

            var thread = new Thread(() =>
            {
                var result = UpdateChecker.CheckForNewer(current);
                _updateResult = result;
                _updateCheckComplete = true;
                if (result.Status == UpdateChecker.Status.UpdateAvailable)
                {
                    LogLifecycle("UpdateAvailable", $"latest={result.Tag}, current={current}");
                }
            })
            {
                IsBackground = true,
                Name = "KeyboardRepeatFilter.UpdateCheck"
            };
            thread.Start();

            // Poll the result on the UI thread, then stop. Polling a volatile flag
            // keeps the check entirely off the UI thread with no cross-thread UI
            // marshalling, matching how _bypassTimer already drives tray updates.
            _updateToastTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _updateToastTimer.Tick += (_, __) =>
            {
                if (!_updateCheckComplete)
                {
                    return;
                }

                _updateToastTimer.Stop();
                MaybeShowUpdateToast();
            };
            _updateToastTimer.Start();
        }

        // Shows a one-time toast when a newer release was found, but only for users
        // who have not disabled nag popups. Those who have stay undisturbed; the
        // About box still tells them a new version is available.
        private static void MaybeShowUpdateToast()
        {
            var update = _updateResult;
            if (update == null || update.Status != UpdateChecker.Status.UpdateAvailable || _updateToastShown)
            {
                return;
            }

            if (_config != null && !_config.ShowElevatedWindowNotice)
            {
                return; // "do not nag" is set: no toast; the About box carries the news.
            }

            _updateToastShown = true;

            try { _toast?.Close(); }
            catch { /* a previous toast may already be gone */ }

            _toast = new ToastForm(
                "Keyboard Repeat Filter",
                $"A newer version ({update.Tag}) is available. Click to open the releases page.",
                10000,
                () => OpenUrl(update.Url));
            _toast.FormClosed += (_, __) =>
            {
                _toast?.Dispose();
                _toast = null;
            };
            _toast.Show(); // non-activating; does not take focus
        }

        // Opens a URL in the default browser, staying resilient if the shell launch
        // is unavailable (the tray app must never crash on a failed launch).
        private static void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch
            {
                // Keep tray app resilient if shell launch is unavailable.
            }
        }

        // Builds a yellow-tinted copy of the tray icon used to flag the bypass
        // state. The tint keeps the icon's shape (transparency is preserved) while
        // shifting its colours toward amber.
        private static Icon BuildWarningIcon(Icon baseIcon)
        {
            using (var src = baseIcon.ToBitmap())
            using (var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var attrs = new ImageAttributes())
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    var matrix = new ColorMatrix(new[]
                    {
                        new[] { 1f, 0f, 0f, 0f, 0f },
                        new[] { 0f, 1f, 0f, 0f, 0f },
                        new[] { 0f, 0f, 0.12f, 0f, 0f }, // strip most blue
                        new[] { 0f, 0f, 0f, 1f, 0f },     // keep alpha (shape)
                        new[] { 0.30f, 0.22f, 0f, 0f, 1f } // lift red/green toward amber
                    });
                    attrs.SetColorMatrix(matrix);
                    g.DrawImage(src, new Rectangle(0, 0, bmp.Width, bmp.Height),
                        0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
                }

                IntPtr hicon = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(hicon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hicon);
                }
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        // Standard report = G915X photo layout, classic = HTML keyboard layout.
        // Both include the verbose daily-count section.
        private static void LaunchHeatmap(bool classic)
        {
            // KeyboardHeatmap.exe lives next to this app and reads config.json from
            // its working directory to resolve the log path, so launch it from here.
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var exePath = Path.Combine(baseDir, "KeyboardHeatmap.exe");

            if (!File.Exists(exePath))
            {
                MessageBox.Show(
                    "KeyboardHeatmap.exe was not found next to the application.\r\n" +
                    "Make sure it is in the same folder as KeyboardRepeatFilter.exe.",
                    "Keyboard Repeat Filter",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            // The heatmap is built from the filter log. If it does not exist yet,
            // KeyboardHeatmap would fail silently, so guide the user instead.
            var logPath = _config?.LogFilePath;
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            {
                MessageBox.Show(
                    "The filter log was not found:\r\n" +
                    (string.IsNullOrWhiteSpace(logPath) ? "(no LogFilePath configured)" : logPath) + "\r\n\r\n" +
                    "The heatmap is generated from this log. To produce one:\r\n\r\n" +
                    "  1. Set \"LogLevel\": \"Trace\" in config.json so filtered keys are recorded.\r\n" +
                    "  2. Check that \"LogFilePath\" in config.json points to a valid, writable path.\r\n" +
                    "  3. Restart the app, type for a while so events are logged, then try again.",
                    "Heatmap",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = classic ? "-v -classic" : "-v",
                    WorkingDirectory = baseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                // KeyboardHeatmap generates the report and opens it in the browser itself.
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Failed to launch KeyboardHeatmap:\r\n" + ex.Message,
                    "Keyboard Repeat Filter",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private static void OnAbout(object sender, EventArgs e)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetName().Version?.ToString() ?? "unknown";
            var repoUrl = "https://github.com/lucduguaysita/G915-Stutter-Fix";

            // Reflect the startup update check here for everyone, including users who
            // disabled the toast. This only reads the cached result, so it never waits
            // on the network: if the background check has not finished (or is still
            // timing out in an airtight environment), it simply says so.
            var update = _updateResult;
            string updateLine;
            string targetUrl = repoUrl;

            if (_config != null && !_config.CheckForUpdates)
            {
                updateLine = "Update check is disabled.\r\n\r\n";
            }
            else if (!_updateCheckComplete || update == null)
            {
                updateLine = "Checking for updates...\r\n\r\n";
            }
            else if (update.Status == UpdateChecker.Status.UpdateAvailable)
            {
                updateLine = $"A newer version ({update.Tag}) is available.\r\n\r\n";
                targetUrl = update.Url;
            }
            else if (update.Status == UpdateChecker.Status.UpToDate)
            {
                updateLine = "You are running the latest version.\r\n\r\n";
            }
            else
            {
                updateLine = "Could not check for updates (no connection?).\r\n\r\n";
            }

            bool updateAvailable = update != null && update.Status == UpdateChecker.Status.UpdateAvailable;
            string prompt = updateAvailable ? "Open the GitHub releases page?" : "Open the GitHub project page?";

            var aboutText =
                "G915 Stutter Fix\r\n" +
                $"Version: {version}\r\n\r\n" +
                updateLine +
                "User-mode keyboard event filter for invalid HID repeats.\r\n\r\n" +
                $"Project: {repoUrl}\r\n" +
                "License: MIT\r\n\r\n" +
                prompt;

            var result = MessageBox.Show(
                aboutText,
                "About G915 Stutter Fix",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);

            if (result == DialogResult.Yes)
            {
                OpenUrl(targetUrl);
            }
        }

        private static void RegisterGlobalExceptionHandlers()
        {
            Application.ThreadException += (sender, args) =>
            {
                LogShutdown("UnhandledThreadException", args.Exception);
            };

            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                LogShutdown(args.IsTerminating ? "UnhandledExceptionTerminating" : "UnhandledException", ex);
            };
        }

        private static void LogShutdown(string reason, Exception ex = null)
        {
            if (_shutdownLogged)
            {
                return;
            }

            _shutdownLogged = true;
            var uptime = DateTime.UtcNow - _startedAtUtc;
            var message =
                $"reason={reason}, uptimeSec={uptime.TotalSeconds:F1}, pid={Process.GetCurrentProcess().Id}";

            if (ex != null)
            {
                message += $", exception={ex.GetType().Name}: {ex.Message}";
            }

            LogLifecycle("Shutdown", message);

            // The writer is a background thread, so on a terminating exception the
            // process can die before this line reaches disk. Wait briefly for the
            // queue to drain, but leave the writer running: a handled
            // Application.ThreadException does not end the session, and logging must
            // survive it.
            FilterLog.WaitForDrain(500);
        }

        private static void LogLifecycle(string phase, string details)
        {
            // FilterLog owns the file, the directory, and every failure mode; this is
            // just the line. It is the same writer the hook threads use, so lifecycle
            // and filtered events stay in true order in the log.
            FilterLog.Write($"{phase}: {details}");
        }

        private static string ConfigFilePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");

        private static FilterConfig LoadConfig()
        {
            var configPath = ConfigFilePath;

            if (!File.Exists(configPath))
            {
                return new FilterConfig();
            }

            try
            {
                var json = File.ReadAllText(configPath);
                return JsonConvert.DeserializeObject<FilterConfig>(json) ?? new FilterConfig();
            }
            catch (Exception)
            {
                // Silently fail and use defaults for a tray application.
                // Consider adding logging here for diagnostics.
                return new FilterConfig();
            }
        }

        // Records which profile should load at startup by writing DefaultProfile
        // into config.json. It always targets config.json, because that is the only
        // file consulted for the startup default at launch. Pass a profile file name
        // to set it, or null to clear it so the app starts on config.json again.
        private static void PersistDefaultProfile(string profileFileName)
        {
            string value = string.IsNullOrWhiteSpace(profileFileName) ? null : profileFileName;

            // When config.json is itself the active save target, fold the change into
            // the normal save so the in-memory config and the file stay in step (a
            // later SaveConfig would otherwise rewrite config.json from _config and
            // clobber a direct edit here).
            if (PathsEqual(_activeConfigPath, ConfigFilePath))
            {
                _config.DefaultProfile = value;
                SaveConfig();
                LogLifecycle("DefaultProfileSaved", value ?? "cleared (start on config.json)");
                return;
            }

            // A profile is active, so config.json is not the save target. Edit only
            // its DefaultProfile on disk, preserving config.json's own settings and
            // leaving the active profile file untouched.
            try
            {
                var path = ConfigFilePath;
                var obj = File.Exists(path)
                    ? JToken.Parse(File.ReadAllText(path)) as JObject ?? new JObject()
                    : new JObject();

                if (value == null)
                {
                    obj.Remove("DefaultProfile");
                }
                else
                {
                    obj["DefaultProfile"] = value;
                }

                File.WriteAllText(path, obj.ToString(Formatting.Indented));
                LogLifecycle("DefaultProfileSaved", value ?? "cleared (start on config.json)");
            }
            catch (Exception ex)
            {
                LogLifecycle("DefaultProfileSaveError", ex.Message);
            }
        }

        // Loads the profile named in config.json's DefaultProfile (if any) as the
        // live configuration at startup, so the app comes up on that profile instead
        // of config.json. No-op when DefaultProfile is unset, points back at
        // config.json, or names a file that is missing/unreadable; in those cases the
        // app stays on the already-loaded config.json. Runs before the hook is
        // created, so no filter restart is needed here.
        private static void ApplyDefaultProfileAtStartup()
        {
            var name = _config?.DefaultProfile;
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            string path = ResolveProfilePath(name);
            if (path == null)
            {
                LogLifecycle("DefaultProfileMissing", $"DefaultProfile='{name}' was not found; staying on config.json");
                return;
            }

            if (PathsEqual(path, ConfigFilePath))
            {
                return; // DefaultProfile points at config.json: nothing to switch.
            }

            try
            {
                var cfg = JsonConvert.DeserializeObject<FilterConfig>(File.ReadAllText(path));
                if (cfg == null)
                {
                    LogLifecycle("DefaultProfileLoadError", $"file={Path.GetFileName(path)} deserialized to null; staying on config.json");
                    return;
                }

                _config = cfg;
                _activeConfigPath = path;
                FilterLog.Configure(_config.LogFilePath);
                LogLifecycle("DefaultProfileActivated", $"file={Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                LogLifecycle("DefaultProfileLoadError", $"file={Path.GetFileName(path)}, {ex.Message}; staying on config.json");
            }
        }

        // Resolves a DefaultProfile value to a full path in the app folder, accepting
        // the name with or without the ".json" extension (e.g. "WoW" or "WoW.json").
        // Returns null when no matching file exists.
        private static string ResolveProfilePath(string name)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string direct = Path.Combine(baseDir, name);
            if (File.Exists(direct))
            {
                return direct;
            }

            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                string withExt = Path.Combine(baseDir, name + ".json");
                if (File.Exists(withExt))
                {
                    return withExt;
                }
            }

            return null;
        }

        // Property names that identify a KeyboardRepeatFilter config file. A *.json
        // in the app folder is treated as a profile when it shares at least two.
        private static readonly HashSet<string> ConfigSignatureKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "LogLevel", "LogFilePath", "FilterMode", "ShowElevatedWindowNotice", "RunAsAdmin",
                "MinRepeatIntervalMs", "ExcludedKeys", "ExcludedVkCodes", "PerKeyMinRepeatIntervalMs",
                "FilterMouseButtons", "MouseMinRepeatIntervalMs", "ExcludedMouseButtons", "HeatmapDays"
            };

        // Every *.json in the app folder that looks like one of our config files,
        // as (full path, display name) pairs.
        private static List<(string Path, string Name)> FindProfileFiles()
        {
            var list = new List<(string, string)>();
            try
            {
                foreach (var path in Directory.GetFiles(AppDomain.CurrentDomain.BaseDirectory, "*.json"))
                {
                    if (LooksLikeConfig(path))
                        list.Add((path, Path.GetFileNameWithoutExtension(path)));
                }
            }
            catch (Exception ex)
            {
                LogLifecycle("ProfileScanError", ex.Message);
            }
            return list;
        }

        private static bool LooksLikeConfig(string path)
        {
            try
            {
                if (!(JToken.Parse(File.ReadAllText(path)) is JObject obj))
                    return false;

                int matches = 0;
                foreach (var prop in obj.Properties())
                    if (ConfigSignatureKeys.Contains(prop.Name)) matches++;

                return matches >= 2;
            }
            catch
            {
                return false; // unreadable or not JSON => not a profile
            }
        }

        // Loads the given config file as the live configuration, makes it the target
        // for subsequent saves, and restarts the filters. Returns false on failure.
        private static bool ActivateProfile(string path)
        {
            FilterConfig cfg;
            try
            {
                cfg = JsonConvert.DeserializeObject<FilterConfig>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                LogLifecycle("ProfileLoadError", $"file={Path.GetFileName(path)}, {ex.Message}");
                MessageBox.Show(
                    "Could not load profile:\r\n" + Path.GetFileName(path) + "\r\n\r\n" + ex.Message,
                    "Keyboard Repeat Filter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (cfg == null)
                return false;

            _config = cfg;
            _activeConfigPath = path;
            FilterLog.Configure(_config.LogFilePath);
            RestartFilter();
            // Re-evaluate the mouse hook against the new profile's settings.
            StopMouseFilter();
            StartMouseFilter();
            LogLifecycle("ProfileActivated", $"file={Path.GetFileName(path)}");
            return true;
        }

        // Handles a profile chosen from the tray. Normally the pick also becomes the
        // startup default; but while a game is running it is treated as a transient
        // in-game override that suspends auto-switching and reverts when the game
        // exits (part of the game-profile feature contributed by Timmaykc).
        private static void OnProfilePicked(string filePath)
        {
            string prevActive = _activeConfigPath;
            if (!ActivateProfile(filePath)) return;

            RefreshTrayForActiveProfile();

            if (_runningGameExe != null)
            {
                // Remember the base to revert to on game exit, unless a game swap
                // already captured it.
                if (!_gameProfileActive) _preGameProfilePath = prevActive;
                _gameProfileActive = true;
                _manualOverrideDuringGame = true;
                LogLifecycle("GameManualOverride", $"game={_runningGameExe} -> {Path.GetFileName(filePath)} (held until game exits)");
                UpdateGameStatusItem();
                return;
            }

            // Selecting a profile also makes it the startup default: record it in
            // config.json so the next launch (including Windows sign-in via Autostart)
            // comes up on it. Selecting config.json clears the default.
            PersistDefaultProfile(PathsEqual(filePath, ConfigFilePath) ? null : Path.GetFileName(filePath));
        }

        // Re-points the tray radio/toggle checkmarks at whatever profile is now live,
        // used after both manual and game-triggered profile swaps.
        private static void RefreshTrayForActiveProfile()
        {
            if (_profileMenuItems != null)
            {
                foreach (var kv in _profileMenuItems)
                    kv.Value.Checked = PathsEqual(kv.Key, _activeConfigPath);
            }

            bool rel = string.Equals(_config.FilterMode, "BlockRelease", StringComparison.OrdinalIgnoreCase);
            if (_repressItem != null) _repressItem.Checked = !rel;
            if (_releaseItem != null) _releaseItem.Checked = rel;
            if (_mouseItem != null) _mouseItem.Checked = _config.FilterMouseButtons;
            if (_noticeItem != null) _noticeItem.Checked = !_config.ShowElevatedWindowNotice;
            if (_adminItem != null) _adminItem.Checked = _config.RunAsAdmin;
        }

        // Raised on the UI thread when a known game starts. Overlays the matching
        // profile on top of the base profile, unless a manual in-game override is in
        // effect or the game maps to no/unknown profile.
        private static void OnGameStarted(string exe)
        {
            _runningGameExe = exe;

            if (!_config.AutoSwitchProfilesForGames || _manualOverrideDuringGame)
            {
                UpdateGameStatusItem();
                return;
            }

            string profileName = ResolveGameProfileName(exe);
            if (string.IsNullOrWhiteSpace(profileName))
            {
                UpdateGameStatusItem();
                return;
            }

            string targetPath = ResolveProfilePath(profileName);
            if (targetPath == null)
            {
                LogLifecycle("GameProfileMissing", $"game={exe}, profile='{profileName}' not found; leaving profile unchanged");
                UpdateGameStatusItem();
                return;
            }

            if (PathsEqual(targetPath, _activeConfigPath))
            {
                UpdateGameStatusItem(); // already on the right profile
                return;
            }

            _preGameProfilePath = _activeConfigPath;
            if (ActivateProfile(targetPath))
            {
                _gameProfileActive = true;
                RefreshTrayForActiveProfile();
                LogLifecycle("GameProfileActivated", $"game={exe} -> {Path.GetFileName(targetPath)}");
            }
            else
            {
                _preGameProfilePath = null;
            }
            UpdateGameStatusItem();
        }

        // Raised on the UI thread when the last known game exits. Reverts to the base
        // profile captured when the overlay was applied and clears any manual override.
        private static void OnGameStopped()
        {
            string exe = _runningGameExe;
            _runningGameExe = null;
            _manualOverrideDuringGame = false;

            if (_gameProfileActive)
            {
                string revertTo = _preGameProfilePath ?? ConfigFilePath;
                if (ActivateProfile(revertTo))
                {
                    RefreshTrayForActiveProfile();
                    LogLifecycle("GameProfileReverted", $"game={exe ?? "(unknown)"} exited -> {Path.GetFileName(revertTo)}");
                }
                _gameProfileActive = false;
            }

            _preGameProfilePath = null;
            UpdateGameStatusItem();
        }

        // Profile name for a detected game: an explicit GameProfileMap entry (matched
        // case-insensitively, since Newtonsoft rebuilds the map with a default
        // comparer on load), else the shared DefaultGameProfile.
        private static string ResolveGameProfileName(string exe)
        {
            if (_config.GameProfileMap != null)
            {
                foreach (var kv in _config.GameProfileMap)
                {
                    if (string.Equals(kv.Key, exe, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                        return kv.Value;
                }
            }
            return _config.DefaultGameProfile;
        }

        // Tray toggle for the whole feature. Enabling starts the watcher; disabling
        // reverts any active game profile and stops watching.
        private static void ToggleAutoGameSwitch()
        {
            _config.AutoSwitchProfilesForGames = !_config.AutoSwitchProfilesForGames;
            _autoGameItem.Checked = _config.AutoSwitchProfilesForGames;
            SaveConfig();

            if (_config.AutoSwitchProfilesForGames)
            {
                _gameWatcher.SetKnownGames(LoadKnownGameExes());
                _gameWatcher.Start();
                LogLifecycle("GameAutoSwitch", "enabled");
            }
            else
            {
                if (_gameProfileActive || _runningGameExe != null) OnGameStopped();
                _gameWatcher.Stop();
                LogLifecycle("GameAutoSwitch", "disabled");
            }
            UpdateGameStatusItem();
        }

        // Tray: pick any program and the profile to activate while that program is
        // running. The executable is stored by file name in GameProfileMap, which the
        // watcher already treats as a known game, so it does not have to appear on
        // the downloaded games list.
        private static void AddCustomExecutable()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "Choose an executable";
                dialog.Filter = "Programs (*.exe)|*.exe";
                dialog.CheckFileExists = true;
                dialog.Multiselect = false;

                if (ShowDialogInFront(dialog) != DialogResult.OK)
                    return;

                string exeName = Path.GetFileName(dialog.FileName);
                if (!IsSwitchableExeName(exeName))
                {
                    ShowMessage(
                        "Choose a program file ending in .exe.",
                        "Game profile switching", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                if (IsAppCompanionExe(exeName))
                {
                    ShowMessage(
                        exeName + " is part of this app and cannot be used for profile switching.",
                        "Game profile switching", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                string existing = FindMappedProfile(exeName);
                if (existing != null)
                {
                    var replace = ShowMessage(
                        exeName + " already switches to " + existing + ".\r\n\r\nReplace that profile?",
                        "Game profile switching", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (replace != DialogResult.Yes)
                        return;
                }

                string profile = PromptForProfile(exeName, existing);
                if (profile == null)
                    return;

                if (!CommitGameProfileMapping(exeName, profile))
                    return;

                string extra = GameAutoSwitchEnabled
                    ? ""
                    : "\r\n\r\nAuto-switch is off. Turn on \"Auto-switch profiles for games\" for this to take effect.";
                ShowMessage(
                    exeName + " will switch to the " + profile + " profile while it is running." + extra,
                    "Game profile switching", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        // Filled before the submenu is shown. Rebuilding inside this item's own
        // Popup is too late: Windows has already created the menu from the previous
        // items, so a clear-and-add there leaves the click with nothing to open.
        // Clicking an entry removes that mapping.
        private static void RebuildMappedExeMenu(MenuItem menu)
        {
            menu.MenuItems.Clear();

            var entries = new List<KeyValuePair<string, string>>();
            if (_config?.GameProfileMap != null)
            {
                foreach (var kv in _config.GameProfileMap)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    entries.Add(new KeyValuePair<string, string>(kv.Key.Trim(), kv.Value ?? ""));
                }
            }

            if (entries.Count == 0)
            {
                menu.MenuItems.Add(new MenuItem("(none)") { Enabled = false });
                return;
            }

            entries.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            menu.MenuItems.Add(new MenuItem("Click an entry to remove it") { Enabled = false });
            menu.MenuItems.Add(new MenuItem("-"));

            foreach (var kv in entries)
            {
                string exe = kv.Key;
                string profile = string.IsNullOrWhiteSpace(kv.Value) ? "(default game profile)" : kv.Value;
                var item = new MenuItem(MenuLabel(exe + "  →  " + profile));
                item.Click += (s, e) => ConfirmRemoveMappedExe(exe);
                menu.MenuItems.Add(item);
            }
        }

        private static void ConfirmRemoveMappedExe(string exeName)
        {
            string profile = FindMappedProfile(exeName);
            string usingProfile = string.IsNullOrWhiteSpace(profile) ? "its current profile" : "the " + profile + " profile";
            var answer = ShowMessage(
                "Stop switching profiles for " + exeName + "?\r\n\r\n" +
                "It will no longer switch to " + usingProfile + ". If it is still on the downloaded game list, it will use the default game profile instead.",
                "Game profile switching", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes)
                return;

            RemoveMappedExeKey(exeName);
            bool saved = WriteGameProfileMapping(exeName, null);
            ApplyKnownGames(exeName);
            LogLifecycle("GameProfileUnmapped", exeName);
            UpdateGameStatusItem();
            if (!saved)
                return;
        }

        // Returns the profile file name (no extension) the user picked, or null if
        // they cancelled or there is nothing to pick.
        private static string PromptForProfile(string exeName, string currentProfile)
        {
            var profiles = FindProfileFiles();
            if (profiles.Count == 0)
            {
                ShowMessage(
                    "No profiles were found next to the application.\r\nAdd a profile .json file in this folder first.",
                    "Game profile switching", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }

            using (var form = new Form())
            {
                form.Text = "Custom executable";
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false;
                form.MaximizeBox = false;
                form.ShowInTaskbar = true;
                form.TopMost = true;
                form.AutoScaleMode = AutoScaleMode.Font;
                form.ClientSize = new Size(420, 128);

                var label = new Label
                {
                    Text = "When " + exeName + " is running, switch to:",
                    Left = 12,
                    Top = 12,
                    Width = 396,
                    Height = 32
                };
                var combo = new ComboBox
                {
                    Left = 12,
                    Top = 48,
                    Width = 396,
                    DropDownStyle = ComboBoxStyle.DropDownList
                };
                foreach (var profile in profiles)
                {
                    string caption = PathsEqual(profile.Path, ConfigFilePath)
                        ? "(default) " + profile.Name
                        : profile.Name;
                    combo.Items.Add(caption);
                }

                int selected = IndexOfProfile(profiles, currentProfile);
                if (selected < 0) selected = IndexOfProfile(profiles, _config?.DefaultGameProfile);
                if (selected < 0) selected = IndexOfProfile(profiles, Path.GetFileNameWithoutExtension(_activeConfigPath ?? ""));
                combo.SelectedIndex = selected >= 0 ? selected : 0;

                var ok = new Button { Text = "Add", DialogResult = DialogResult.OK, Left = 232, Top = 88, Width = 84 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 324, Top = 88, Width = 84 };
                form.AcceptButton = ok;
                form.CancelButton = cancel;
                form.Controls.Add(label);
                form.Controls.Add(combo);
                form.Controls.Add(ok);
                form.Controls.Add(cancel);

                if (ShowDialogInFront(form) != DialogResult.OK || combo.SelectedIndex < 0)
                    return null;

                return profiles[combo.SelectedIndex].Name;
            }
        }

        private static int IndexOfProfile(List<(string Path, string Name)> profiles, string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName))
                return -1;

            string bare = profileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(profileName)
                : profileName;

            for (int i = 0; i < profiles.Count; i++)
            {
                if (string.Equals(profiles[i].Name, bare, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        // True when auto-switch is on from the user's point of view. The tray
        // checkmark is the source of truth: loading a game profile replaces _config,
        // and that file often omits AutoSwitchProfilesForGames (so it reads as off)
        // even while the watcher is still running.
        private static bool GameAutoSwitchEnabled =>
            _autoGameItem != null ? _autoGameItem.Checked : (_config != null && _config.AutoSwitchProfilesForGames);

        private static bool IsSwitchableExeName(string exeName)
        {
            return !string.IsNullOrWhiteSpace(exeName)
                && exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && exeName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        // The filter, the heatmap, and the game-list updater are always running or
        // short-lived companions. Mapping one of them would switch profiles for the
        // whole time this app is open, or not at all.
        private static bool IsAppCompanionExe(string exeName)
        {
            return string.Equals(exeName, "KeyboardRepeatFilter.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(exeName, "KeyboardHeatmap.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(exeName, "GameListUpdater.exe", StringComparison.OrdinalIgnoreCase);
        }

        private static string FindMappedProfile(string exeName)
        {
            if (_config?.GameProfileMap == null || string.IsNullOrWhiteSpace(exeName))
                return null;

            foreach (var kv in _config.GameProfileMap)
            {
                if (string.Equals(kv.Key, exeName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return kv.Value;
            }
            return null;
        }

        private static void RemoveMappedExeKey(string exeName)
        {
            if (_config?.GameProfileMap == null || string.IsNullOrWhiteSpace(exeName))
                return;

            string found = null;
            foreach (var key in _config.GameProfileMap.Keys)
            {
                if (string.Equals(key, exeName, StringComparison.OrdinalIgnoreCase))
                {
                    found = key;
                    break;
                }
            }
            if (found != null)
                _config.GameProfileMap.Remove(found);
        }

        // Updates the live map and writes the single entry into every config that
        // should still have it after a game exits: the active file, config.json, and
        // the profile to restore. profileName null removes the entry. Returns false
        // when a write failed (the caller should not announce success).
        private static bool CommitGameProfileMapping(string exeName, string profileName)
        {
            if (_config.GameProfileMap == null)
                _config.GameProfileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            RemoveMappedExeKey(exeName);
            _config.GameProfileMap[exeName] = profileName;

            bool saved = WriteGameProfileMapping(exeName, profileName);
            ApplyKnownGames(exeName);
            LogLifecycle("GameProfileMapped", exeName + " -> " + profileName);
            UpdateGameStatusItem();
            return saved;
        }

        private static void ApplyKnownGames(string changedExe)
        {
            if (_gameWatcher == null || !GameAutoSwitchEnabled)
                return;

            // Snapshot before the poll. A none->running transition is handled by
            // OnGameStarted. A game that was already running is left on its current
            // profile by the watcher, so a mapping change for that same executable
            // has to be applied here.
            string alreadyRunning = _runningGameExe;
            _gameWatcher.SetKnownGames(LoadKnownGameExes());
            _gameWatcher.Start();
            _gameWatcher.PollNow();

            if (alreadyRunning != null
                && string.Equals(alreadyRunning, changedExe, StringComparison.OrdinalIgnoreCase)
                && string.Equals(alreadyRunning, _runningGameExe, StringComparison.OrdinalIgnoreCase))
            {
                ReapplyRunningGameProfile();
            }
        }

        // Points the running game at whatever profile its mapping now names. Keeps
        // the profile to restore on exit when one was already captured.
        private static void ReapplyRunningGameProfile()
        {
            if (_manualOverrideDuringGame || string.IsNullOrEmpty(_runningGameExe))
                return;

            string profileName = ResolveGameProfileName(_runningGameExe);
            if (string.IsNullOrWhiteSpace(profileName))
            {
                UpdateGameStatusItem();
                return;
            }

            string targetPath = ResolveProfilePath(profileName);
            if (targetPath == null)
            {
                LogLifecycle("GameProfileMissing", $"game={_runningGameExe}, profile='{profileName}' not found; leaving profile unchanged");
                UpdateGameStatusItem();
                return;
            }

            if (PathsEqual(targetPath, _activeConfigPath))
            {
                UpdateGameStatusItem();
                return;
            }

            if (!_gameProfileActive)
                _preGameProfilePath = _activeConfigPath;

            if (ActivateProfile(targetPath))
            {
                _gameProfileActive = true;
                RefreshTrayForActiveProfile();
                LogLifecycle("GameProfileActivated", $"game={_runningGameExe} -> {Path.GetFileName(targetPath)}");
            }
            UpdateGameStatusItem();
        }

        private static bool WriteGameProfileMapping(string exeName, string profileNameOrNull)
        {
            bool ok = true;
            foreach (var path in GameProfileMapTargets())
            {
                if (!PatchGameProfileMapEntry(path, exeName, profileNameOrNull))
                    ok = false;
            }

            if (!ok)
            {
                ShowMessage(
                    "The mapping was updated for this session, but it could not be saved to every profile file.\r\n\r\nSee the log for GameProfileMapSaveError.",
                    "Game profile switching", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return ok;
        }

        // Active profile, the base config.json (the file documented for this map and
        // the one loaded before a startup profile), and the profile a running game
        // will revert to. Duplicates are skipped.
        private static List<string> GameProfileMapTargets()
        {
            var targets = new List<string>();
            AddMapTarget(targets, _activeConfigPath ?? ConfigFilePath);
            AddMapTarget(targets, ConfigFilePath);
            AddMapTarget(targets, _preGameProfilePath);
            return targets;
        }

        private static void AddMapTarget(List<string> targets, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            foreach (var existing in targets)
            {
                if (PathsEqual(existing, path))
                    return;
            }
            targets.Add(path);
        }

        // Inserts or removes one GameProfileMap entry. A file that does not have a
        // map yet is given the built-in default map first, so adding a program does
        // not drop the WoW mappings that were only implied by the code defaults, and
        // removing one of those defaults stays removed. Other settings in the file
        // are left as they are. Returns false on failure.
        private static bool PatchGameProfileMapEntry(string path, string exeName, string profileNameOrNull)
        {
            try
            {
                var obj = File.Exists(path)
                    ? JToken.Parse(File.ReadAllText(path)) as JObject ?? new JObject()
                    : new JObject();

                JObject map = obj["GameProfileMap"] is JObject existing
                    ? (JObject)existing.DeepClone()
                    : DefaultGameProfileMap();

                var remove = new List<string>();
                foreach (var prop in map.Properties())
                {
                    if (string.Equals(prop.Name, exeName, StringComparison.OrdinalIgnoreCase))
                        remove.Add(prop.Name);
                }
                foreach (var name in remove)
                    map.Remove(name);

                if (profileNameOrNull != null)
                    map[exeName] = profileNameOrNull;

                obj["GameProfileMap"] = map;
                File.WriteAllText(path, obj.ToString(Formatting.Indented));
                return true;
            }
            catch (Exception ex)
            {
                LogLifecycle("GameProfileMapSaveError", path + ": " + ex.Message);
                return false;
            }
        }

        // The map a config file behaves as when it omits GameProfileMap. Taken from
        // a fresh FilterConfig so the tray and the code defaults cannot drift.
        private static JObject DefaultGameProfileMap()
        {
            var map = new JObject();
            var defaults = new FilterConfig().GameProfileMap;
            if (defaults == null)
                return map;

            foreach (var kv in defaults)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    map[kv.Key] = kv.Value;
            }
            return map;
        }

        // A tray menu treats '&' as an accelerator marker.
        private static string MenuLabel(string text) =>
            string.IsNullOrEmpty(text) ? "" : text.Replace("&", "&&");

        // Shows a dialog in front of other windows. The app has no main window, so an
        // unowned dialog from the tray often opens behind whatever is focused.
        private static DialogResult ShowDialogInFront(CommonDialog dialog)
        {
            using (var owner = CreateDialogOwner())
            {
                owner.Show();
                return dialog.ShowDialog(owner);
            }
        }

        private static DialogResult ShowDialogInFront(Form dialog)
        {
            using (var owner = CreateDialogOwner())
            {
                owner.Show();
                var result = dialog.ShowDialog(owner);
                // Drop ownership before the owner is disposed. Disposing an owner
                // also disposes the dialog it owns, and the caller still reads the
                // form after this returns.
                dialog.Owner = null;
                return result;
            }
        }

        private static DialogResult ShowMessage(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            using (var owner = CreateDialogOwner())
            {
                owner.Show();
                return MessageBox.Show(owner, text, caption, buttons, icon);
            }
        }

        private static Form CreateDialogOwner()
        {
            return new Form
            {
                TopMost = true,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.None,
                Size = new Size(1, 1),
                Opacity = 0
            };
        }

        // Reflects the current game-switch state in the disabled status line so the
        // user can see whether a game is detected and which override is in effect.
        private static void UpdateGameStatusItem()
        {
            if (_gameStatusItem == null) return;

            if (!_config.AutoSwitchProfilesForGames)
                _gameStatusItem.Text = "Auto-switch is off";
            else if (_runningGameExe == null)
                _gameStatusItem.Text = "No game detected";
            else if (_manualOverrideDuringGame)
                _gameStatusItem.Text = $"Manual override until {_runningGameExe} closes";
            else if (_gameProfileActive)
                _gameStatusItem.Text = $"In game: {_runningGameExe} ({Path.GetFileNameWithoutExtension(_activeConfigPath)})";
            else
                _gameStatusItem.Text = $"In game: {_runningGameExe}";
        }

        // The set of executables the watcher treats as games: every GameProfileMap
        // key (so explicit mappings work even before any list is downloaded) plus
        // every entry in games.txt (written next to the app by GameListUpdater.exe).
        private static HashSet<string> LoadKnownGameExes()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_config.GameProfileMap != null)
            {
                foreach (var key in _config.GameProfileMap.Keys)
                    if (!string.IsNullOrWhiteSpace(key)) set.Add(key.Trim());
            }

            try
            {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "games.txt");
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        var t = line.Trim();
                        if (t.Length == 0 || t[0] == '#') continue;
                        set.Add(t);
                    }
                }
            }
            catch (Exception ex)
            {
                LogLifecycle("GameListLoadError", ex.Message);
            }

            return set;
        }

        // Runs the network-isolated GameListUpdater.exe on a background thread so the
        // up-to-45s download never freezes the tray, then reports the outcome and
        // reloads games.txt on the UI thread via a short poll timer, mirroring how the
        // startup update check is surfaced.
        private static void StartGameListUpdate()
        {
            if (_gameListCheckRunning) return;

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var exePath = Path.Combine(baseDir, "GameListUpdater.exe");
            if (!File.Exists(exePath))
            {
                MessageBox.Show(
                    "GameListUpdater.exe was not found next to the application.\r\n" +
                    "Make sure it is in the same folder as KeyboardRepeatFilter.exe.",
                    "Game list", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _gameListCheckRunning = true;
            _gameListResult = null;

            var thread = new Thread(() =>
            {
                var r = new GameListUpdateResult();
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        WorkingDirectory = baseDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        r.Output = p.StandardOutput.ReadToEnd();
                        r.Error = p.StandardError.ReadToEnd();
                        p.WaitForExit();
                        r.Code = p.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    r.Code = 2;
                    r.Error = ex.Message;
                }
                _gameListResult = r;
            })
            {
                IsBackground = true,
                Name = "KeyboardRepeatFilter.GameListUpdate"
            };
            thread.Start();

            var timer = new System.Windows.Forms.Timer { Interval = 400 };
            timer.Tick += (_, __) =>
            {
                var r = _gameListResult;
                if (r == null) return;

                timer.Stop();
                timer.Dispose();
                _gameListResult = null;
                _gameListCheckRunning = false;

                // Pick up any freshly written games.txt for the running watcher.
                if (_config.AutoSwitchProfilesForGames && _gameWatcher != null)
                    _gameWatcher.SetKnownGames(LoadKnownGameExes());

                string detail = (r.Code == 2
                    ? (string.IsNullOrWhiteSpace(r.Error) ? r.Output : r.Error)
                    : r.Output)?.Trim();

                string message =
                    r.Code == 0 ? "Game list updated." :
                    r.Code == 1 ? "Game list is already up to date." :
                                  "Could not update the game list.";
                if (!string.IsNullOrWhiteSpace(detail)) message += "\r\n\r\n" + detail;

                LogLifecycle("GameListUpdate", $"exit={r.Code}, {detail}");
                MessageBox.Show(message, "Game list", MessageBoxButtons.OK,
                    r.Code == 2 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            };
            timer.Start();
        }

        private static bool PathsEqual(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        }

        private static void SaveConfig()
        {
            try
            {
                var settings = new JsonSerializerSettings
                {
                    Formatting = Formatting.Indented,
                    NullValueHandling = NullValueHandling.Ignore
                };
                File.WriteAllText(_activeConfigPath ?? ConfigFilePath, JsonConvert.SerializeObject(_config, settings));
            }
            catch (Exception ex)
            {
                LogLifecycle("ConfigSaveError", ex.Message);
            }
        }
    }
}
