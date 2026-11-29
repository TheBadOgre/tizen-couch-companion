# Couch Companion - notes for AI agents

`AGENTS.md` is a symlink to this file.

## Keep this file up to date

**A change that makes anything here wrong updates this file in the same commit** (files, build
steps, parameters, config keys, install locations, tasks, release steps). Short facts, no README copy.

Keep in step as well:
- `CHANGELOG.md`: one line per user-visible change, newest on top, `## x.y.z - YYYY-MM-DD`.
- `README.md` and `README.pl.md`: change both.
- `docs/how-it-works.md`: new TV/Windows behaviour (what, which model, how measured).
- `src/Gui/Strings.cs`: every UI string in both languages.

## What it is

A Samsung Tizen TV follows a Windows PC over the LAN: off when the PC sleeps or shuts down (only
while it shows the PC), on and to the PC's input when a person wakes it. Fork of SamsungTV-Companion
1.1.0 (leovicyto). MIT. TV interfaces (read `docs/how-it-works.md` before touching TV code):
- IP Control, HTTPS JSON-RPC :1516: power on/off, input.
- Remote channel, WSS :8002: `KEY_POWER` (toggle); own RFC 6455 client.
- HTTP :8001 `/api/v2/`: discovery, power state, MAC, visible app.
- Wake-on-LAN, UDP 9/7/40000.

## Layout

| Path | What |
|---|---|
| `Setup.cmd` | Entry point: builds the setup app into `build\` and starts it |
| `src/Gui/` | WPF setup app; runs the PS scripts |
| `src/Install.ps1`, `src/Uninstall.ps1` | The app runs `Install.ps1 -Unattended` (exit 0 OK, 1 failed, 3 problems) |
| `src/CouchCompanion.Setup.ps1` | Tasks, shutdown script (local GPO), helper build, folder ACL |
| `src/CouchCompanion.Core.ps1` | TV protocol in PowerShell, config load/save |
| `src/CouchCompanion.ps1` | CLI: `On`, `Off`, `Input`, `Status`, `Pair`, `Discover` |
| `src/Helper/` | `CouchCompanionHelper`: TV off on sleep, on at resume, wake on input, keep off; compiled at install |
| `tests/` | `Run-Tests.ps1`: `HelperTests.cs` (compiled with `src/Helper`) and `CoreTests.ps1` |

Installed: `C:\ProgramData\CouchCompanion` (scripts, `config.json` with pairing tokens + `.bak`,
logs); helper log `%LOCALAPPDATA%\CouchCompanion\watcher.log`. `config.json` is written only by
`Save-TvConfig` (temp file + replace, old version to `.bak`); readers fall back to the `.bak`.

## Build and test

Only the .NET Framework 4.x `csc.exe` built into Windows: **C# 5** (no `$""`, `?.`, `nameof`,
`=>` members). PowerShell code: **Windows PowerShell 5.1**.

```powershell
$net="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$net\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 "/win32manifest:src\Gui\app.manifest" "/reference:$net\WPF\PresentationFramework.dll" "/reference:$net\WPF\PresentationCore.dll" "/reference:$net\WPF\WindowsBase.dll" /reference:System.Xaml.dll "/resource:src\Gui\MainWindow.xaml,MainWindow.xaml" "/out:build\Couch Companion Setup.exe" "src\Gui\*.cs"
& "$net\csc.exe" /nologo /target:winexe /optimize+ /out:build\CouchCompanionHelper.exe src\Helper\*.cs
powershell -NoProfile -ExecutionPolicy Bypass -File tests\Run-Tests.ps1   # -Live: read-only checks on the TV
```

Run the tests after changes in `src/Helper` or `Core.ps1`; add one for each bug that can be tested
without the TV. Sleep/resume and power on/off need a real TV. Never commit binaries or `config.json*`
(git-ignored).

## Release

1. New section in `CHANGELOG.md`; version in `src/Gui/SetupApp.cs` (`Version`) and `src/Gui/app.manifest`.
2. Build the setup app; zip `build\CouchCompanion-<version>.zip` with `CouchCompanion-<version>\`
   containing `Couch Companion Setup.exe`, `src\`, both READMEs, `LICENSE`, `CHANGELOG.md` (the exe
   finds `src\` next to itself).
3. Tag `v<version>`, release with the zip and the changelog section.

## Conventions

- Don't run the installer, uninstaller, `Setup.cmd` or CLI `On`/`Off` unasked (system settings, real TV).
- TV quirks are model-specific: don't remove a retry, delay or fallback without reading why it exists.
- Helper: timeouts use `Clock.Now`, never `DateTime.UtcNow` (wall clock jumps at resume); long
  operations capture `PowerEpoch` and stop when it changes; threads via `StartThread`; `Log` may be
  called under any lock. Never `KEY_POWER` after an IP Control request went out in the same attempt.
- Tests never switch the TV: offline ones use 127.0.0.1 and a made-up MAC; live ones only read.
- Commit messages: short, imperative.
