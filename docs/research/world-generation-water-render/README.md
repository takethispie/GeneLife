# Rendered before/after — the water predicate (32000 world fix)

Rendered evidence for the card *"fix(map): world generation is O(area) — a 32000 world takes 50 min and
freezes the API"*, which replaced the water carve's global sequential rejection sample with a
per-coordinate predicate (`MapGenerator`'s `WaterField`). See the PR description for the measurements;
this folder holds only the pictures.

The generated world changes on purpose. Water is no longer drawn by a world-wide random fill, so the
scattered water tiles move; the **character** of the world does not — scattered water on the road grid,
a dry centre spawn region, dry lot interiors. The water-free warning in the legend below is why
`Water_free_world_is_unchanged` in `MapGenerationGoldenTests` still pins the *same* digest as before.

| File | What it shows |
|---|---|
| `world-256-before-after.png` | The 256×256 world (seed 1, default generation options), 3× nearest-neighbour, **before** on the left, **after** on the right. |
| `world-256-diff.png` | The same pair as a diff: red where the tile changed, dark where it did not. Only the water speckles move — the road grid is untouched. |
| `world-1024-zoom-before-after.png` | A 32×32-tile block of the 1024×1024 world at 16×, straddling one vertical and one horizontal road, before on the left, after on the right. Every water tile sits **on** a road line: a lot interior never carries water. |

Legend: **green** = land, **grey** = road, **blue** = water.

Both dumps come from the *same* inputs (seed 1, `MapGenerationOptions.Default`); the "before" dump was
produced by `origin/develop` and the "after" dump by the branch. They are a pixel-level record, not a
hand-drawn mock-up.

## Reproducing

The dumps are `TileFlags` bytes (`Genelife.Domain/Map/TileFlags.cs`: 1 land, 2 road, 16 water) in
row-major order over `MapOptions.Bounds`:

```csharp
var map = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 1024, Height = 1024 });
File.WriteAllBytes("tiles-1024.bin", map.Tiles.Select(flags => (byte)flags).ToArray());
```

Render them to PNG with any palette mapping (the images here use the legend above; the renderer is a
throwaway ~80-line Python script using only `zlib`/`struct`, kept out of the repo).
