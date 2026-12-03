# A grid map that is generated once and then changed

**Date:** 2026-12-01 · **Status:** design research, standalone — deliberately does not inherit the earlier
world-generation study. Scope: storage, generation and mutation of a fixed-size 2-D tile grid, top-down,
one value per tile. Not covered: rendering, art, buildings-as-entities, simulation logic.

**The decision this document answers:** the grid is procedurally generated in several passes at creation,
and afterwards **the terrain itself can change**. That single requirement rules out every design in which
the map is a pure function of the seed, because such a map has nowhere to put a hole somebody dug.

---

## 1. What "mutable" costs, stated up front

If only *entities* moved on the grid, the map store would be trivial: coordinates plus a seed. Once the
**ground tile** changes, three things become true at the same time:

1. The tile grid is **state**, so it must be persisted — it can no longer be recomputed from a seed alone.
2. Persisting 256,000,000 tiles (16 km² at 1 m²) naively costs **512 MB–1 GB** and one monolithic blob.
3. Every generation change now has an **existing world to break**, so generation and storage versions can
   never again be one number.

The whole design is a response to (1)–(3), not an exercise in data structures.

---

## 2. The architecture: three layers, one of them disposable

| Layer | Contents | Stored? | Why |
|---|---|---|---|
| **Base** | pure function `(spec, chunkCoord) → tiles` | **no** — only the spec | recomputable, verifiable, free at rest |
| **Journal** | append-only deltas `(chunkKey, tileIndex, value, revision)` | **yes** | cost proportional to *what changed*, not world area |
| **Baked chunks** | materialised palette-compressed records | **yes**, once compacted | bounds read cost and save size |

Read path for a chunk: `base ⊕ sum(journal deltas for that chunk)`, or the baked record if it exists.
Nothing else. The base is **never rewritten** — that is what keeps regeneration, verification and
migration possible after players have changed the world.

Two operations, and only two:

- **materialise(chunk)** — recompute base, apply that chunk's deltas (or fork from its baked record).
- **compact(chunk)** — when a chunk's delta count crosses the threshold, bake it and drop the deltas.

---

## 3. Layout: fixed address space, not one fixed array

"Fixed size" must be interpreted as **fixed coordinates**, never as a single contiguous array.

- **Chunk = 64×64 = 4,096 tiles**, addressed by `chunkX = x >> 6`, `chunkY = y >> 6`.
- **Chunk-local indexing only:** `idx = (y & 63) * 64 + (x & 63)`.
  A `y * WorldWidth + x` global index is a trap — it makes the world size part of the data layout, so
  resizing the world later means reindexing every stored chunk. (See §9.)
- **Palette + packed bits per chunk**, the scheme Minecraft uses for its sections: a palette of distinct
  values, indices bit-packed into 64-bit words, floor 4 bits, 12 bits at 4,096 entries, and a reader that
  tolerates palettes larger than the writer produced ([Chunk format, Minecraft Wiki](https://minecraft.wiki/w/Chunk_format)).
- **Signed accessors returning "empty" out of bounds** so neighbour sampling at the edge never panics
  ([comfyengine, tilemaps for 2D games](https://comfyengine.org/blog/tilemaps-for-2d-games/)).

### Memory and save budget, worked for 16 km × 16 km at 1 m²

250 chunks per side → **62,500 chunks**, 256 M tiles.

| Representation | Per chunk | Whole canvas |
|---|---:|---:|
| raw `u16` per tile | 8 KB | **500 MB** |
| 4-bit palette (≤ 16 fills) | 2 KB | **125 MB** |
| 8-bit palette (≤ 256 fills) | 4 KB | 250 MB |

Only touched chunks exist. At a realistic 10 % touched rate with 4-bit palettes that is **6,250 chunks ×
2 KB = 12.5 MB** raw, and a typical zstd pass puts saves in the **2–5 MB** band. For reference, a
256×256 layer stored as plain `u16` is already 128 KB — the arithmetic is not subtle, the discipline is
in not materialising what nobody touched.

**Compression:** zstd, not a bespoke RLE. Epic's own engine decision benchmarks LZ4, LZ4 HC, zstd and
Oodle Kraken on the Silesia corpus and lands on **zstd level 6** as the default
([Epic Lore ADR-00016](https://epicgames.github.io/lore/developing/decisions/00016-compression-algorithm-selection)).
Keep LZ4 available for per-tick network deltas, where latency beats ratio.

---

## 4. Generation: passes over fields, seeded per chunk

Two rules carry determinism. Both are cheap now and near-impossible to retrofit.

**Rule 1 — no global RNG stream.** Every pass seeds from
`prng(hash(worldSeed, passId, passVersion, chunkX, chunkY))`. A single global sequence makes generation
order-dependent, and order-dependence is what breaks the moment generation is parallelised, a chunk is
regenerated after a long absence, or a pass is patched. This rule is the difference between a generator
you can maintain and one you can only tiptoe around.

**Rule 2 — passes write float fields, then tiles are derived.** Elevation, moisture, temperature,
fertility, density: each is a `float[]` grid. The tile is the *output* — an argmax over independent
score fields, or a threshold. Tile-writing passes produce rings and lattices; field-producing passes
produce natural distributions.

### Three pass classes, because not every feature fits in a chunk

| Class | Examples | Mechanism | Cost |
|---|---|---|---|
| **Local** | soil, biome classification, scatter detail | per chunk, parallel, no cross-chunk state | 1× |
| **Neighbourhood** | erosion, blur, coastal smoothing | materialise chunk + **8-tile halo**, discard the margin | 1.56× (`(64+16)² / 64²`) |
| **Global** | rivers, road network, settlements | one pass over a **coarse lattice**, sampled by local passes | once per world |

The global class is the answer to "the river crosses a chunk boundary and both sides disagree". Carve it
at coarse scale (16-tile cells → a 1,000×1,000 float lattice, 4 MB per field; or 64-tile cells at 250×250
for the cheap version), then have local passes sample the coarse field's gradient. Nothing global is
decided inside a chunk.

### Signatures per pass, not per world

Each pass contributes its own hash to a `PassManifest`. Two payoffs:

- A save records **which passes produced it**, so a change to pass 6 does not require migrating worlds
  whose pass 6 was already baked — only the affected ones.
- The canonical world signature becomes a vector, and a diff between two signatures localises the change
  instead of just reporting "different".

---

## 5. Mutation: store the result, keep the intent as metadata

The tempting design is to persist edit *intents* and replay them over a regenerated base. **Do not make
replay authoritative.** One generator change and every replay produces different ground — silently, for
every existing world, with no way to tell which edits were lost.

The cheap fix is to keep both:

- **Authoritative:** the materialised tile delta (what the tile actually became).
- **Alongside it:** the intent (`PlaceBuilding`, `CarveRoad`, `Zone`, `Terraform`) for undo, UI,
  audit and tooling.

Metadata overhead is trivial next to being able to change the generator.

**Every mutation is a command, never a direct tile write from UI code.** The command layer validates
invariants *before* appending: bounds, terrain legality (no building on deep water), no cutting a
transport link, no orphaned entity after terraforming. A rejected command appends nothing, so the
journal never contains a half-applied edit.

**Journal sizing:** 1 M edits × 8 bytes (`u32 chunkKey + u16 tileIndex + u16 value`) = **8 MB** raw,
roughly 2–3 MB compressed. Per-chunk revision counters plus one global `editRevision` let clients cache
on `(specSignature, editRevision)` and refetch only the chunks whose revision moved.

---

## 6. Compaction, and why the threshold matters

Compaction converts a chunk's deltas into a baked record and truncates them. Threshold: **the smaller of
512 entries or 20 % of the chunk's tiles (819)** — in practice 512, i.e. one eighth of a chunk.

- Too low → constant re-baking, and the baked record churns on every edit.
- Too high → reads apply hundreds of deltas on a hot chunk, and the journal grows unbounded.

Compaction must be **idempotent and lossless**: baking twice changes nothing, and `base ⊕ deltas` before
equals the baked record after, bit for bit. That equality is a property test, not a review item (§8).

---

## 7. Persistence format, versioned three ways

```
Header
  formatVersion      — layout of this file
  generatorVersion   — the pass set that produced the base
  passManifest       — per-pass id + version + hash
  spec               — seed, width, height, tileSize, pass params (all of them, explicitly)
  editRevision
Chunk records        — chunkKey, palette, packed indices, zstd block
Journal segments     — append-only, fenced by editRevision, safe to truncate after compaction
```

Three independent version numbers, and they answer three different questions: *can I parse this*,
*can I reproduce its base*, *how far along are its edits*. Collapsing them into one is a fight you lose
in month six.

**Migration policy:** restoring an old save runs `base = generate(spec)`; if any pass hash differs from
the file, either run a registered migration per pass, or — preferred — **keep the old pass implementation
for baked chunks and only use new passes for newly materialised ones.** Because chunks are independent,
a world can legitimately contain terrain from two generator versions, with a seam where it was explored.
That is ugly in theory and completely fine in practice; it is what "we can change generation without
destroying saves" actually looks like.

**Critically: persist every parameter that affects output.** A nullable options object falling back to a
`Default` instance is a live grenade — the defaults are precisely what a rework changes, so every old
save silently changes terrain the day defaults move.

---

## 8. Tests that catch the real failures

1. **Regeneration determinism** — same spec, 1,000 shuffles of chunk order, identical tiles and identical
   pass hashes.
2. **Reload equality (fuzz)** — apply a random sequence of edits, compact at random points, save, reload,
   assert the tile grid is bit-identical. This is the single test that catches delta-ordering and
   compaction bugs.
3. **Command rejection atomicity** — a rejected command leaves journal length and revisions unchanged.
4. **Compaction idempotence** — compacting twice yields identical bytes.
5. **Halo independence** — generating a chunk with a doubled halo produces identical interior tiles,
   proving no neighbour state leaks beyond 8 tiles.
6. **Out-of-bounds silence** — neighbour sampling on every edge and corner returns "empty", never throws.

---

## 9. Resizing the world later

Because indexing is chunk-local (§3), growing the map is **append-only**: add chunk rows/columns, nothing
existing is touched. Shrinking is the only case that needs care — deltas outside the new bounds must be
quarantined rather than deleted (players may grow it back), and entities must be relocated or removed
with a rule the PO agrees to. Designing for this costs one rule now; retrofitting it means reindexing
every save.

---

## 10. Rejected alternatives and why

| Rejected | Reason |
|---|---|
| Store the full `u16` array | 500 MB of mostly-empty canvas, monolithic saves, worst-case load; scales with world area instead of with change |
| Seed + replay all edits, store no tiles | Smallest saves, but any generator change corrupts every save silently — and terrain mutation means generator changes are routine |
| RLE the entire world (Terraria-style) | Ships real games ([WLD format](https://seancode.com/terrafirma/world.html) carries `Generator Version` and RLE tile data), but random access is poor and it degrades badly under fragmented edits — the wrong shape for an editable grid |
| Immutable HAMT / copy-on-write for the whole tile grid | Excellent for snapshots and undo, but CHAMP-class structures still cost tens of bytes per entry ([CHAMP paper](https://ir.cwi.nl/pub/24029/24029B.pdf)); per-tile persistent nodes over 256 M tiles is out of the question. Use it for the *journal index*, not the tiles |
| Global RNG stream across passes | Simplest to write and the one that quietly makes every pass order-dependent |
| Tile-writing passes throughout | Produces the lattices and rings that field passes exist to avoid |
| One version number | Cannot distinguish "cannot parse" from "cannot reproduce" from "out of date", so every migration policy degrades into guesswork |

---

## 11. What must be measured before committing

1. **Chunk materialisation with halo** — target p99 < 2 ms so ~100 visible chunks fit a frame with
   parallelism factored in.
2. **Compaction threshold sweep** — 256 / 512 / 1,024 entries against read latency and save size; pick the
   knee with data, not intuition.
3. **Save size at realistic density** — 1 M edits, 10 % chunks touched: expect ~12.5 MB of chunk records
   plus ~8 MB journal, compressing to single-digit MB. If that lands under ~50 MB the design is safe for
   years.
4. **Fuzz duration** — how long the reload-equality test takes at 1 M edits; it must stay in CI.
5. **Worst-case chunk** — a fully terraformed chunk's palette width; if it exceeds 8 bits, verify the
   12-bit path and its read cost.

---

## 12. The smallest slice that proves the design

Build the **chunk store + journal + compaction** behind a trivial two-pass generator, with the fuzz
reload-equality test. ~**3–4 days**. It exercises every hard decision — addressing, palette compression,
delta application, compaction, revisions, migration — while the generators are still simple enough to
debug.

Order after that: neighbourhood pass with halo (+2 days), global coarse pass (+3 days), command layer with
invariants (+2 days), network delta sync (+1–2 days), resize and quarantine (+1 day).

---

## 13. Open questions for the PO

1. **Does the world ever need to shrink?** Growing is nearly free; shrinking needs a rule for entities and
   quarantined edits.
2. **Is undo a product feature or a dev tool?** If product, the journal needs per-player attribution and a
   retention policy.
3. **May terrain from two generator versions coexist?** I recommend yes (§7) — otherwise every generator
   change becomes a mandatory world migration.
4. **Terraforming scope** — can players reshape water and elevation, or only ground covers? Water level is
   a global field, so letting players move it is a much larger commitment than letting them pave.
