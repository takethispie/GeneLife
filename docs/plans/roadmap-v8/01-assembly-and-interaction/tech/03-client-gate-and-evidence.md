# Step 03 — Keep the gate honest

## Problem

`--verify-hud` passes 60/60 while the client is unusable. The gate is not wrong — it asserts
what it was asked to (fonts, HUD scale, panel area, contrast) — but it is a HUD gate, not a
client gate. A person running the project found a map with no HUD and no input, and nothing
in CI would ever have caught it.

This is the same failure shape the team has hit before: an existing check that asserts the
nearest easy thing rather than the claim a person would make.

## Change

1. Extend the runtime job so it also boots the CANONICAL scene and asserts the assembled
   app: the map is present, the HUD layer is present, and camera pan/zoom responds to the
   documented input. Keep it headless and keep it fast.
2. Give it a negative control: the check must fail if the HUD layer is detached or the camera
   script is removed. A check that cannot fail is not a check.
3. Keep `--verify-hud` as-is for the AC assertions. Do not fold the new assertions into it —
   they answer different questions.

## Acceptance

- The runtime job fails when the HUD layer is detached from the canonical scene (demonstrate
  it once, in the PR).
- The runtime job fails when camera control is removed (same).
- `--verify-hud` remains 60/60 and unchanged in meaning.
