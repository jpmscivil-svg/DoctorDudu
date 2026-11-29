# Doctor Dudu

**Diagnose. Optimise. Take control.** A Windows desktop "device doctor" for Android TV and Google TV boxes.

> **Status: G1, simulation only.** This build shows two *simulated* boxes. It contains no code that connects to, or changes, a real device. Real read-only diagnostics (G2) and real changes (G3) each need their own safety tests and the owner's approval.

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
Requires the .NET 10 SDK.

```powershell
dotnet build DoctorDudu.sln -c Release
dotnet run --project src/DoctorDudu.Desktop -c Release
```

The demo record lives in `%LOCALAPPDATA%\DoctorDudu\demo\`. Delete that folder to reset the demo.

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
| `Simulation` | The two demo boxes (shipped, clearly labelled) |
| `Presentation` | View models (OS-independent) |
| `Desktop` | WPF views |

Test-only code (the fake adb server and the guarded-write simulator) lives in `tests/` and is never shipped.
