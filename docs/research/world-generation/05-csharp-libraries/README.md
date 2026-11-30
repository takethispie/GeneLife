# C#/.NET libraries for procedural 2D world generation

Stream 05 of the world-generation research set. Scope: what we can take as a NuGet
dependency (or vendor as source) for noise, seeded randomness, Voronoi/Delaunay,
graph algorithms, pathfinding, raster/grid handling and erosion — and what we should
write ourselves.

**Target runtime:** `net10.0` (see `Genelife.Domain/Genelife.Domain.csproj`). Every
library below either multi-targets `net10.0` or ships `netstandard2.0`/`2.1`, which is
consumable from `net10.0`.

**Evidence date:** 2026-11-30. Licences were read from the repository licence file or,
where a package exists, from the `.nuspec` `license` element — never from a README
badge or a package-listing summary. Framework support and activity come from the
`.nuspec` dependency groups, the `.csproj` `TargetFrameworks`, the repository
`pushed_at` date and the latest release tag. The verification log in §12 lists the
exact URLs.

---

## 1. Recommendation in one table

| Need | Take | Licence | Framework | Verdict |
|---|---|---|---|---|
| Noise / FBM | **FastNoiseLite** — vendor `CSharp/FastNoiseLite.cs` | MIT | single file, any TFM | **Adopt** (source, not package) |
| Seeded PRNG | **Write it** — SplitMix64 + xoshiro256\*\* | own code | — | **Write** (~80 LOC) |
| Voronoi cells / Lloyd | **SharpVoronoiLib** 1.3.0 | MIT | ns2.0, ns2.1, net9/10/11 | **Adopt** behind an interface |
| Raw Delaunay | **Delaunator** 1.0.11 | MIT | netstandard2.0, net471 | Optional (perf fallback) |
| Constrained Delaunay + polygon ops | **NetTopologySuite** 2.6.0 | BSD-3-Clause (JTS parts EPL-1.0/EDL-1.0 dual) | netstandard2.0/2.1 | Take only if needed |
| Graph algorithms (networks) | **QuikGraph** 2.5.0 | MS-PL | netstandard2.0 (+older) | **Adopt** |
| Pathfinding | **Write it** — Dijkstra maps + A\* on `PriorityQueue<,>` | own code | — | **Write**; GoRogue = fallback |
| Grid/raster utilities | **CommunityToolkit.HighPerformance** 8.4.2 (`Span2D<T>`) | MIT | ns2.0, ns2.1, net8 | Optional, cheap |
| PNG debug output | **SkiaSharp** | MIT | net8+ | Optional |
| Erosion | **Write it** | own code | — | **Write** (~300–500 LOC) |

Net: **two real dependencies** (SharpVoronoiLib, QuikGraph) plus one vendored MIT source
file, one optional geometry library, and a small amount of code we own. That is
deliberately conservative — see §2, §3 and §6 for why the tempting one-stop libraries
(GoRogue, Triangle.NET, `System.Random`) are not the right call here.

---

## 2. Noise / FBM

### FastNoiseLite — MIT — **adopt as vendored source**

`Auburn/FastNoiseLite`. The C# port is a single self-contained file
(`CSharp/FastNoiseLite.cs`, 2 505 lines) whose own header carries the MIT grant,
"Copyright(c) 2023 Jordan Peck ... Copyright(c) 2023 Contributors". The repository
licence is MIT and the file header repeats it, so the MIT terms demonstrably cover the
C# port and not just the C++ core.

- Provides Perlin, OpenSimplex2/OpenSimplex2S, Value, Value Cubic and Cellular noise,
  plus the fractal combinators we actually want: FBm, Ridged, PingPong, domain warp,
  and per-fractal octave/lacunarity/gain control. `SetSeed(int)` per instance.
- No package dependency, no native binaries, no allocation-heavy API; `GetNoise(x, y)`
  and `GetNoise(x, y, z)` on `float` coordinates.
- Repository is alive (last push 2026-10-17, 3 574 stars) but the published release is
  still **v1.1.1, 2024-03-05** — the project is effectively frozen, which for a noise
  function is fine.

Caveats worth writing into the ADR:

1. **There is no first-party NuGet package.** `nuget.org` only carries third-party
   repackages (`Udun.FastNoiseLite`, `VL.FastNoise`, `Tedd.FastNoise`, `FastNoiseOO`).
   Taking one of those means trusting an unverified publisher for code we can read in
   ten minutes. Vendor the file instead, keep the MIT header intact, and add a
   `THIRD-PARTY-NOTICES` entry.
2. Vendoring means we own upgrades. Pin the upstream commit hash in the notice file.
3. Output is `float`. That is fine for terrain, but do not let noise floats leak into
   anything that must be bit-reproducible across architectures; quantise to integers
   (`ushort` heightfield) at the boundary.

### FastNoise2 — MIT — **not for us**

`Auburn/FastNoise2` is MIT (v1.1.1 released 2026-02-24, active). It is C++17 with SIMD
kernels and exposes a **C API only**; there is no first-party managed binding. Using it
means RID-specific native assets, a P/Invoke layer, and a deployment story for the
Linux container — for a 2D tile world where the noise cost is not the bottleneck. Note
it as the option if we ever need 3D noise at volume on the server.

### SharpNoise — **LGPL-3.0 — blocker**

`rthome/SharpNoise`, a libnoise port, is **LGPL-3.0** (GitHub licence metadata says
LGPL-3.0; forks such as `VL.SharpNoise` inherit it). This is the trap in this space:
search results and blog posts frequently describe SharpNoise as "free/MIT". It is not.
LGPL on a statically-linked-in-practice .NET assembly obliges us to let recipients
replace the library — awkward for a server deployment, and a legal review we do not
need for a noise function. It is also stale (last push 2021-02-25).

### DotnetNoise — MIT but native — **avoid**

`DotnetNoise` 1.0.0 (19.7k downloads) declares `license type="file"`; the licence file
inside the `.nupkg` is MIT, "Copyright (c) 2016 Jordan Peck". So the *managed wrapper*
is MIT — but it is a wrapper over the native FastNoise DLL, so it drags in the same
RID-specific binary problem as FastNoise2 with none of the SIMD benefit.

### OpenSimplex2 (KdotJPG) — CC0-1.0 — **reference only**

`KdotJPG/OpenSimplex2` is **CC0-1.0** (public-domain-equivalent, ideal licence-wise) but
it is a multi-language reference implementation with no maintained NuGet package and
low recent activity (last push 2024-01-29). FastNoiseLite already ships
OpenSimplex2/OpenSimplex2S internally, so there is no reason to take both. Mention it
in the ADR as the fallback if we ever need to drop FastNoiseLite.

---

## 3. Seeded PRNG — write it

This is the one place where a dependency is actively harmful.

**`System.Random` is not a determinism primitive.** Microsoft's own remarks:

> "The implementation of the random number generator in the `Random` class isn't
> guaranteed to remain the same across major versions of .NET. As a result, you
> shouldn't assume that the same seed will result in the same pseudo-random sequence
> in different versions of .NET."

`Random(seed)` changed algorithm between .NET Framework and .NET Core, and the docs
warn the sequence may change again. A world seed must reproduce a world after a runtime
upgrade, so `System.Random` is out — as are `Random.Shared`, `Guid.NewGuid()`,
`string.GetHashCode()` (randomised per process) and `object.GetHashCode()`.

**Scope (recorded 2026-11-30):** this ban covers the **terrain generator** (`Genelife.Domain/Map/Generation/`). The population and trait draws still use `System.Random` as a known, documented exception — see the ruling trail in `world-generation/README.md` §12, which names the six call sites and the remedy.

Candidate packages, both rejected as unnecessary:

- **PCGSharp** (`igiagkiozis/PCGSharp`) — MIT, a PCG32 implementation, last push
  **2018-04-05**, 53 stars, and not published under that package id on nuget.org.
  Correct licence, but it is ~200 lines of abandoned code we would have to vendor and
  own anyway.
- **Math.NET Numerics** — MIT, 5.0.0 stable (6.0 still beta), targets
  `netstandard2.0`/`net5.0`/`net6.0`. Its `MersenneTwister` is a documented, stable
  algorithm. Legitimate, but a large dependency to acquire for one generator.

**Recommended instead:** ~80 lines in `Genelife.Infrastructure` (or a small
`Genelife.WorldGen` project):

- `SplitMix64` to expand one int/ulong world seed into per-subsystem streams
  (`world`, `settlements`, `roads`, `names`), so adding a feature does not shift every
  other subsystem's numbers.
- `xoshiro256**` (Blackman/Vigna, public-domain reference implementations) for the hot
  stream; integers only on the deterministic path, `NextDouble()` via
  `(x >> 11) * (1.0 / 9007199254740992.0)`.
- A pinned golden test: seed → first 16 `ulong` outputs, committed as JSON, asserted in
  CI. That test is the actual guarantee; the algorithm choice is secondary.
- No `float`/`double` arithmetic inside generation decisions where an integer comparison
  will do — the same determinism argument as §3.

Known-good test vectors exist for xoshiro256\*\* upstream; copying them into the test
makes accidental "improvements" obvious in review.

---

## 4. Voronoi / Delaunay

### SharpVoronoiLib 1.3.0 — MIT — **adopt for cells**

`RudyTheDev/SharpVoronoiLib`. Licence verified from the repository `License.md` (MIT;
copyright lines for Logan Lembke 2016, Sean Esopenko/Jeffrey Jones 2021, RudyTheDev
2022, plus contributors). `TargetFrameworks` in `SharpVoronoiLib.csproj`:
`net9.0;netstandard2.0;netstandard2.1;net10.0;net11.0` — an explicit `net10.0` target.
Version 1.3.0, repository active (last push 2026-11-10), 57 stars, ~14.8k NuGet
downloads.

What matters for us: Fortune's sweep producing **closed, clipped cells** for a
rectangular world, neighbour adjacency per site, and Lloyd relaxation (repeated
centroid recentring) — which is exactly the "evenly spaced district/parcel seeds"
primitive that streams 02 and 03 need. The clipping-to-rectangle support avoids the
usual "cells run off the edge of the map" cleanup.

Risk: small community. Mitigate by putting it behind our own `IVoronoiPartitioner`
interface (site in → cells + adjacency out), pinning the exact version, and adding
property tests (cell area sums to world area; every site is inside its own cell; the
adjacency graph is symmetric).

### Delaunator (nol1fe/delaunator-sharp) 1.0.11 — MIT — **optional**

MIT, verified in both `LICENSE` (Copyright (c) 2019 Patryk Grech) and the `.nuspec`
(`license type="expression"` MIT). `netstandard2.0` + `net471`; 505 stars; last push
2025-02-10; ~172k downloads. A straight port of Mapbox's Delaunator, which is **ISC**
(MIT-equivalent, permissive), so the port's MIT is compatible and the lineage is clean.

It is the fastest option for plain unconstrained Delaunay over a few thousand points,
but it gives you triangles and nothing else — no clipping, no constrained edges, no
polygon boolean ops. Only worth adding if SharpVoronoiLib's sweep measures too slow at
our site counts (unlikely below ~50k sites).

### NetTopologySuite 2.6.0 — BSD-3-Clause — **take only if constrained triangulation is needed**

This is the important correction to the "NTS is LGPL" folklore: that reflects older
(pre-2018) releases. The current package declares `license type="expression"`
**BSD-3-Clause**, and the repository `License.md` ("NTS - .NET Topology Suite
Licensing", dated May 1st 2018) states the project licence in BSD-3 terms. NTS is a port
of JTS, and JTS content is dual-licensed **EPL-1.0 or EDL-1.0** (Eclipse Distribution
License = BSD-style). The BSD-3 package declaration plus EDL election makes it
permissive; keep the `License.md` text in our third-party notices so the JTS provenance
is documented.

- `netstandard2.0`/`2.1`; latest release 2.6.0 (2025-03-12); repository very active
  (last push 2026-11-20), 1 733 stars. Maintained by the NTS org, used widely in GIS.
- `NetTopologySuite.Triangulate.VoronoiDiagramBuilder` and
  `DelaunayTriangulationBuilder` both exist in the current tree (verified at
  `develop/src/NetTopologySuite/Triangulate/`), along with robust predicates, polygon
  clipping, buffering, simplification and `PreparedGeometry`.
- Cost: it brings its own geometry object model (`Coordinate`, `Polygon`,
  `GeometryFactory`) and allocates accordingly. Adopting it means converting between our
  tile/grid types and NTS geometry at the boundary.

Take it if we need **constrained** Delaunay (roads and coastlines as fixed edges),
polygon union/difference for district boundaries, or robust orientation predicates. If
we only need "triangulate a point set", Delaunator or SharpVoronoiLib is enough.

### MIConvexHull 1.2.0 — MIT — **alternative**

MIT (`LICENSE.txt`, "Copyright (c) 2010 David Sehnal, Matthew Campbell"; `.nuspec`
`license type="expression"` MIT). `netstandard1.0`/`2.0`; 383 stars; last push
2026-10-22. Gives convex hull plus Delaunay/Voronoi in 2, 3 and higher dimensions with a
much smaller API surface than NTS. Reasonable substitute for Delaunator if we also want
a hull; slightly awkward API for 2D-only work.

### Triangle.NET — **blocker, do not use**

`wo80/Triangle.NET` is the maintained fork of the classic constrained-Delaunay library.
Its README is explicit:

> "The original C code published by Jonathan Shewchuk comes with a proprietary license
> ... I recommend not using this code in a commercial context. ... Due to the unclear
> licensing situation, there will also be no Nuget package release."

There is **no LICENSE file** in the repository; GitHub licence metadata is empty. Other
forks (`garykac/triangle.net` claims MIT) do not cure the upstream grant, because the
derived files still carry Shewchuk's header. This is a hard no for a commercial game,
and it is the single most common "just use Triangle.NET" recommendation on the internet
— expect to have to argue it down in review.

### geometry3Sharp — BSL-1.0 — **optional, not needed**

`gradientspace/geometry3Sharp`, Boost Software License 1.0 (permissive, no
attribution burden in binaries), 1 907 stars, includes 2D Delaunay/Voronoi plus a large
mesh/geometry toolkit. Last push 2026-01-09 but low recent activity, and the codebase is
Unity-flavoured and big. We do not need mesh processing for a tile world.

---

## 5. Graph algorithms for networks

### QuikGraph 2.5.0 — MS-PL — **adopt**

`KeRNeLith/QuikGraph` (the living fork of QuickGraph). Licence: `.nuspec`
`license type="expression"` **MS-PL**, also confirmed by GitHub metadata. Targets
`netstandard2.0` (plus net35/40/45); latest release **2.5.0, 2022-07-04**; last commit
2024-08-20; 559 stars; ~17.9M downloads. The README lists DFS, BFS, A\*, shortest path,
k-shortest path, maximum flow, minimum spanning tree and more.

Why it fits: the road/trade/water networks are genuine graphs — we need connected
components and bridges (is this village isolated?), MST (cheapest road backbone),
k-shortest paths (route redundancy), max-flow (capacity on a river crossing), and
topological ordering for dependency-ish flows. Writing all of that well is a week we do
not have; QuikGraph is mature and its algorithms are stable even though releases are
infrequent.

Licence nuance to record in the ADR: MS-PL is OSI-approved and permissive, but it is
*reciprocal at the file level* — if we modify MS-PL source files and distribute them, the
modified files must stay MS-PL. We consume it as a binary dependency and do not patch
it, so this is a non-issue, but it is the one licence in the set that is not
BSD/MIT-style, and the question will be asked.

---

## 6. Pathfinding

### Write it: Dijkstra maps + A*

Our pathfinding is 2D grid, 8-neighbour, integer or small-float cost per tile, on a
world that is already chunked. .NET 6+ ships `PriorityQueue<TElement, TPriority>`, so a
correct A\* is ~120 lines with a tie-breaking counter to keep expansion order
deterministic (important: equal-cost ties must resolve identically every run, or
generated roads wobble between seeds).

The more useful primitive for this game is the **Dijkstra map** (multi-source distance
field): flood from water, from existing roads, from settlement centres, then read
gradients to steer growth. That is ~40 lines, and it is a *field*, not a per-agent path,
so it is computed once per region per generation pass and reused by zoning, road
placement and spawn logic. No library models our cost surfaces better than we do.

Perf context: `docs/research/world-scale-migration-32000.md` already establishes that
we operate at a scale where wholesale per-tile A\* over the whole world is the wrong
shape. The fix is hierarchical (region graph → local grid), which is architecture we
own regardless of library.

### GoRogue — MIT — **fallback, not a default**

`Chris3606/GoRogue`: MIT (repository `LICENSE`, "Copyright (c) 2023 Christopher
Ridley"; `.csproj` `PackageLicenseExpression` MIT). `TargetFrameworks` include
`netstandard2.1`, `net5.0`–`net10.0`; stable **2.6.4** (~221k downloads), current
**3.0.0-beta11**. Provides a well-regarded A\*, goal maps ("Dijkstra maps"), flee maps,
FOV, map-generation steps and a component/factory framework.

The reason not to take it by default: it is a roguelike toolkit. Most of its surface
(components, factories, messaging, FOV, SadConsole integration) is irrelevant to a
server-side world generator, and v3 is still beta with breaking changes from v2. Its
`SadRogue.Primitives` companion (MIT, 1.6.1, explicit `net10.0` target) is genuinely
nice for grid/rectangle/region types, but `Span2D<T>` + our own `TileGrid` covers the
same ground with less conceptual weight.

Keep GoRogue in the ADR as the "if our A\* turns out to be subtly wrong and we need a
battle-tested one" escape hatch — pin 2.6.4, not the beta.

---

## 7. Raster / grid utilities

- **BCL is enough for storage.** A `TileGrid` over `Tile[]`, `ushort[]` heights and
  `byte[]` biome ids, indexed `y * width + x`, is faster and simpler than any wrapper.
  Add chunking (`ChunkKey → TileGrid`) for the 32k-scale world.
- **CommunityToolkit.HighPerformance 8.4.2** — MIT (repository `License.md` grants MIT
  to the .NET Community Toolkit; the GitHub metadata says "NOASSERTION" only because the
  repo also licenses docs under CC-BY-4.0). `netstandard2.0`, `netstandard2.1`,
  `net8.0`. Its `Span2D<T>`/`Memory2D<T>` remove the "2D array vs. jagged array vs.
  packed buffer" argument in code review. Cheap, optional, take it if we find ourselves
  hand-rolling index math.
- **SkiaSharp** — MIT (repository metadata MIT, 5 649 stars, active, last push
  2026-11-30; package 3.119.0 targets `net8.0`, `net6.0` and `netstandard2.0/2.1`).
  Good for dumping debug PNGs of heightfields and zoning. Native assets, but only in a
  debug/diagnostic path.
- **ImageSharp — flag: Six Labors Split License.** The `LICENSE` file grants Apache-2.0
  only if you are: consuming it in OSS/source-available software, consuming it as a
  *transitive* dependency, a for-profit with **< 1M USD annual gross revenue**, or a
  non-profit/charity. Every other case requires a paid Six Labors Commercial License.
  That is not a permissive licence in the sense this survey requires; it is a
  revenue-conditional one. As a direct dependency for a commercial game it is a
  **caution bordering on blocker** — pick SkiaSharp for our (debug-only) imaging needs.
- **System.Drawing.Common** — Windows-only since .NET 6 and unsupported on non-Windows.
  Out, because the generator runs in a Linux container.

---

## 8. Erosion simulation — write it

There is no maintained, permissively licensed C#/.NET erosion library. The survey
turned up only:

- research papers and blog write-ups (Firespark's "implementation of a method for
  hydraulic erosion" PDF; ranmantaru's droplet model),
- Unity projects (`SebLague/Hydraulic-Erosion` and forks) that are sample projects, not
  libraries, and are Unity-coupled,
- C/C++ single-file implementations (`guydols/HydraulicErosion`) with no managed port.

So the choice is: implement the droplet model, or skip erosion entirely.

Droplet-based hydraulic erosion is well-specified and small: spawn N droplets at random
positions, each with a direction of travel, speed, water volume and sediment load; at
each step take the bilinear height gradient, steer with inertia, compare sediment
capacity against slope and speed, erode or deposit, evaporate, repeat until the droplet
dies or leaves the map. 300–500 lines including tuning constants. Two hard requirements
for us:

1. **Determinism** — droplets must be seeded from our xoshiro stream, and any parallel
   pass must partition by region (not by "whoever gets there first"), so results do not
   depend on thread scheduling.
2. **Bounded cost** — erosion is O(droplets × steps). Run it on the heightfield *before*
   chunking, or per-chunk with halo cells, and cache the result keyed by (seed, params).

Cheaper alternative worth prototyping first: 1–2 passes of slope-limited thermal
diffusion plus a ridge-noise term. ~30 lines, visually "weathered" enough for a
colored-tile art style, and it never produces the pitted artefacts a mistuned droplet
simulator does. Start there; add droplets only if the art direction needs real valleys.

---

## 9. What we should write ourselves

| Component | Why not a dependency | Rough size |
|---|---|---|
| Seeded PRNG (SplitMix64 + xoshiro256\*\*) | Stability across runtimes is a hard requirement; packages are abandoned or heavyweight | ~80 LOC + golden tests |
| Poisson-disk / blue-noise site sampling (Bridson) | Existing C# versions are Unity-bound or stale; algorithm is 40 years old and 80 lines | ~80 LOC |
| Tile grid, chunk indexing, neighbour iteration | Domain-specific layout, perf-critical, must be allocation-free | ~200 LOC |
| Heightfield → biome/climate classification | Pure game design (see 01-terrain-and-climate) | domain |
| Road/zoning graph construction and rectilinear routing | Pure game design (see 03-roads-rectilinear) | domain |
| Dijkstra maps + A\* with deterministic tie-break | Ties must be stable; libraries do not guarantee our ordering | ~160 LOC |
| Erosion / thermal smoothing | No permissive library exists | ~300–500 LOC |
| Noise facade (octave presets, biome parameter sets, integer quantisation) | Thin adapter over FastNoiseLite; isolates the vendored file | ~100 LOC |
| Seed + parameter serialisation, world manifest | Must round-trip exactly to reproduce a world | domain |
| Deterministic iteration helpers (ordered dictionaries/sets) | `Dictionary` enumeration order is not contractual | ~50 LOC |

The pattern: dependencies for *algorithms with published correctness criteria*
(triangulation, graph theory), our own code for *anything that carries the world's
identity* (seeds, ordering, layout, tuning).

---

## 10. Adoption sequence

1. **Now:** vendor `FastNoiseLite.cs` with its MIT header and a `THIRD-PARTY-NOTICES`
   entry; add the PRNG and its golden-vector test; define `ITileGrid`/`TileGrid`.
2. **Zoning pass:** add SharpVoronoiLib behind `IVoronoiPartitioner`; write the
   area/adjacency property tests. Do not let SharpVoronoiLib types escape the adapter.
3. **Networks:** add QuikGraph where the road/trade graph needs MST, components,
   k-shortest paths or max-flow. If only Dijkstra is needed, skip it.
4. **Only if constrained triangulation or polygon booleans appear:** add
   NetTopologySuite 2.6.0 and record the JTS/EDL provenance in the notices file.
5. **Never:** Triangle.NET, SharpNoise, ImageSharp-as-direct-dependency, GoRogue 3.0
   beta, `System.Random` for anything reproducible.

---

## 11. Risks

- **Small-community packages.** SharpVoronoiLib (57 stars) and Delaunator (505 stars)
  are single-maintainer-scale projects. Pin exact versions, wrap behind interfaces, and
  keep the property tests that would catch a bad upgrade.
- **Vendored source has no upgrade path.** FastNoiseLite is frozen upstream; that is
  acceptable for a math routine but means we must record the commit hash we took.
- **MS-PL reciprocity (QuikGraph).** File-level copyleft on modified source; we do not
  modify it, so this is a documentation task, not an engineering one.
- **NTS provenance.** BSD-3 package, but JTS-derived files are EPL-1.0/EDL-1.0 dual;
  keep `License.md` in our notices.
- **ImageSharp's split licence** will be proposed by someone for PNG export. The answer
  is SkiaSharp (MIT) for debug output, and a commercial licence discussion if we ever
  ship image processing as a product feature.
- **Beta drift.** GoRogue 3.0 has been in beta through beta11; if we ever adopt it, pin
  2.6.4 instead.

---

## 12. Verification log (2026-11-30)

| Item | What was read | Result |
|---|---|---|
| FastNoiseLite | `raw.githubusercontent.com/Auburn/FastNoiseLite/master/CSharp/FastNoiseLite.cs` header; repo API licence + `pushed_at` | MIT in file header; MIT repo; push 2026-10-17; release v1.1.1 2024-03-05 |
| FastNoise2 | repo API licence, release | MIT; v1.1.1 2026-02-24; C++/C API only |
| SharpNoise | GitHub search + licence metadata | LGPL-3.0; push 2021-02-25 |
| DotnetNoise 1.0.0 | `.nupkg` `LICENSE` extracted | MIT (© 2016 Jordan Peck); native wrapper |
| OpenSimplex2 | GitHub search metadata | CC0-1.0; push 2024-01-29 |
| PCGSharp | repo API | MIT; push 2018-04-05; not on NuGet under that id |
| Math.NET Numerics | repo API + `mathnet.numerics` 5.0.0 nuspec | MIT; ns2.0/net5/net6; 5.0.0 stable |
| SharpVoronoiLib | repo `License.md`; `SharpVoronoiLib.csproj` TargetFrameworks; repo API | MIT; ns2.0/2.1/net9/10/11; 1.3.0; push 2026-11-10 |
| Delaunator | repo `LICENSE`; 1.0.11 nuspec | MIT; netstandard2.0/net471; push 2025-02-10 |
| NetTopologySuite | `License.md` (project + JTS sections); 2.6.0 nuspec | BSD-3-Clause package; JTS EPL-1.0/EDL-1.0; ns2.0/2.1; 2.6.0 2025-03-12 |
| NTS builders exist | raw file fetch `src/NetTopologySuite/Triangulate/*.cs` | HTTP 200 for `VoronoiDiagramBuilder` and `DelaunayTriangulationBuilder` |
| Triangle.NET | repo `README.md` "License" section; contents listing | No LICENSE file; author advises against commercial use; no NuGet |
| MIConvexHull | `LICENSE.txt`; 1.2.0 nuspec | MIT; netstandard1.0/2.0; push 2026-10-22 |
| geometry3Sharp | repo `LICENSE` | BSL-1.0; 1 907 stars |
| QuikGraph | `README.md`; 2.5.0 nuspec; repo API; releases API | MS-PL; netstandard2.0; 2.5.0 2022-07-04; push 2024-08-20 |
| GoRogue | repo `LICENSE`; `GoRogue.csproj`; NuGet flatcontainer | MIT; ns2.1/net5–net10; 2.6.4 stable, 3.0.0-beta11 |
| TheSadRogue.Primitives | 1.6.1 nuspec | MIT; netstandard2.1 + net5–net10 |
| CommunityToolkit.HighPerformance | repo `License.md`; 8.4.2 nuspec | MIT; ns2.0/2.1/net8 |
| SkiaSharp | repo API | MIT; push 2026-11-30 |
| ImageSharp | repo `LICENSE` (split-licence grant clause) | Apache-2.0 conditional / commercial above 1M USD revenue |
| System.Random determinism | Microsoft Learn `System.Random` "Notes to Callers" | Sequence not guaranteed across major .NET versions |

---

## 13. References

- FastNoiseLite — https://github.com/Auburn/FastNoiseLite
- FastNoise2 — https://github.com/Auburn/FastNoise2
- OpenSimplex2 — https://github.com/KdotJPG/OpenSimplex2
- SharpVoronoiLib — https://github.com/RudyTheDev/SharpVoronoiLib
- Delaunator (C#) — https://github.com/nol1fe/delaunator-sharp
- Mapbox Delaunator (ISC) — https://github.com/mapbox/delaunator
- NetTopologySuite — https://github.com/NetTopologySuite/NetTopologySuite
- MIConvexHull — https://github.com/DesignEngrLab/MIConvexHull
- Triangle.NET licence discussion — https://github.com/wo80/Triangle.NET/discussions/50
- QuikGraph — https://github.com/KeRNeLith/QuikGraph
- GoRogue — https://github.com/Chris3606/GoRogue
- CommunityToolkit.HighPerformance — https://github.com/CommunityToolkit/dotnet
- SkiaSharp — https://github.com/mono/SkiaSharp
- Six Labors split licence — https://github.com/SixLabors/ImageSharp/blob/main/LICENSE
- xoshiro/xoroshiro reference (Blackman & Vigna) — https://prng.di.unimi.it/
- System.Random docs — https://learn.microsoft.com/dotnet/api/system.random
- Hydraulic erosion (Firespark method, as referenced by SebLague) —
  https://www.firespark.de/resources/downloads/implementation%20of%20a%20methode%20for%20hydraulic%20erosion.pdf
- Droplet erosion model — http://ranmantaru.com/blog/2011/10/08/water-erosion-on-heightmap-terrain/
