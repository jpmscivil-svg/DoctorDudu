# Synthetic data rules

Everything in this repository that looks like device data is invented.

| Value | Where | Why it is allowed |
|---|---|---|
| `Demo Box A`, `Demo Box B`, model `DD-Box S`, manufacturer `Doctor Dudu Demo` | `src/DoctorDudu.Simulation` | Invented names |
| Fingerprints `doctordudu/ddbox/...` | Simulation, catalogue | Invented format-compatible strings |
| Serial `0123456789ABCDEF` | Simulation | A widely used placeholder that real cheap boxes report; it demonstrates identity tier B. Allowlisted in the scanner |
| `com.demo.*`, `com.example.demo.*` packages | Simulation, catalogue | Invented packages |
| Android IDs, salts, nonces, HMACs in tests | `tests/` | Derived at runtime from labelled seeds; no identifier-shaped literal exists in the source |
| Demo identity fingerprints | `DemoFleet.DemoIdentityFingerprint` | Computed at runtime with a labelled non-secret demo key |
| `127.0.0.1:5555` | Fake adb tests | Loopback only |

Never add real scans, package lists from the owner's boxes, real serials or IDs (or their hashes), IP or MAC addresses, SSIDs, logs or keys. Keep real device data outside the repository, even after it becomes private.
