> **CORRECTION 2026-11-30 — the boot criterion no longer names an extent.** The product world extent
> was halved from 32000×32000 to 16000×16000 (sim #188 / client #53), which made the original
> "live 32000x32000 server" criterion unmeetable. It now boots against the extent the server actually
> serves (`MapOptions.Default`), so the check cannot go stale again on a resize.

- [ ] Tracks 01-05 delivered and merged to develop
- [ ] `godot --path .` opens one client: map, HUD, camera, genoses
- [ ] `--verify-hud` 60/60 on the release candidate
- [ ] runtime CI job green, including the assembled-app assertions and their negative controls
- [ ] client boots against a live server at the product default extent (`MapOptions.Default`) with `degraded=0` and a matching spec hash
- [ ] no visible string traces to a server prose field (AC-5 assertion wired)
- [ ] every list panel caps at 5 entries with `+N more`
- [ ] refused actions render a cause (AC-4b), forced in a test
- [ ] `GeneLife.Desktop` still private; lander and develop-guard still the enforcement
- [ ] reviewer sign-off against a named build (record the commit)
