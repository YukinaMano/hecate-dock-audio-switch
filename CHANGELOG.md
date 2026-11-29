# Changelog

## 0.1.3

- fix: decode the dock's reduced status record (`00 64 01` = on base, `00 64 02` = in use). Right
  after a cold boot the dock has no full headset telemetry and answers with this record only; it
  used to be discarded, so the first pickup after a boot did nothing until the headset had been
  put back on the base once.
- change: ship the daemon as a PowerShell script that compiles the C# in memory instead of a
  compiled .exe. Windows 11 Smart App Control blocks unsigned executables with no reputation and
  is enabled by default on clean installs, which made the released .exe unlaunchable.
- change: single instance is now enforced with a lock file (a `Global\` mutex needs privileges an
  ordinary user may not hold, and a silently failing mutex started two daemons).
- change: start through `wscript.exe` + `G5DockSwitch.vbs` so the console never flashes at logon.
- change: the installer creates the two Start Menu hotkeys itself (Ctrl+Alt+1 headset,
  Ctrl+Alt+2 speakers) as silent `.vbs` shims.
- build: `build.ps1` no longer invokes csc; it compiles the source with Add-Type to validate it and
  syntax-checks every script. CI packages the sources instead of a binary.

## 0.1.2

- fix: poll the dock once a second instead of waiting for pushes. Pushes stop after a cold boot
  (the dongle stays silent until the host asks), so the passive listener from 0.1.1 went blind and
  never recovered — not even after a reboot.
- fix: open the HID handle for read+write. The query is an output report; a read-only handle silently
  failed to send it, which is why 0.1.1's watchdog kept reopening a handle that could never work.
- fix: bound the query write at 1.5 s and reopen the handle when it blocks (the channel sometimes
  stalls); a blocked write used to hang the loop.
- docs: rewrite the "never poll" advice in both READMEs and docs/protocol.md — it was wrong.
  Add pitfalls 5 (read+write handle) and 6 (the occasional 00 64 01 record is ignored).

## 0.1.1

- fix: reopen the HID handle when no frame arrived for 120 s (covers a handle opened before the dock finished
  enumerating during logon, which otherwise stayed deaf forever)
- fix: delay the first open by 5 s after startup for the same reason
- add: warn in the log when the Edifier driver (HECATE.exe) is running, because it consumes the same HID input
  queue and silently disables auto-switching
- docs: document the driver conflict and the reboot failure mode in both READMEs

## 0.1.0

- Passive HID listener on the dock control interface (no polling)
- Switch playback device by hiding/showing the headset audio endpoint
- Auto-discovery of the HID interface path and the audio endpoint (nothing machine specific is hardcoded)
- Per-second enforcement so Windows cannot silently move the default device away
- Manual override: `G5DockSwitch.exe headset|external`
- Diagnostics: `--probe` and `--capture`
- Headless WinExe build (no console window at logon)

### Compliance

- No vendor binaries, no decompiled code, no firmware included
- Uses only public Windows APIs (`IPolicyConfig`, `IMMDeviceEnumerator`)
- Full rollback via `uninstall.ps1`; no PnP or driver state is modified
- Take-down friendly: the project will adapt or remove itself if the vendor objects
