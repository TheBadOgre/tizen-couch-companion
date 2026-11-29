# Couch Companion

A Samsung Tizen TV that follows a Windows PC used as a living-room console (Steam Big Picture).
PC graphics cards have no HDMI-CEC, so this works over the home network: no cloud, no account,
no extra hardware.

[Polski](README.pl.md)

| PC | TV |
|---|---|
| goes to sleep (also from Steam) | turns off, only while it shows the PC |
| woken by a person | turns on and switches to the PC's input |
| wakes by itself (Windows Update) | unchanged |
| shuts down / restarts | turns off / stays on (configurable) |

Optional: turn the TV on with the mouse or keyboard; switch it off again if it turns itself back on
after the remote; turn it on some seconds after a wake (default 20), for AMD graphics cards that
show no picture otherwise (on by default with an AMD card).

## Install

1. On the TV, *Settings > General > Network > Expert Settings*: **Power On with Mobile** and
   **IP Remote** on. **Start with Smart Hub Home** off (*General & Privacy > Start Screen Option*;
   older TVs: *Smart Features > Autorun Smart Hub*). Same network as the PC, preferably a cable.
2. Run **`Setup.cmd`** (admin rights). It builds the setup app with the compiler built into Windows.
3. **Find** the TV, choose the PC's input, **Install**, accept the prompts on the TV.

The same app updates and uninstalls.

## TV apps

With an app open, the TV still reports the PC's HDMI input. Couch Companion checks a built-in list
(YouTube, Netflix, Prime Video, Disney+, Spotify, Apple TV, HBO Max, Plex, browser); an open app
counts as "not the PC". Other apps: add their Samsung app ids to
`C:\ProgramData\CouchCompanion\config.json` (admin rights):

```json
"tvApps": ["<app id>"]
```

Check an id at `http://<TV IP>:8001/api/v2/applications/<id>` (`"visible": true` while on screen).
Picked up within 10 minutes.

## Supported TVs

Windows 10/11.

| TV | Tizen | Result |
|---|---|---|
| 2023+ | 7.0+ | everything (tested: QE55Q80C) |
| 2020-2022 | 5.5-6.5 | everything |
| 2018-2019 | 4.0-5.0 | on/off only: no input switching, off on sleep whatever the TV shows |
| 2016-2017 | 2.4-3.0 | not supported |

Input switching needs *IP Remote*. Some models lack it (e.g. The Frame 2024): the TV still follows
the PC, the input stays as it is.

## More

- How it works: [docs/how-it-works.md](docs/how-it-works.md)
- Logs: `C:\ProgramData\CouchCompanion`, `%LOCALAPPDATA%\CouchCompanion`

## Credits

By **TheBadOgre**, vibecoded with love. Based on
[SamsungTV-Companion](https://github.com/leovicyto/SamsungTV-Companion) by **leovicyto**. MIT License.
