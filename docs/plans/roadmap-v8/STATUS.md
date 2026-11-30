# Roadmap V8 — delivered state

Last updated: 2026-11-29. This records what is DELIVERED, per the roadmap convention. It is
not release sign-off.

## Delivered before this roadmap opened (the foundation)

- Chunk protocol adopted from the server contract; RLE decode; chunk cache with spec-change
  purge and a back-off path — `MapProtocolSelfTest` passes 40 checks against a live server.
- World extent driven by the manifest: the client renders the server's extent at chunk 64 with
  `degraded=0` and a spec hash matching the server. *(CORRECTION 2026-11-30: this line recorded a
  32000x32000 render; the product extent is now 16000x16000, and the client follows the manifest either
  way.)*
- HUD skeleton with the Civic Paper token set; node-tree contract obeyed (no UI under
  `WorldCamera`).
- AC-1 (fonts bundled, display weight proven), AC-2 (HUD scale independent of zoom),
  AC-3 (1920x1080 frame; every visible panel has non-zero area), AC-6 (contrast) — all MET
  by `--verify-hud` (60/60).
- CI: `build` (Release compile) and `runtime` (Debug build, `--headless --import`,
  `--verify-hud`, boot) as required checks; auto-lander whitelists this repo for develop.
- Server-side: a genos' workplace and home building are exposed so a client can show
  occupancy (card `t_15b9187e`). Replication carries entities in the same batch as chunks.

## Delivered by this roadmap

_none yet_

## Open defects carried into this roadmap

- **Two half-built scenes.** `scenes/Main.tscn` (the project main scene) has the HUD but no
  camera input; `scenes/CityMap.tscn` has the input but no HUD. No genos rendering anywhere.
  Card `t_57a79f1d`. Track 01.
