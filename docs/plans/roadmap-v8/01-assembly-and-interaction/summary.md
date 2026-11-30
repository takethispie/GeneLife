# Track 01 — Assembly & interaction spine

**Why this is the spine:** everything else is invisible until the client is one runnable app.
The PO tried to use it and got a map that could not be moved, with no HUD, and no genoses.
That is the state this track fixes.

**Outcome:** `godot --path .` (the project main scene, no arguments) opens a client where the
HUD is visible, the map is drawn from the live server, and the camera can be panned and
zoomed. One scene is canonical and the other is either deleted or explicitly demoted.

**Steps**

| # | step | document |
|---|---|---|
| 01 | One runnable client: merge the halves, name the canonical scene | `tech/01-one-runnable-client.md` |
| 02 | Camera and input model: what pans, what zooms, what is bound | `tech/02-camera-and-input-model.md` |
| 03 | Keep the gate honest: extend `--verify-hud` to assert the assembled app | `tech/03-client-gate-and-evidence.md` |

**Depends on:** nothing. This track is unblocked today.

**Does not touch:** the HUD layout (adriano's, and AC-1/2/3/6 are already MET) and the map
protocol (delivered).
