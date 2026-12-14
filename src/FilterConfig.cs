using System;
using System.Collections.Generic;

namespace KeyboardRepeatFilter
{
    public sealed class FilterConfig
    {
        public string LogLevel { get; set; } = "Info";
        public string LogFilePath { get; set; } = "C:\\Temp\\KeyboardRepeatFilter.log";

        // Optional profile to load automatically at startup instead of staying on
        // config.json. The value is a profile file name in the application folder,
        // with or without the ".json" extension, e.g. "WoW" or "WoW.json". When set
        // and the file exists, the app boots straight into that profile (its tray
        // toggles, filter mode, and RunAsAdmin all take effect from launch); later
        // tray edits save back into the activated profile, not config.json. Empty or
        // missing means start on config.json as before. Only read from config.json;
        // it is not chained from within an activated profile.
        public string DefaultProfile { get; set; }

        // Heatmap time window. "all" (default) charts the entire log; otherwise a
        // positive number of days, counted back from the moment the heatmap is run,
        // so older log entries are skipped. Read by KeyboardHeatmap; the main app
        // only needs to round-trip it so the value survives config saves.
        public string HeatmapDays { get; set; } = "all";

        // Master switch for how a stutter is filtered:
        //   "BlockRepress" (default) - the original behaviour. Let the spurious
        //       key-up through and block the duplicate key-down that follows it.
        //       Best for character keys (stops "aa" when you typed "a").
        //   "BlockRelease" - withhold the spurious key-up and, if a bounce
        //       key-down follows within the threshold, drop both so the key stays
        //       logically held. Best for held modifiers (Ctrl/Shift) and game
        //       movement keys, at the cost of deferring every release by up to the
        //       threshold. Any unrecognised value falls back to "BlockRepress".
        public string FilterMode { get; set; } = "BlockRepress";

        // When true (default), a brief corner notification appears each time focus
        // moves to a window running as administrator, where filtering is inactive.
        // Set to false to suppress just the popup; the tray icon still turns yellow,
        // the tooltip still updates, and the event is still logged.
        public bool ShowElevatedWindowNotice { get; set; } = true;

        // Sticky elevation. When true, the app relaunches itself with administrator
        // rights (via a UAC prompt) on every launch if it is not already elevated,
        // so the hook can filter input for elevated windows without re-choosing
        // "Always run as administrator" each time. Toggled from the tray menu. Note
        // that, by design, a UAC consent prompt appears on each unelevated launch.
        public bool RunAsAdmin { get; set; } = false;

        public double MinRepeatIntervalMs { get; set; } = 28.0;

        // Opt-in safeguard for hardware tokens that "type" at machine speed, such as
        // a YubiKey emitting a one-time password. Those devices send dozens of real
        // key events only milliseconds apart, so any repeated character (common in
        // YubiKey modhex OTPs, e.g. "uu") looks exactly like a stutter, gets dropped,
        // and the code fails to authenticate. When true, the filter recognises a
        // sustained burst of key-downs far faster than a human can type and suspends
        // filtering for its duration so the repeats pass through. Off by default and
        // exposed only in config (no tray item): a normal keyboard never reaches the
        // burst threshold, so leaving it off preserves the original behaviour exactly,
        // and only the rare user who types secrets with such a device needs it.
        public bool BurstBypass { get; set; } = false;

        // Opt-in: also debounce keystrokes that arrived as synthetic input rather than
        // from a physical keyboard. Off by default, and it should stay off on an
        // ordinary desktop.
        //
        // Windows tags every keystroke that came from SendInput, and the filter
        // normally passes those straight through: software-generated input cannot be
        // hardware chatter, and debouncing it corrupts the tools that rely on it.
        // Text expanders, Grammarly's inline corrections, and key remappers such as
        // AutoHotkey all retype text this way, often faster than a human and sometimes
        // with doubled letters, which looks exactly like the stutter this app removes.
        //
        // The exception is a machine you reach through remote-desktop software (RDP,
        // RustDesk, VNC). There, the keystrokes of the person at the keyboard arrive as
        // synthetic input injected by the remote-desktop client, so the filter has
        // nothing to act on and the stutter of the *client's* keyboard lands in the
        // session unfiltered. Turning this on lets a copy running on the remote machine
        // debounce that stream as a last resort.
        //
        // It is a last resort because the timing is no longer the keyboard's: the
        // events have crossed a network, and key bounce is a sub-30ms event that
        // network jitter alone can stretch past the threshold or fabricate. Filtering
        // on the machine the keyboard is physically attached to is still the reliable
        // answer; this switch is for when that is not possible. Expect to raise
        // MinRepeatIntervalMs, and expect remappers and text expanders on the same
        // machine to be debounced along with everything else.
        //
        // Key-ups this app re-injects itself (BlockRelease mode) are always passed
        // through regardless of this setting; they carry a private marker.
        public bool FilterSyntheticKeys { get; set; } = false;

        // When true (default), the app makes a single best-effort request to the
        // GitHub releases API at startup to see whether a newer version exists (no
        // data is sent, nothing is downloaded). Set to false to keep the app fully
        // offline: the check is skipped entirely and the About box reports it as
        // disabled. The only outbound network access the app ever makes is this check.
        public bool CheckForUpdates { get; set; } = true;

        // Master switch for mouse-button debouncing. When true, a separate
        // low-level mouse hook drops a button-down that arrives within
        // MouseMinRepeatIntervalMs of that button's previous button-up, which
        // suppresses the phantom second click produced by a chattering mouse
        // switch. Disabled by default so the app's behaviour is unchanged for
        // users who only need keyboard filtering.
        public bool FilterMouseButtons { get; set; } = false;

        // Debounce window for mouse buttons (milliseconds). Keep this well below
        // the interval of an intentional double-click (typically 100ms+) so real
        // double-clicks are preserved; switch chatter bounces in well under this.
        public double MouseMinRepeatIntervalMs { get; set; } = 50.0;

        // Mouse buttons that are never filtered. Each entry is a button NAME,
        // case-insensitive: "Left", "Right", "Middle", "X1", "X2" (the "LBUTTON"
        // / "RBUTTON" / "MBUTTON" / "XBUTTON1" / "XBUTTON2" forms are also
        // accepted). Empty means every button is debounced.
        public string[] ExcludedMouseButtons { get; set; } = new string[0];

        // Keys that are never filtered. Each entry may be a key NAME or a decimal
        // virtual-key code. Names match the values shown in the log, are
        // case-insensitive, and the "VK_" prefix is optional, e.g. "Back",
        // "Return", "I", "Volume_Down". Numbers are decimal VK codes (e.g. 8 =
        // Backspace). A generic modifier ("Ctrl", "Shift", "Alt") excludes both
        // the left and right keys; use "LCONTROL"/"RCONTROL" to target one side.
        public string[] ExcludedKeys { get; set; } = new[] { "Back", "Return" };

        // Legacy numeric-only form of ExcludedKeys. Still honored and merged with
        // ExcludedKeys so existing configs keep working.
        public int[] ExcludedVkCodes { get; set; }

        // Per-key threshold overrides (milliseconds). Each key may be a name or a
        // decimal VK code, following the same rules as ExcludedKeys, e.g.
        // { "I": 40.0 } or { "73": 40.0 }.
        public Dictionary<string, double> PerKeyMinRepeatIntervalMs { get; set; } = new Dictionary<string, double>();

        // Game-profile switching, contributed by GitHub user Timmaykc.
        //
        // When true, a background timer watches for running games and temporarily
        // switches to a matching profile, reverting to the base profile when no game
        // is running. Toggled from the tray ("Auto-switch profiles for games"). A
        // manual profile pick from the tray while a game runs suspends this until the
        // next game start/stop. Off by default so an upgrade never starts monitoring
        // processes or swapping profiles without the user opting in from the tray.
        public bool AutoSwitchProfilesForGames { get; set; } = false;

        // Per-game profile overrides for auto-switching: process EXE name (case-
        // insensitive) -> profile file name (with or without ".json"). Any detected
        // game NOT listed here uses DefaultGameProfile. WoW clients map to WoW.
        // Keys are also treated as known games, so an executable added from the tray
        // ("Add custom executable...") switches profiles even when it is not on the
        // downloaded games list.
        public Dictionary<string, string> GameProfileMap { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "wow.exe", "WoW" }, { "wow-64.exe", "WoW" },
                { "wowclassic.exe", "WoW" }, { "wowt-64.exe", "WoW" }
            };

        // Profile activated for any detected game not in GameProfileMap. The "is this
        // a game" list comes from games.txt (Discord's detectable-games list) next to
        // the app, refreshed via the tray "Check for game list update" item. Mapped
        // executables (GameProfileMap keys) are always recognised as games even before
        // any list is downloaded, so the WoW mapping works out of the box.
        public string DefaultGameProfile { get; set; } = "gaming";
    }
}
