# Changelog

All notable changes to this project are documented in this file.

## [3.4.1] - 2026-12-14

### Added
- **Add a custom executable for profile switching.** **Tray → Game profile switching → Add custom
  executable...** picks any `.exe` and the profile to activate while that program is running. The
  mapping is saved in `GameProfileMap`, so the program is recognized even when it is not on the
  downloaded game list. **Mapped executables** lists the current mappings; click one to remove it.

## [3.4.0] - 2026-08-19

### Added
- **`FilterSyntheticKeys` (opt-in, off by default).** Since 3.3.1 the filter passes every injected
  keystroke through untouched, which is right on a desktop but leaves a remote-desktop host with
  nothing to filter: RDP, RustDesk, and VNC deliver the client keyboard's events as synthetic input,
  so the client's stutter lands in the session unfiltered and a copy running on the remote machine
  cannot help. Setting `"FilterSyntheticKeys": true` on that machine turns the pass-through off so
  the injected stream is debounced like hardware. Filtering on the machine the keyboard is attached
  to remains the reliable answer: over a remote session the timing has crossed a network, and this
  also debounces remappers, text expanders, and Grammarly on the same machine. Key-ups the app
  re-injects itself are always passed through regardless. Raised by a tester using RustDesk.

### Fixed
- **Logging no longer runs on the hook threads.** With `"LogLevel": "Trace"`, every filtered key and
  click was written with a synchronous `File.AppendAllText`, an open + write + close that antivirus
  inspects, from inside the low-level hook callback (and, in `BlockRelease` mode, while holding the
  lock the release timers also take). Windows blocks the session's raw input thread until a hook
  callback returns, up to `LowLevelHooksTimeout` (300ms by default), and that same thread services
  the rest of the session's input work including HID device attach, so a slow disk could turn a log
  line into input lag felt well outside this app. All log lines now go through a single background
  writer (`FilterLog`) that the hook threads hand off to without touching the disk: the worst
  observed cost on the caller went from 0.535ms to 0.017ms, with no dependence on disk state at all.
  Lines are batched one append per drain, the log file is not held open (so `KeyboardHeatmap.exe`
  can still read it while the app runs), and if the queue ever overflows the dropped count is
  reported in the log rather than leaving a silent gap. The on-disk log format is unchanged.

## [macOS 1.0.0] - 2026-08-16

### Added
- **macOS build** (contributed by @filipemelo). A native menu-bar app (`G915StutterFix.app`) that
  applies the same debounce algorithm as the Windows filter using `CGEventTap`, for macOS 13 or
  later, built from `macos/` with Swift Package Manager. It ships as a separate, community-maintained
  track (tags `macos-v*`) published as a pre-release that is intentionally not marked "latest", so
  the Windows update check is unaffected. Prebuilt `arm64` and `x64` archives are attached to the
  `macos-v1.0.0` release. Not tested by the maintainer.

## [3.3.1] - 2026-07-28

### Fixed
- **Synthetic keystrokes (Grammarly, text expanders) no longer get filtered.** Tools such as
  Grammarly's inline corrections, TextExpander, and Espanso retype text via Windows' synthetic-input
  API (`SendInput`) rather than a real keyboard, and a fast or repeated-letter retype looked identical
  to hardware stutter, so the filter dropped characters from it. Windows tags synthetic keystrokes
  distinctly from physical ones; the filter now recognises that tag and always lets such keystrokes
  through, regardless of `BurstBypass`. Reported in [#8](https://github.com/lucduguaysita/G915-Stutter-Fix/issues/8).

## [3.3.0] - 2026-07-09

### Added
- **Photo-realistic heatmap** (idea contributed by [@Timmaykc](https://github.com/Timmaykc)). The
  `KeyboardHeatmap.exe` report now overlays filtered key/click counts directly on real photos of a
  G915X keyboard and G502X Plus mouse instead of a generic diagram, driven by new `KeyMap`/`MouseMap`
  classes that parse hit-box maps (`G915X.keymap.json`, `G502X Plus.mousemap.json`) embedded alongside
  the photos. There is no per-SKU detection: the same two photos are shown regardless of the actual
  connected keyboard/mouse model. The original HTML keyboard diagram is kept as a fallback, selected
  via the new `-classic` flag (also exposed as **Tray â†’ Heatmap â†’ Generate report (classic)**).
- **Worst-offenders tooltip** (also suggested by [@Timmaykc](https://github.com/Timmaykc)). Hovering
  over a day in the daily filtered-event table shows a tooltip listing that day's top misbehaving keys,
  most-filtered first.

## [3.2.0] - 2026-07-05

### Added
- **Auto-switch profiles for games** (contributed by [@Timmaykc](https://github.com/Timmaykc)).
  A new **Tray â†’ Game profile switching** menu can watch for a running game and temporarily activate a
  matching profile, reverting to the base profile when the game exits. World of Warcraft maps to the
  `WoW` profile by default; any other detected game uses `DefaultGameProfile` (`gaming`). A manual
  profile pick while a game runs takes over until the game closes and is not saved as the startup
  default, and a status line shows what is in effect. Which executables count as games comes from
  Discord's public detectable-games list, fetched on demand by a small, network-isolated companion
  `GameListUpdater.exe` (via **Check for game list update**), which writes `games.txt` next to the app.
  The feature is **off by default**: with it off, the resident app neither watches processes nor makes
  any new network request (the download only ever runs from the separate updater you launch). Backed
  by new `AutoSwitchProfilesForGames`, `GameProfileMap`, and `DefaultGameProfile` config fields.

## [3.1.0] - 2026-06-23

### Added
- **Startup profile, set from the tray.** Selecting a profile in **Tray â†’ Profile** now also makes it
  the startup default: the choice is saved to `config.json` (`"DefaultProfile"`), so the next launch,
  including Windows sign-in via Autostart, comes up on that profile instead of `config.json`. The
  profile's filter mode and `RunAsAdmin` take effect from launch. The profile checkmark marks both the
  active and the startup profile; selecting **(default) config** clears the default. A saved profile
  that later goes missing is logged and falls back to `config.json`. Backed by a new `DefaultProfile`
  config field (also editable by hand).

- **Burst bypass for hardware tokens (`BurstBypass`, opt-in, off by default).** A security key that
  types a one-time password (a YubiKey tap or hold) sends characters at machine speed, and repeated
  characters in the code (such as two `u`s) were being dropped as stutters, breaking authentication.
  Setting `"BurstBypass": true` in `config.json` makes the filter recognise a sustained burst of
  key-downs far faster than any human can type and suspend filtering for its duration, so repeats
  pass through. There is no tray toggle: a normal keyboard never reaches the burst threshold, so with
  the flag off (the default) behaviour is unchanged. A duplicate in the first one or two characters of
  a code can still rarely be dropped; tapping the token again generates a fresh code.
- **Update check.** On startup the app makes a single best-effort request to the GitHub releases
  API to see whether a newer version is published. If one is, users who have nag popups enabled get
  a brief toast (click it to open the releases page); users who disabled nag popups are not toasted.
  Either way, the **About** box notes when a newer version is available and its Yes button then opens
  the releases page. No data is sent, nothing is downloaded or installed, and any failure (offline,
  rate limit, etc.) is silent: the app is fully usable without the check. This is the only outbound
  network access the app makes; set `"CheckForUpdates": false` in `config.json` to keep it fully
  offline (the check is skipped and the About box reports it as disabled).

### Fixed
- **CapsLock could desync.** CapsLock is a toggle key, so a swallowed or deferred event (which both
  filter modes can produce) could leave the OS toggle state and the keyboard LED inverted until the
  app was restarted. CapsLock is now always excluded from filtering, in every mode, with no config
  switch.

## [3.0.2] - 2026-06-19

### Fixed
- **`BlockRelease` mode broke ordinary key handling.** The 3.0.1 game fix re-emitted the
  deferred key-up by scan code with `wVk = 0`, which made Windows re-derive the virtual
  key from the scan code (plus NumLock, layout, and the extended-key flag). That
  derivation does not reliably reproduce the original key, so modifiers and numpad keys
  stuck down at the OS level: Alt+Tab reversed (stuck Shift), Escape acted like a window
  switch (stuck Alt), and the numpad stopped working, especially on AZERTY. The release
  is now sent by virtual key again (so the OS releases exactly the key that was pressed)
  while still carrying the captured hardware scan code in `wScan` so scan-code readers
  (DirectInput / Raw Input, including World of Warcraft) still see a clean release.

## [3.0.1] - 2026-06-19

### Added
- **Bundled `WoW.json` profile** for World of Warcraft, tuned for both AZERTY and
  QWERTY layouts: `BlockRelease` mode with a tight 12 ms per-key release on the
  movement keys (Z/Q and W/A plus shared S/D), Space (jump), left Shift, and right
  Ctrl, so held and rapidly tapped game keys stay responsive. Pop-ups and mouse
  debouncing are off. Appears as **WoW** in the Profile tray submenu.

### Fixed
- **Held game keys broke in `BlockRelease` mode.** The deferred key-up was re-emitted
  by virtual key with scan code 0, so games reading input by hardware scan code
  (DirectInput / Raw Input, including World of Warcraft) never saw a clean release and
  the key desynced in-game (e.g. Space or AZERTY Z stopped working). The synthetic
  key-up is now sent by scan code (`KEYEVENTF_SCANCODE`), captured from the original
  key-down and preserving the extended-key flag, so it is indistinguishable from a real
  hardware release. Falls back to `MapVirtualKey` if the captured scan code is 0.

## [3.0.0] - 2026-06-17

### Added
- **Mouse-button debouncing**: a new low-level mouse hook (`WH_MOUSE_LL`) drops a
  button press that arrives within a threshold of that button's previous release,
  suppressing the phantom double-click produced by a chattering mouse switch. It
  covers the left, right, middle, and both side (X1/X2) buttons, mirroring the
  keyboard filter's `BlockRepress` behavior.
  - Off by default, so keyboard-only setups are unaffected. Enable it from the new
    **"Enable mouse click debounce"** tray menu item, which persists to `config.json`.
  - New config settings: `FilterMouseButtons` (default `false`),
    `MouseMinRepeatIntervalMs` (default `50.0`, kept below an intentional
    double-click so real double-clicks are preserved), and `ExcludedMouseButtons`
    (button names never filtered: `Left`, `Right`, `Middle`, `X1`, `X2`).
  - Filtered clicks are logged as `Mouse_<Button> filtered` when `LogLevel` is `Trace`.
- **Profiles**: keep multiple configurations side by side. Any `*.json` next to the app
  that matches the config signature appears under a new **Profile** tray submenu (the
  startup `config.json` is marked **(default)**); selecting one loads and applies it
  live, and later tray toggles save back into whichever profile is active.
- **Bundled `gaming.json` profile** tuned for movement: `BlockRelease` mode so a
  chattering key can't drop held W/A/S/D mid-run, a tight 12 ms per-key release on
  W/A/S/D and crouch (right Ctrl) for crisp stops, action keys left at the protective
  default, and pop-ups and mouse debouncing off.
- **Sticky "Run as administrator"**: new `RunAsAdmin` config and an **"Always run as
  administrator"** tray toggle. When on, the app relaunches elevated on every launch
  (a UAC prompt each time) so the hook can filter elevated windows. Replaces the
  one-shot "Restart as administrator" menu item.
- **Heatmap mouse graphic**: filtered mouse-button events are now parsed and drawn as
  a stylized mouse with the count on each button (left, right, middle, X1, X2) instead
  of being ignored.
- **Heatmap modifier row**: the keyboard graphic gains a bottom modifier row (Ctrl,
  Win, Alt, Space, Alt, Fn, Menu, Ctrl) plus both Shift keys on row 3, matched by
  side-specific VK code and tinted on one shared intensity scale with the letters.
- **Heatmap day window**: new `HeatmapDays` config (`all`, or a number of days). When
  set, the report charts only entries from that many days back from when it is run.
- **`VK_PHANTOM` name** for virtual-key `0xFF` (255), the phantom/unmappable code some
  keyboards emit, so it shows by name in the log and heatmap instead of a bare `=255`.

### Changed
- Renamed the tray **Keyboard Heatmap** submenu to **Heatmap** (it now shows mouse data
  too).
- Now documented as supporting **Windows 10/11 x64** (previously stated Windows 11 only);
  the APIs used are all available on Windows 10, so no code change was required.

### Fixed
- **Spurious Sticky Keys activation.** In `BlockRepress` mode a swallowed bounce
  key-down left the matching key-up unbalanced, which could arm Windows Sticky Keys
  (notably for Shift, and especially over high-latency RDP, where input arrives in
  bursts). The paired key-up is now swallowed too so the event stream stays balanced;
  `BlockRelease` likewise no longer re-injects an unmatched key-up.
- **Heatmap legend in dark mode** now repaints to match the dark key colors; it
  previously showed the light "white-to-crimson" ramp while the keys used the dark ramp.
- **Dismissable elevated-window toast.** The corner notice now has a close (x) button that
  clears it without relaunching elevated. Previously clicking the toast only triggered the
  "run as administrator" action, so there was no way to dismiss it short of waiting out the
  timer.

## [2.1.0] - 2026-06-14

### Added
- **Restart as administrator**: a new tray menu item (shown only while running
  unelevated) relaunches the app with administrator rights via a UAC prompt, so the
  keyboard hook can also filter input for elevated windows instead of being bypassed
  for them (UIPI). The elevated-window notification is now clickable and triggers the
  same relaunch.

### Changed
- The elevated-window notification stays up longer and pauses its auto-dismiss
  countdown while the pointer is over it, so it can be read and clicked.
- The single-instance guard now waits briefly for the mutex instead of exiting
  immediately, so the "Restart as administrator" handoff (old instance releasing as
  the elevated one starts) no longer trips the singleton and kills the new instance.

## [2.0.0] - 2026-06-13

### Added
- **Elevated-window detection**: when a window running as administrator is focused,
  the filter's low-level hook is bypassed for it by Windows (UIPI). The app now
  detects this and reflects it non-disruptively: the tray icon turns yellow with a
  plain-language tooltip, a brief self-drawn corner notification appears each time
  focus moves to an elevated window (it does not steal focus and does not depend on
  Windows notification settings), and the transition is recorded in the log
  (`HookBypass` / `HookActive`). It returns to normal automatically when a
  non-elevated window is focused. The popup can be turned off with the
  `ShowElevatedWindowNotice` config setting (default on) or the new
  **"Disable nag popups"** tray menu item, which persists the choice to
  `config.json`; the icon and log are unaffected.
- **KeyboardHeatmap surfaces config warnings**: `ConfigWarning` log lines (emitted when
  `config.json` contains an unrecognized key name) are now parsed and shown as a banner in
  the HTML report and a line in the console output, so typos in key names are noticed instead
  of silently ignored.
- **Friendly key names in `config.json`**: `ExcludedKeys` and `PerKeyMinRepeatIntervalMs`
  now accept key names (e.g. `"Back"`, `"Return"`, `"I"`, `"LCONTROL"`) as shown in the log,
  with the `VK_` prefix optional and case-insensitive matching. A generic modifier
  (`"Ctrl"`, `"Shift"`, `"Alt"`) expands to both the left and right keys; use
  `"LCONTROL"`/`"RCONTROL"` etc. to target one side. Numeric VK codes still work, and the
  legacy `ExcludedVkCodes` array is still honored. Unrecognized names are ignored and
  reported as a `ConfigWarning` in the log.
- **`FilterMode` config switch**: choose how a stutter is filtered:
  - `BlockRepress` (default) blocks the duplicate key-down, preserving the
    original behavior. Best for character keys.
  - `BlockRelease` withholds the spurious key-up so a held key stays logically
    pressed through a bounce. Best for held modifiers (`Ctrl`/`Shift`) and game
    movement keys, at the cost of deferring each release by up to the threshold.
  - Switchable at runtime from the **Filter mode** tray submenu (radio choice),
    which persists to `config.json` and applies immediately.

## [1.0.0] - 2026-04-14
- Initial release.

## [1.1.0] - 2026-04-15

### Changed
- Application icon handling was updated so the icon is embedded directly in the executable.

### Notes
- Version `1.1.0` does **not** require a separate `.ico` file next to the `.exe`.

## [1.2.0] - 2026-04-16

### Changed
- Add a Singleton pattern to prevent the application from starting multiple instances.

## [1.3.0] - 2026-05-15

### Added
- **KeyboardHeatmap**: new companion CLI tool that parses `KeyboardRepeatFilter.log` and generates a self-contained HTML heatmap report.
  - Displays filtered key counts across all QWERTY letter keys using a purple colour-ramp (5-stop light/dark theme).
  - Parses `Startup`, `Shutdown`, and `Filtered` log entries via `LogParser`.
  - Supports an optional `-v` / `--v` flag to include the **Daily filtered event count** section in the output.
  - Reads `config.json` (`LogFilePath`) from the current directory to resolve default log and output paths automatically.
  - Outputs a single self-contained `.html` file (`KeyboardHeatmap.html`), no external dependencies.
  - `KeyboardHeatmap.exe` is now copied to the `releases/` folder automatically on Release builds alongside `KeyboardRepeatFilter.exe`.

