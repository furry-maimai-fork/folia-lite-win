# Third-party: Metabox-Nexus-PlayerCap

This Windows package bundles the unmodified official release of **Metabox-Nexus-PlayerCap v4.0.11**.

- Upstream: https://github.com/VTB-LINK/Metabox-Nexus-PlayerCap
- Release: https://github.com/VTB-LINK/Metabox-Nexus-PlayerCap/releases/tag/v4.0.11
- License: MIT (see `LICENSE` in this folder)
- Bundled executable: `Metabox-Nexus-PlayerCap.exe`
- SHA-256: `DAA6BBA7C8670E88BF84F84D797B0BB3C9E7CF831D4A0B1DDAE86A28F147931E`
- Upstream docs included: `README.md`, `CONFIG.README.md`, `README.html`, `使用说明.html`; bundled default `config.yml` and the three display HTML files (`effect_display.html`, `lyric_display.html`, `lyric_page.html`).

## How Folia-Lite-Win uses it

Folia-Lite-Win starts this executable as a local-only (`-addr 127.0.0.1:8765`) background service after a one-time
consent prompt (`settings.json` → `playerCapConsent`). If the user declines, or if no bundled exe is present, Folia-Lite
shows no track/lyrics (there is no Windows SMTC or online-lyrics fallback). By default the managed PlayerCap service is left running when Folia-Lite exits so
the next launch can reconnect immediately (`settings.json` → `playerCapKeepRunning: false` restores stop-on-exit).
An externally started or still-starting PlayerCap is reused and left running; a second instance is not launched.

The service is queried at `127.0.0.1:8765` (override with `FOLIA_PLAYERCAP_HOST` or settings `playerCapHost`).
Folia-Lite uses its `/service-status`, `/ws` and `/audio-ws` endpoints for lyrics, lyric timing, playback state and
spectrum data. PlayerCap v4.0.11 does **not** expose playback-control or seek endpoints. Folia-Lite reuses the debug
channels PlayerCap already opens: SodaMusic's Node inspector (9229), NetEase Cloud Music's renderer CDP (9222),
and (experimentally) the CDP pages for Spotify (9223), KuGou (12233), KuWo (9224) and COOL Radio (9225).
QQ Music, Apple Music and WeSing expose only memory reads and remain read-only. Folia-Lite uses no Windows SMTC
or online-lyrics fallback.

## Privacy and updates (important)

PlayerCap is an independent upstream project and its release build behaves according to its own defaults:

- On startup it checks for a newer version and may download/verify/restart itself into the newer release.
- It shows a privacy notice on its console (captured into Folia-Lite's `logs/shell.log`); in the release build the
  notice's 10-second countdown continues automatically.
- It reports crash diagnostics (Sentry) and anonymous usage/device statistics (PostHog, via gateway.vtb.link) as
  described in that notice, including system information, IP address, and aggregate playback/feature metrics.
- Some players are connected by restarting them with a debug/inspection port (e.g. SodaMusic); reading another
  process' memory (QQ Music, Kugou, etc.) may require running Folia-Lite as administrator.
- The bundle ships the upstream default `config.yml` (`addr: 0.0.0.0:8765`). Folia-Lite passes `-addr 127.0.0.1:8765`,
  so its managed instance listens on loopback only; PlayerCap may still regenerate/migrate the config on version changes.
- At runtime Folia-Lite copies the PlayerCap files to `%TEMP%\Folia-Lite-Win\PlayerCap` and launches that copy (this avoids
  restricted workspace ACLs). `FOLIA_PLAYERCAP_EXE` can point at a pre-staged copy instead. The `%TEMP%` copy can be updated
  by PlayerCap's own auto-updater.

If you do not want this third-party service, answer No to the one-time prompt, or set `"playerCapConsent": false` in
`%APPDATA%\Folia-Lite-Win\settings.json`. You can also run Folia-Lite with `FOLIA_PLAYERCAP_AUTOSTART=0`. Setting
`playerCapHost` (or `FOLIA_PLAYERCAP_HOST`) to your own PlayerCap address, or `off`, disables the bundled launcher.

## Included files

- `Metabox-Nexus-PlayerCap.exe` — official v4.0.11 Windows x64 release
- `LICENSE` — upstream MIT license (Copyright (c) 2026 VTB-LINK)
- `README.md`, `CONFIG.README.md` — upstream documentation (Chinese)
