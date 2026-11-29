# Doctor Dudu

**Diagnose. Optimise. Take control.** A Windows desktop "device doctor" for Android TV and Google TV boxes.

> **Status: G2, read-only.** Doctor Dudu can now *read* a real box through Google's adb on your PC. It has no code that can change a box: Disable / Restore / Remove stay switched off until G3 and its own safety tests. The two simulated boxes are still available with `--demo`.

No licence: all rights reserved. See [NOTICE.md](NOTICE.md).

## What G1 does
- Premium WPF interface: Devices, Health, Apps & Services, Configurations, Investigate, Medical Record.
- Two simulated boxes of the same model with different firmware and a shared placeholder serial (the real-world twin case).
- A read-only inventory through a strict allowlisted read registry and strict parsers. Statuses are explicit: observed, absent, unsupported, denied, stale, ambiguous, unreadable.
- Deterministic, offline recommendations from a small, labelled-synthetic catalogue, with dependency edges and evidence scope (exact firmware > model > generic).
- Keep / Investigate decisions saved to a durable SQLite medical record (WAL, `synchronous=FULL`, foreign keys, append-only history).
- Disable / Restore / Remove are always shown, always disabled, each with a plain-English reason.
- Online research is **off**. Only the reviewed allowlist is displayed; the shipped fetcher never touches the network.

## Build and run (Windows)
Requires the .NET 10 SDK. For live mode, also Google's Android platform-tools (adb) in `Documents\platform-tools` or on PATH; it is never bundled.

Double-click **Run Doctor Dudu.cmd** (live, read-only) or **Run Doctor Dudu (demo).cmd** (simulated boxes). Or by hand:

```powershell
dotnet build DoctorDudu.sln -c Release
dotnet run --project src/DoctorDudu.Desktop -c Release
```

Records live in `%LOCALAPPDATA%\DoctorDudu\demo\` and `%LOCALAPPDATA%\DoctorDudu\live\` (kept apart). Real-device data never goes in the repository.

### How live mode identifies a box without seeing its ID
The box hashes its own Android ID with a random salt from this PC (`sha256sum` on the box), and only the hash comes back. The PC then applies its own secret key (HMAC). Two boxes of the same model with a placeholder serial still get different identities, and another PC's installation cannot link them.

## Tests
The tests are a self-contained console runner (no NuGet packages):

```powershell
dotnet run --project tests/DoctorDudu.Tests -c Release
```

The core libraries and tests also build and run on Linux. The WPF desktop project needs Windows (or the Windows Desktop targeting pack).

## Repository rules (enforced before every commit)
```bash
git config core.hooksPath .githooks
```
- Only synthetic data. Never commit real scans, serials, Android IDs or their fingerprints, IP or MAC addresses, SSIDs, adb keys, logs or databases.
- Never commit `adb.exe` or any Android platform-tools file.
- No GPL/AGPL code or data, and nothing from ATV Optimizer.
- No project `LICENSE` file.
- The privacy scanner (`tools/DoctorDudu.PrivacyScan`) runs in the pre-commit hook and in CI. GitHub secret scanning is only a backstop: it does not recognise device identifiers.

## Architecture (G1 slice)
| Assembly | Role |
|---|---|
| `Domain` | Types, the four-transition policy, action gate |
| `Transport.Adb` | Smart-socket and shell-v2 framing over any `Stream` (no sockets in G1) |
| `Android.Read` | Allowlisted read registry, parsers, inspector |
| `Storage` | System-SQLite binding, medical record |
| `Knowledge` | Offline catalogue and deterministic recommender |
| `Advisory` | Catalogue explainer and claim validator (no device, storage or network access) |
| `Evidence.Fetch` | Allowlist, URL and address rules; disabled fetcher |
| `Application` | Workflows |
| `Simulation` | The two demo boxes (used only with `--demo`) |
| `Transport.Live` | The only network code: talks to adb on this PC (127.0.0.1:5037) using listing, connect (home-network addresses only) and registered reads |
| `Presentation` | View models (OS-independent) |
| `Desktop` | WPF views |

Test-only code (the fake adb server and the guarded-write simulator) lives in `tests/` and is never shipped.
