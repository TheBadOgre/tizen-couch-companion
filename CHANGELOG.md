# Changelog

## 2.1.0 - 2026-11-29

- Sleep: the TV-off request waits for the TV's answer and is resent on a new connection if none
  comes (a request on a connection the TV had closed was lost). KEY_POWER only if no IP Control
  request went out.
- Sleep during a power-on or input switch: it stops at once. Before, it kept sending power-on right
  after the power-off and blocked the next resume.
- Resume: a TV still switching off reports "on"; that no longer ends the power-on (the TV went off
  right after the wake).
- Resume: Wake-on-LAN, IP Control power-on and the state check run in parallel (Wake-on-LAN every
  300 ms, was ~4.5 s).
- Input switch: an input picked with the remote is left alone; a TV that was already on is switched
  at once; retries for up to 45 s; works on TVs with none of the known apps.
- TV apps are queried one at a time (parallel queries made the TV stop answering); list refreshed
  every 10 min.
- Shutdown: `Invoke-TvOff` repeats the IP Control power-off before falling back to KEY_POWER.
- `config.json`: saved atomically, previous version kept as `config.json.bak` and used if the file
  is damaged; UTF-8; a reinstall keeps `tvApps`.
- Helper: monotonic clock, one resume detection, self-restarting sleep listener, errors logged
  instead of ending the process.
- Setup app: unexpected errors go to `setup-app.log` instead of crashing.
- Install docs: turn off *Start with Smart Hub Home*.
- Tests: `tests\Run-Tests.ps1`.

## 2.0.0 - 2026-11-23

Renamed to Couch Companion (fork of SamsungTV-Companion 1.1.0 by leovicyto).

- Setup app (`Setup.cmd`): install, update, uninstall; Polish or English. Replaces `Install.cmd` /
  `Uninstall.cmd`.
- TV off when the PC sleeps (also from Steam), only while it shows the PC.
- IP Control (port 1516): explicit power on/off and switching to the PC's input on resume.
- Faster wake: IP Control power-on, `KEY_POWER` from network standby, Wake-on-LAN on UDP 40000.
- Timer wake-ups (Windows Update) leave the TV alone.
- Helper restarted by a task every 5 min; crash log; log rotation; installer transcript.
- Fix: uninstall could hang on `gpupdate`.
- Upgrading removes SamsungTV-Companion and keeps its settings.

## 1.1.0 - 2026-10-10

- Keep off (optional): switch the TV off again when it turns itself back on ~30 s after the remote.
- `--off` switches the TV off and exits.
- Key presses wait 1 s after connecting (the first press was sometimes ignored).

## 1.0.0 - 2026-10-09

- TV on at boot, logon and resume; off at shutdown, on during restart (configurable).
- Installer with discovery, pairing and a power test; uninstaller keeps other shutdown scripts.
- Follows the TV by MAC when its IP changes.
- Optional wake on mouse/keyboard input.
- CLI: `On`, `Off`, `Status`, `Pair`, `Discover`.
