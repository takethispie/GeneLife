# Step 02 — Camera and input model

## Today

Camera control exists only in `scripts/CityMap.cs:74-84`: the built-in `ui_left/right/up/down`
actions for pan, and keys `1`/`2`/`3`/`0` for zoom presets. There is no `[input]` section in
`project.godot` and no mouse or wheel binding anywhere.

The browser client is more developed here and is the reference: it has a dedicated
`input/camera-input.ts`, an `input/input-map.ts`, building selection, and touch support, each
with tests. The desktop client should not invent a different model — a player moving between
clients should not have to relearn the camera.

## Change

1. State the model explicitly in the client's docs: which actions pan, which zoom, whether
   the wheel zooms, whether drag pans, and the keyboard shortcuts.
2. Implement it in the canonical scene. Prefer named `[input]` actions in `project.godot`
   over raw key checks, so the bindings are rebindable and discoverable.
3. Keep the existing zoom presets working, or say in the PR why they were replaced.

## Acceptance

- Pan and zoom both work from the canonical scene, demonstrated by a short capture or a
  written sequence of inputs and observed result.
- The model is written down in one place, not only in code.
- No behaviour contradicts the browser client's model without a stated reason.
