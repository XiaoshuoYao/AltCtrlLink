# Release checklist

Copy this file for each candidate and fill in the results. Write what you saw, not only "pass".
Leave a row blank if it was not run, and say so in the release notes.

| | |
|---|---|
| Version / commit | |
| Date / tester | |
| Unity version(s) | |
| Board, `esp32` core version | |
| Computer OS, router | |

## 1. Automated checks

| # | Check | Expected | Result |
|---|---|---|---|
| 1.1 | `dotnet run --project Tools/OfflineTests` (open the project in Unity once first, to fill `Library/`) | Every test passes. Record the count | |
| 1.2 | Unity *Test Runner → EditMode → Run All* | Every test passes, including `SessionReliabilityTests`, which 1.1 does not run | |
| 1.3 | Compile `ButtonLed` with `USE_KNOB` 0 and 1, `SensorStream`, `BasicAnnounce` | No errors | |
| 1.4 | Compile both snippets under *Use it in your own game* in `README.md` | No errors | |
| 1.5 | `python Tools/pack.py --list` | No version-skew warning, both archives built, final check line printed | |

## 2. Archive contents

| # | Check | Expected | Result |
|---|---|---|---|
| 2.1 | Read the `--list` output | No `secrets.h`, build output, archives or personal files. `secrets.h.example` is present | |
| 2.2 | Put a dummy `secrets.h` next to an example and pack again | It is not in the ZIP. Delete the dummy | |
| 2.3 | Put a dummy password in a `secrets.h.example` and pack again | The script refuses and deletes the ZIP. Revert the edit | |
| 2.4 | License | `LICENSE.md` in the tarball, `LICENSE` in the ZIP | |
| 2.5 | Git history and tracked files, before making the repository public | No credentials. Internal notes in `.claude/plans/` and the Unity cloud IDs in `ProjectSettings/ProjectSettings.asset` reviewed | |

## 3. Clean install, no hardware

Use a new, empty Unity project and the built tarball, not the working tree.

| # | Check | Expected | Result |
|---|---|---|---|
| 3.1 | Install the tarball on the oldest supported Unity (2022.3) and on a current one | No console errors | |
| 3.2 | Import QuickStart and open the scene | No missing script | |
| 3.3 | Follow the no-hardware path in `README.md` word for word, and time it | Slot Ready, cube swings and changes colour. Time: | |
| 3.4 | Watch the fake device's terminal | `OUTPUT led = …` lines appear | |
| 3.5 | Stop the fake device | The slot becomes vacant within about 2.5 s and is **not** reclaimed when the script restarts | |

## 4. Real board

| # | Check | Expected | Result |
|---|---|---|---|
| 4.1 | Install the built ZIP in the Arduino IDE | ButtonLed is listed under Examples | |
| 4.2 | Flash ButtonLed, Assign, hold BOOT | The cube turns green | |
| 4.3 | **Downlink:** watch the LED | Fades while BOOT is up, full while it is held. Serial shows `OUTPUT stream open` | |
| 4.4 | **Downlink:** hold BOOT for 5 s and watch `↓n sent` in the panel | Advances by about 20, not 300 | |
| 4.5 | Stop Play mode | The LED turns off | |
| 4.6 | Set `USE_KNOB` to 1 with a potentiometer fitted | The cube follows the knob and stops at the centre | |
| 4.7 | `python Tools/altctrl_input_probe.py --role test_device` with **SensorStream** flashed | `MATCH`, about 30 Hz, all error counts 0 | |
| 4.8 | Unplug the board while Ready, then plug it back in | Slot vacant with a reason; board returns to the pool; no automatic claim | |
| 4.9 | Second Unity instance presses Assign on a claimed board | BUSY with the owner's name; the first session is unaffected | |

After 4.3 and 4.4 pass, update the *Status* table in `README.md`, the M4 row in `PROTOCOL.md`, and
the notes in both changelogs. Do not change them before that.

## 5. Recording

A short capture for the README or the release page. Use only real footage.

- Record 3.3: terminal, Assign click, moving cube.
- Record 4.2 and 4.3 with the board and the screen in one shot, so the button and LED response are
  visible together.
- Check every frame for the WiFi name, `secrets.h`, computer and user names, IP and MAC addresses.
  The serial monitor prints the WiFi name at startup, and the panel shows the computer's name.

## 6. Publish (owner only)

- [ ] Replace `Unreleased` with the date in both changelogs.
- [ ] `package.json`, `library.properties` and `library.json` have the same version.
- [ ] Rebuild with `pack.py` from a clean checkout of the release commit.
- [ ] Tag, upload both archives, and test the download links.


## Candidate validation on 2026-12-26
Recorded in RELEASE_NOTES.md. Both installed library packages rebuilt from this clean source; offline subset also passed when supplied the Unity NUnit assembly. Physical board downlink and runtime interaction with ButtonLed remain to be checked. This is a preview candidate.