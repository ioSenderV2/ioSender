The Simulator repo's CMake build drops a locally built `grblHAL_sim.exe` here, for `build.ps1
-PreloadSimulator` and the probes under `tools/`. Everything except this file is gitignored, and ioSender
itself never runs anything from this folder.

**What ioSender runs** is `%AppData%\ioSender\Simulator\grblHAL_sim.exe`, and it looks after that copy
itself (`SimulatorManager.Prepare`, on every connection to the simulator):

- `machine.txt` - axis count, rotation, lathe words and settings of the last real controller connected to.
- The first three name a `sim-<signature>` release of `ioSenderCNC/Simulator`, which publishes every
  combination (`build-common-sims` workflow). It is downloaded when missing or different, and checked for a
  newer build once a day.
- The settings are written to `EEPROM.DAT` when they have changed since last time.
- `installed.txt` - what is installed: signature, download hash, day of last check, settings hash.
