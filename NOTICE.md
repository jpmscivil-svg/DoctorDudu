# Notices and third-party ledger

**Doctor Dudu has no project licence. Copyright (c) 2026 Joao. All rights reserved.**
The source is visible while the repository is public during development, but no permission is granted to copy, modify or redistribute it (owner decision OD-4b, doc 08).

## Third-party code and data included in this repository

**None.** The G1 build contains no copied third-party source code, data, images, fonts or logos, and no NuGet packages.

| Item | How it is used | Licence / terms | Included in repo? |
|---|---|---|---|
| .NET 10 runtime and base class libraries | Build and run | MIT (.NET Foundation) | No (installed by the user / CI) |
| SQLite | Called through the operating system's own library (`winsqlite3.dll` on Windows, `libsqlite3` on Linux) | Public domain | No |
| Segoe UI / Segoe Fluent Icons / Cascadia Mono fonts | Referenced by name; supplied by Windows | Microsoft font terms | No |
| Android adb wire protocol | Implemented independently from reading AOSP `packages/modules/adb` (Apache-2.0) at pinned revisions listed in doc 17; no code copied | Apache-2.0 (source consulted) | No code included |
| Android platform-tools (`adb.exe`) | Not used in G1. Later stages expect the **user-installed** official package; it is never bundled or committed | Android SDK License Agreement | No, and blocked by the privacy scanner |

## Knowledge sources (not imported in G1)

The trusted-source allowlist (`src/DoctorDudu.Evidence.Fetch/Data/allowlist.v1.json`) names these public sources at pinned revisions. **No data from them is included.** If any is imported later, each record must carry its URL, commit, licence and attribution here.

| Source | Pinned revision | Licence | Status |
|---|---|---|---|
| TV Slim catalogue (`jolabs40/TVSlim`) | `c7a7f468b74ea5e0e03ddb3be25db556494b869d` | Apache-2.0 (logos excluded) | Listed only |
| CleanYourTV device notes (`Gathin23/CleanYourTV`) | `3de030ded68a046cd45a79aab9e53fb031ce639b` | MIT | Listed only |

**Excluded by policy:** GPL/AGPL code or data (e.g. UAD-NG, TV Control Center) and anything from ATV Optimizer (all rights reserved).

## G1 catalogue

`src/DoctorDudu.Knowledge/Data/catalogue.g1.json` was written for the simulation build. It is original text, labelled unverified, and its `com.demo.*` / `com.example.demo.*` entries are invented.
