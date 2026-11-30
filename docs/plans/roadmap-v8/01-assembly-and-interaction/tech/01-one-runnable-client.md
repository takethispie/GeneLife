# Step 01 — One runnable client

## Problem

Two scenes each hold half the app:

    scenes/Main.tscn      Main (Node2D) + WorldCamera (Camera2D) + World (Node2D)
                          + HudLayer (CanvasLayer) -> HudRoot
                          NO input handling in Main.cs
    scenes/CityMap.tscn   CityMap (Node2D) + Camera (Camera2D)
                          NO HUD, no CanvasLayer
    project.godot         run/main_scene = "res://scenes/Main.tscn"

A person running the project gets a HUD over a world they cannot move; running `CityMap.tscn`
gives a map they can move with no HUD. Neither is the client.

## Change

1. Decide the canonical scene and say so in its header comment. Recommendation: `Main.tscn`,
   since it is already `run/main_scene` and already hosts `HudLayer`.
2. Give the canonical scene the map. If `Main.cs` already builds the world, add only the
   camera control; if it does not, instantiate the existing map scene under `World` rather
   than copying its logic.
3. If `CityMap.tscn` must survive for the headless protocol selftest, say exactly that in a
   header comment. It was picked up by mistake precisely because nothing said so.

## Acceptance

- `godot --path .` opens a client with a visible HUD and a drawn map.
- Which scene is canonical is stated in the PR body and in the scene's own header comment.
- `--verify-hud` still reports 60/60.
