# Tools

Standard-library Python scripts that speak AltCtrl protocol v1 (see
[`../PROTOCOL.md`](../PROTOCOL.md)), plus the offline test runner and the packaging script.

| Script | Plays the part of | Use it to |
|---|---|---|
| `altctrl_input_probe.py` | a **claimer** (Unity) | verify real firmware with Unity closed |
| `altctrl_fake_device.py` | a **device** (ESP32) | verify Unity with no hardware, including faults |
| `altctrl_session_probe.py` | a **second claimer** | check dedup, BUSY, and shared-port listening |
| `pack.py` | — | build the redistributable UPM tarball and Arduino ZIP |
| `OfflineTests/` | — | run the package's EditMode tests without opening Unity |

Every script needs **Python 3.8+** and nothing else installed. `OfflineTests/` needs the .NET SDK.

The Python tools need only the standard library; no additional packages are required.

---

## `altctrl_input_probe.py` — verify a real device

```
python Tools/altctrl_input_probe.py --role test_device
python Tools/altctrl_input_probe.py --ip 192.168.1.42 --role test_device --hold 20
```

| Option | Meaning |
|---|---|
| `--role NAME` | discover a device announcing this role, and send it in the CLAIM |
| `--ip A.B.C.D` | skip discovery (`--role` is still required — the device rejects a mismatch) |
| `--hold SECONDS` | hold the session this long before releasing (default 5) |
| `--discover-timeout SECONDS` | how long to wait for an ANNOUNCE (default 8) |

What it does: CLAIM from an **ephemeral** port → receive SCHEMA → recompute the §7.3 hash from the
canonical string and compare → ACK it → heartbeat at 2 Hz → for every INPUT check that the length
equals `4 + sum(sizeof)`, that the leading `schemaHash` matches and that the data seq strictly
increases, then **decode every field and print it** → hold → print statistics → RELEASE.

Decoding every field is the point, not a nicety: this repository has no host C/C++ compiler, so
the firmware's `packInputPayload()` offsets and endianness are asserted here or nowhere.

**Pass criteria** with `examples/SensorStream`:

```
  canonical  : test_device|wave:7,btn:8,touch:3|led:1
  recomputed : 0x6D726100   MATCH
  INPUT payload = 11 bytes, datagram = 23 bytes
measured 30.0 Hz, accepted 150, out-of-order 0, bad length 0, bad hash 0
```

Judge the rate to ±15%, not to the decimal. `out-of-order`, `bad length` and `bad hash` must all
be 0 against real hardware on a healthy LAN.

`--hold 60` is also **how you produce a BUSY in Unity**: park the session here, then press Assign
in the runtime panel. The slot must stay vacant with a red `BUSY — claimed by <label>` and must
not retry. Because the probe claims from an ephemeral port it never binds 47600, so it does not
have the coexistence problem below.

---

## `altctrl_fake_device.py` — verify Unity with no hardware

```
python Tools/altctrl_fake_device.py --role test_device --rate 30
```

It announces at 1 Hz, answers CLAIM (with dedup and BUSY), sends a RELIABLE SCHEMA and
retransmits it until ACKed, heartbeats at 2 Hz, streams INPUT, honours RELEASE, and drops the
session 2.5 s after the peer's heartbeats stop. Its three fields are the same as
`examples/SensorStream` — `wave` (f32), `btn` (bool), `touch` (u16) — so the same slot works
against either.

It also checks and decodes OUTPUT, and prints `OUTPUT led = <n>` at most twice a second. That shows
Unity's downlink leaving the machine and being readable; it is not evidence that a real board
handles it.

The computer needs an active network connection (no internet required). If the script picks the
wrong adapter, for example a VPN or WSL one, pass your LAN address with `--bind 192.168.x.y`. If it
reports `127.0.0.1`, it found no network, and Unity will not see it.

| Option | Meaning |
|---|---|
| `--role NAME` | announced role (default `fake_wheel`) |
| `--name`, `--device-id` | cosmetic identity |
| `--rate N` | INPUT packets per second (0 = send none) |
| `--bind ADDR` | local IPv4 to bind — **read the warning below** |
| `--broadcast ADDR` | ANNOUNCE destination (default: the /24 directed broadcast of `--bind`) |
| `--no-schema` | never send SCHEMA |
| `--bad-hash-every N` | corrupt the leading `schemaHash` of every Nth INPUT packet |
| `--stale-seq` | replay an old data seq every 10th INPUT packet |
| `--force-hash 0x…` | declare a wrong hash in the SCHEMA JSON |
| `--data-seq-start N` | start the data counter here (e.g. `2147483650`, past 2^31) |

The fault injectors are not conveniences — they are the **only reproducible evidence** for
behaviour real hardware will not produce on demand:

| Flag | What must happen in Unity |
|---|---|
| `--stale-seq` | the slot's `drops` counter climbs while the displayed values stay smooth |
| `--bad-hash-every 5` | `drops` climbs, the console shows a rate-limited warning, values update at 4/5 speed |
| `--no-schema` | 3 s after Assign the slot goes vacant with `device never sent a schema`, and the device is RELEASEd |
| `--force-hash 0xDEADBEEF` | the slot goes vacant **immediately** (not after 3 s) with `schema hash mismatch: device says 0xDEADBEEF, this package computes 0x… (canonical: …)` |

### ⚠ Running it on the same machine as Unity

The script binds **47600**, and so does Unity's discovery socket (`0.0.0.0:47600`,
`SO_REUSEADDR`). Unity's CLAIM is a **unicast** to `<device ip>:47600`, and PROTOCOL.md §2.2 says
it plainly:

> Unicast datagrams are delivered to **exactly one** of them, and *which one is unspecified*.

So the script binds a **concrete local IPv4 by default** (auto-detected; it refuses `0.0.0.0`
outright). Windows prefers the socket with the more specific bind address, which is the only
stable way to coexist — but it is an implementation behaviour, not a protocol guarantee.

**Failure symptom:** you press Assign, the slot sits on `claiming…`, it times out after 1.5 s, and
nothing in any log points at the cause. That means the unicast went to Unity's own socket.

**Fix:** run the script on a second machine on the LAN. Do not spend time fighting it. It also
prints its bound endpoint on startup and reminds you of this if no CLAIM arrives within 5 seconds.

For purely local testing where Unity is not running, `--bind 127.0.0.1 --broadcast 127.0.0.1`
sidesteps the whole issue.


---

## `altctrl_session_probe.py` — control-plane checks

Three checks that used to be PowerShell snippets in `Firmware/README.md`. Each prints PASS or FAIL
and exits 0 or 1.

```
python Tools/altctrl_session_probe.py listen
python Tools/altctrl_session_probe.py dedup --ip 192.168.1.42 --role test_device
python Tools/altctrl_session_probe.py busy  --ip 192.168.1.42 --role test_device
```

| Subcommand | What it proves | Requires |
|---|---|---|
| `listen` | the discovery socket really shares UDP 47600, so several Unity instances each see every device | run it *while* Unity's Device Browser is open |
| `dedup` | a retransmitted CLAIM re-ACKs instead of creating a second session | an **idle** device |
| `busy` | a CLAIM against a held device returns BUSY with `hdrSession = 0`, and does not disturb the owner | a device your Unity **has** claimed |

`dedup` and `busy` claim from an **ephemeral** source port, which is exactly what makes the device
treat them as a different instance — so they are safe to run alongside a live Unity session.
`dedup` hands the device back with a RELEASE when it finishes.

`dedup` cannot work against a claimed device: the BUSY branch deliberately records nothing in the
dedup table, so a retransmit just produces a second BUSY and `duplicate` is never printed.

---

## `pack.py` — build the redistributable packages

```
python Tools/pack.py                 both
python Tools/pack.py --unity         only the UPM tarball
python Tools/pack.py --arduino       only the Arduino ZIP
python Tools/pack.py --list          also print every packaged path
```

Writes `dist/com.altctrl.link-<version>.tgz` (npm layout, every path under `package/`, which is
what *Install package from tarball* expects) and `dist/AltCtrlLink-<version>.zip` (a single
`AltCtrlLink/` root folder containing `library.properties`, which is what *Add .ZIP Library*
expects).

Versions come from `package.json` and `library.properties`; the script warns if those two and
`library.json` have drifted apart.

**`secrets.h` is never packaged.** The directory walk skips every file with `secrets` in its name
except `secrets.h.example`, along with `.env` files, keys, logs, build output and earlier release
archives. Both archives are then re-opened and checked again, including for:

- `WIFI_SSID` / `WIFI_PASS` values or `begin("…", "…")` arguments that are not the placeholders,
  which catches credentials typed into a sketch or into `secrets.h.example`;
- a missing license, README or manifest.

An archive that fails is deleted and the script exits with an error. The credential check only
knows these patterns, so still read the `--list` output before publishing.

`.meta` files are included, `Samples~` among them. That is deliberate: the sample scene references
its script by GUID, and without the committed `.meta` Unity would mint a fresh GUID on import and
the component would come in as *Missing (Mono Script)*.

---

## `OfflineTests/` — run the EditMode tests without Unity

```
dotnet run --project Tools/OfflineTests
```

`Runtime/Protocol`, `Runtime/Schema` and `Runtime/Data` reference **zero** UnityEngine API — the
only file in that dependency cone that does is `Runtime/AltCtrlLog.cs`, which `Shim.cs` stands in
for. So the `Tests/Editor` suite compiles and runs in a plain `net8.0` console app, with
`Runner.cs` driving `[Test]` methods by reflection. The exception is `SessionReliabilityTests.cs`,
which uses real sockets and the slot layer and runs only in Unity's Test Runner.

Two details that are load-bearing:

- `AssemblyName` must stay `AltCtrl.Link.Tests`, or the `[InternalsVisibleTo]` in
  `Runtime/AssemblyInfo.cs` stops applying and every test touching an internal fails to compile.
- nunit is globbed out of `Library/PackageCache/com.unity.ext.nunit*/`, so **the project must have
  been opened in Unity at least once** on this machine. `global.json` pins the SDK, because the
  machine default here cannot target net8.0.

**Compiling is not the same gate as running.** A compile check has never executed a single
assertion; the first time these tests were actually run this way, 2 of 27 failed. Keep new logic
out of `Runtime/Session/` and `Runtime/UI/` when it can live in the UnityEngine-free layers,
precisely so it stays testable here.

---

## Checking backward compatibility with older editors

`package.json` claims `"unity": "2022.3"`. Two different things have to hold for that claim to be
true, and only one of them is about C#.

**The code.** Point a throwaway csproj at an older editor's reference assemblies and compile each
asmdef separately:

```xml
<UnityData>C:\path\to\2022.3.42f1\Editor\Data</UnityData>
<TargetFramework>netstandard2.1</TargetFramework>
<LangVersion>9</LangVersion>
<Reference Include="$(UnityData)\Managed\UnityEngine\*.dll" />
```

Same shape as the per-assembly check described above, with `UnityData` swapped. Use the **oldest**
installed patch of the oldest supported minor. Always confirm the output DLL actually contains a
type you expect — an empty `Compile Include` glob also "succeeds".

**The assets.** This is the part that actually breaks. **Unity upgrades scene and prefab files but
never downgrades them.** A `.unity` saved by Unity 6 carries higher `serializedVersion` numbers
(RenderSettings 10 vs 9, LightmapSettings 13 vs 12, Light 13 vs 10) and older editors have no
conversion path for them. So any scene a package ships must be **authored by the oldest editor it
claims to support**; every newer one then opens it as a routine upgrade.

Do not hand-edit the version numbers — let the old editor write the file:

```
"C:/path/to/2022.3.42f1/Editor/Unity.exe" -batchmode -nographics -quit \
  -createProject <tmp> -logFile <log>
# stage the package + sample script (keeping its .meta GUID) into <tmp>, then
"C:/path/to/2022.3.42f1/Editor/Unity.exe" -batchmode -nographics -quit \
  -projectPath <tmp> -executeMethod BuildQuickStartScene.Build -logFile <log>
```

Batchmode uses the machine's existing Unity licence; no activation step is needed. A compile error
anywhere in the project silently skips `-executeMethod`, so always grep the log for both `error CS`
and your own marker line rather than trusting the exit code.

**End-to-end acceptance** is worth running against the real tarball rather than the working tree:
put `"com.altctrl.link": "file:../altctrl.tgz"` in a throwaway project's `manifest.json`, then two
batchmode passes — one calling `Sample.Import()`, one opening the imported scene (a sample imported
in a batchmode run is not compiled until the next domain reload). In the second pass, a script
Unity could not resolve shows up as a `null` entry in `GetComponents<Component>()`; read the
component's fields through `SerializedObject` so the check needs no compile-time type reference.

Delete `Library/` in the throwaway project when switching it between an embedded package folder and
a tarball — a stale compilation cache still points at the old source paths and fails with a wall of
`CS2001: Source file could not be found`.

## Source-only checkout

This repo ships the libraries, not a Unity development project. For offline unit tests, pass the NUnit assembly from a Unity project with Test Framework installed, e.g. `dotnet run --project Tools/OfflineTests -p:NUnitPath="path/to/nunit.framework.dll"`. It is not redistributed here. Run `python Tools/test_pack.py` for packaging-safety regression tests.
