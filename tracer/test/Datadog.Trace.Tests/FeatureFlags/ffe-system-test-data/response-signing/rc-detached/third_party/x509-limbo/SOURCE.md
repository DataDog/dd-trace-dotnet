# x509-limbo test data

- Repository: https://github.com/C2SP/x509-limbo
- Commit: `b12423782a88abead01141fa6582254e3eb49e74` (2026-11-17)
- File: `limbo.json`
- License: Apache License 2.0 (`LICENSE` in this folder, copied from that commit)

`../../feature-flags-v1/v1-limbo.json` has 4 chains from this file, as ordered
chains. A root without an AKI got an AKI keyIdentifier (and an SKI if it had
none); the root signature was not changed, because a trust anchor signature is
not checked. These cases have `"limbo_root_adapted": true`.
