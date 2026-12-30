# Build the grblHAL Teensy 4.1 firmware

**When:** building/flashing the iMXRT1062 (Teensy 4.x) firmware.
**Repo:** `c:\github\iMXRT1062`. **Memory context:** `firmware-build-teensy.md`, `firmware-fork-pr-model.md`.

## Ready commands

```powershell
pwsh -File C:\github\iMXRT1062\setup.ps1      # once, and again any time: installs or updates the tools
pwsh -File C:\github\iMXRT1062\build.ps1      # -> C:\github\iMXRT1062\build\grblHAL.hex
```

**Flashing: GUI only, not `-t upload`.** `upload_protocol = teensy-cli` is configured but this box's
`tool-teensy` package only ships the GUI loader (`teensy.exe`) — no `teensy_loader_cli.exe` anywhere on
the system, so `-t upload` fails with "not recognized". Flash manually: open the Teensy Loader GUI app,
point it at `build\grblHAL.hex`, press the button on the Teensy. Don't re-attempt `-t upload`
expecting it to suddenly work — it's a missing-tool gap, not a fluke.

## Notes

- The board and the options are in `machines\mega-v.ini`; other machines get their own file and folder.
- Canonical build branch = `ioSenderCNC/iMXRT1062 @ srw/local-build-config` (carries `machines/mega-v.ini`,
  build-stamp pre-script, and the grbl `srw/combined` overlay with the WCS/G53-rotation fixes).
- First build downloads the platform + ARM toolchain + lib_deps (~3.5 min); rebuilds are fast.
- **Identify firmware on a board:** run `$I`. A `[BUILD:...]` line (gated on `build_stamp.h`) means it
  was built from `srw/combined`; no `[BUILD:]` line ⇒ other/older firmware. `NEWOPT:` lists the feature set.
- CI: `.github/workflows/firmware.yml` builds it on push to `srw/local-build-config` / manual dispatch;
  submodules are fork-pinned so a plain recursive checkout builds the SRW firmware natively.
