# DesktopIconKeeper

Windows keeps one desktop icon layout and rewrites it every time the monitors change, so a laptop
that moves between docks ends up with its icons shuffled. DesktopIconKeeper is a small tray app
(one ~50 KB exe, no install, no admin) that keeps **the same arrangement on every screen setup**
and puts the icons back after each switch.

## Get it

1. Download `DesktopIconKeeper.exe` from the [latest release](https://github.com/StefanoPelletti/DesktopIconKeeper/releases/latest).
2. Put it in a folder of your own (for example `Documents\DesktopIconKeeper`) and run it.
   The tray icon (2x2 tiles) appears by the clock, maybe under the ^ overflow.
3. Right-click it -> **Start with Windows**.

On the desktop (right-click the desktop -> View): **Auto arrange icons** off, **Align icons to grid** on.

It needs only the .NET Framework 4.x that is part of every Windows 10/11. The exe isn't signed, so
SmartScreen may ask the first time (More info -> Run anyway) and some antivirus products may be wary of it.

## Updates

The app checks this repo's releases once a day (and on demand: tray menu -> **Check for updates**).
When a newer version is out it shows a notification. Click it, or the **Update to version ...** menu
item, to see what's new and install it. Nothing installs without your OK.

Installing an update downloads the new exe and checks it against the published SHA-256 and its
version number. Then it replaces the exe in place and restarts. Your saved layout is untouched. Turn
the daily check off in the tray menu if you prefer to check by hand.

From a console: `DesktopIconKeeper.exe --check-update`, or `--update` to install (a running copy
restarts into the new version).

## How it works

- **Grid cells, not pixels:** positions are stored as column,row of Explorer's icon grid, counted
  from the top-left of the main screen. The same cells give the same arrangement at any resolution
  or scaling (100%, 150%, 200%, ...). Negative cells belong to a screen above or left of the main one.
- **Checked grid:** the cell size Explorer reports can lag behind a scaling change (it kept the old
  size after 150% -> 200% on the same screen), so the app checks it against where the icons actually
  sit. Sizes that check out are remembered per scaling and scaled for new ones. While no size fits
  (Windows mid-change), it neither moves nor saves anything; it waits.
- **Saving:** every 2 s it reads the icon positions and saves them once two reads in a row agree
  and the screens didn't change in between.
- **Switching:** a screen change, resume from sleep or unlock pauses saving. Once the screens have
  been stable for 5 s, it puts the icons back, makes a second pass 4 s later, then resumes saving.
- **Doesn't fit:** an icon whose cell is off the current (smaller) screens goes to the nearest free
  cell and returns to its own cell on bigger screens.
- **Late arrivals:** icons that appear later (cloud sync still running) go to their remembered spot.
- **Matching:** by full path, else by file name when unique, so a layout survives a reset or another user folder.
- Uses the desktop's `IFolderView` (the interface Explorer itself uses for icon positions). No hooks, no Explorer patching.

## Tray menu

Put icons back now (also double-click), Save layout now, Pause / Resume, Export / Import layout,
Open log, Open data folder, Start with Windows, Check for updates, Check for updates daily, Quit.

**Another PC or a reset one:** copy the exe there, run it, tray -> Import layout (a file made with Export).

## Data

`DesktopIconKeeper-data\` next to the exe: `layout.txt` (`column<TAB>row<TAB>item` lines),
`grid.txt` (cell size seen per scaling) and `keeper.log`. A build run from this repo's `bin\` uses `local\` instead.

## Command line

```
DesktopIconKeeper.exe --status | --save | --restore
DesktopIconKeeper.exe --export <file> | --import <file>
DesktopIconKeeper.exe --version | --check-update | --update
DesktopIconKeeper.exe --probe | --selftest
```

`--probe` shows the grid check and each icon's pixel position and cell; `--selftest` runs the grid
check on made-up desktops at 100%-300% scaling.

From PowerShell use `Start-Process .\DesktopIconKeeper.exe -ArgumentList --status -Wait -NoNewWindow`
so the output shows.

## Build from source

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1
```

It compiles `bin\DesktopIconKeeper.exe` from `DesktopIconKeeper.cs` with the C# compiler that
ships with Windows; no SDK needed. `install.ps1` builds, adds a Startup shortcut and starts it;
`uninstall.ps1` stops it and removes the shortcut.

## Releasing (maintainers)

1. Bump `Version` in `DesktopIconKeeper.cs` and commit.
2. `git tag -a v1.2.3 -m "what changed"` and `git push --follow-tags`.
3. The [release workflow](.github/workflows/release.yml) checks that the tag matches `Version`,
   builds the exe, and publishes it with its SHA-256 as a release whose notes are the tag message.

## License

MIT
