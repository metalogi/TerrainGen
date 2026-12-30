# M7 — Content: Plan

`SonomaRevisedPlan.md` §5 lists M7 as scattering, shader parameters, a biome library and forests. Like
M6 it is several pieces of work, so it lands in parts, each its own branch, in this order:

| part | what | why here |
|---|---|---|
| **M7a** | Forest spike, thrown away afterwards | The riskiest question first: do trees stay planted on the drawn ground through LOD swaps, and what do they cost |
| **M7b** | Biome library and cover fields | Decides what grows where. It moves the terrain and its pins, so it goes before anything is tuned to them |
| **M7c** | Ground materials | Textures and detail normals per biome, with rock, beach and snow |
| **M7d** | The scatter system, with rocks | The production form of the spike, proved on the simplest content |
| **M7e** | Near forests | Tiles masked by the density field, with variants, tint and shadows |
| **M7f** | Far forests | The canopy as terrain, and the hand-over to it. The hardest visual problem in M7 |
| **M7g** | Ground cover, collision, finish | Grass, colliders the NavMesh sees, the measuring pass, tuning by eye |

M7c needs only M7b, so it can run beside M7d. M7f needs M7b and M7e.

This document plans M7a in detail and the rest in outline. Each gets its full section when it starts.

**Prerequisite.** Main at 6aca971 or later, which has all of M6. `ocean-c` changes the selector and the
scheduler, as M7d does, so those two must not be open at once.

**Parent.** `Docs/Forest_Outline.md` is the design for the forests, and is not repeated here. "What has
changed since the forest outline", below, says where this plan departs from it.

---

## Decisions

The user took D1 to D4 as defaults on 2026-12-28. The rest are proposed here, and each says when it has
to be settled.

| | decision | choice | settle by |
|---|---|---|---|
| D1 | How many biomes | Up to eight, from four | taken; the set itself in M7b |
| D2 | Tree species | Pines only through M7f. Broadleaf and rainforest trees need generator work and come after | taken |
| D3 | Textures | A CC0 library, not procedural | taken; Poly Haven, in M7c |
| D4 | Scenes | Tune on `EarthStress`, then carry to the other four stress scenes. `SampleScene` keeps its look and its heights | taken |
| D5 | What the vertex carries for biomes | The climate, not the weights (C1) | settled in M7b: 0.14 ms at 4K |
| D6 | Where the forest hands over to the shell | 1.5–2 km | M7f, from M7a's figures |
| D7 | Where rock meshes come from | Four, made by an Editor script (`RockMeshMaker`), so there is no licence to keep and they can be made again | settled in M7d |

## Ground rules

- **Height stays a pure function.** Content reads the terrain and never feeds back into it. Only M7b
  changes heights, through the biomes' amplitudes.
- **`SampleScene`'s heights and look do not change.** It has no biomes and gets no content.
- **Everything placed is a pure function of its own node and the surface.** No tree or rock depends on the
  chunk that carries it, on arrival order or on the camera. Otherwise it would appear and vanish at swaps.
- **The frame path allocates nothing,** counted with `GcAllocations`.
- **The terrain's 2 ms covers the content too.** `TerrainRoot.Update` settles at a median 0.97 ms at
  Earth's ground in IL2CPP. Content gets at most 0.5 ms of what is left, because descents already go over.
- **Generation throughput is the tighter limit.** A chunk near the ground costs about 5 ms of worker time,
  and a fast low flight already outruns the tree. Content may add 10% to that, and must never delay a
  chunk that could be drawn without it.
- **Measured, in a build.** The Editor's figures are for comparing, and an IL2CPP build's are for
  deciding.

## Conventions

### C1 — The vertex carries climate, and the shader classifies it (proposed)

`COLOR` and `TEXCOORD0` carry four biome weights each, for the vertex and its morph target. Eight biomes
would need eight more bytes a vertex. Instead, those same eight bytes carry temperature and moisture at 16
bits each, and the shader does what `Biomes.Classify` does, per fragment.

- **It lifts the cap for good.** The number of biomes no longer touches the vertex.
- **It still morphs.** Temperature and moisture lerp on k as the weights do, and a fully morphed child
  reads its parent's. Between k = 0 and 1 the colours differ slightly from lerped weights, and stay
  continuous.
- **It keeps the layout.** Each value is packed as two UNorm8 bytes, high byte first, as the water's floor
  depth is, so the attribute format and the water vertices do not change.
- **It has a second implementation to hold.** The classification exists in C# for the band amplitudes and
  in HLSL for the shading. A GPU render check holds one to the other, as the atmosphere's does.

The alternative is eight weights, at eight more bytes a vertex on top of C3's four. Decide it by measuring
the fragment cost in M7b.

### C2 — The temperature that shades is the local one

The macro layer's temperature falls with the macro *base* height only, so a mountain kilometres high in the
detail octaves is as warm as the plain beside it. Shading and cover use a local temperature instead: the
macro temperature less `LapseRate` times the height the detail adds.

- **Treelines and snowlines follow from it.** So no separate "alpine" biome is needed: a high mountain is
  cold, and reads as tundra or ice.
- **The amplitudes keep the macro temperature.** They scale the detail, so taking their climate from the
  detail's own height would be circular.
- **The coarse job uses its own coarse height,** which is the parent's, so the morph target holds.

### C3 — One new attribute, for cover

Four UNorm8 bytes: forest density and wetness, each for the vertex and its morph target. The vertex goes
from 80 to 84 bytes, 5% more vertex memory, or roughly 45 MB at the 857 MB measured off Earth's coast.
Canopy height and tint come from climate in the shader rather than from more bytes.

### C4 — Things stand on the drawn ground

A placed thing takes two ground points from the chunk that carries it. One is on the chunk's own
triangles, the other on its parent's, and the shader blends them by the morph factor at the thing's base.
The full-detail height function is wrong here: the drawn chunk leaves out octaves, by up to about 2.5 m at
1.3–2.5 km.

### C5 — Positions may mirror, meshes may not

A cube sphere's (u, v, up) has the opposite handedness to a plane's and a cylinder's
(`SurfaceMath.UvFrameIsRightHanded`). Mapping a tile's (X, Z) straight onto (u, v) therefore mirrors it on
the planets. That is harmless for where trees stand, and turns their meshes inside out. So a tree's *base*
goes through (u, v), and its *mesh* is turned by a proper rotation about the local up.

---

## What has changed since the forest outline

`Docs/Forest_Outline.md` was written on 2026-11-15. Since then:

1. **R1 and R2 are done** in the generator (its Phase 03.1). Every vertex carries its tree's base point,
   cell bit and height, and trunks reach 0.5 m below the ground. Both were checked in Unity.
2. **The frame budget has room.** The outline's first risk was a 5.85 ms frame. It is 0.97 ms, settled.
3. **There is an atmosphere.** Trees must take `SonomaSunLight`, `SonomaAmbient` and
   `SonomaAerialPerspective`. The last marches six steps, so per fragment under a forest's overdraw it
   would be dear. Trees evaluate it per vertex.
4. **Each tree gets its own ground points** instead of a tile pivot and a 2 × 2 footprint matrix. It costs
   about 2 KB a tile rather than 450 B, or 9 MB for the 4,500 tiles within 1.5 km. In return the footprint,
   the curvature and C5's mirroring all disappear as problems.
5. **The mask is not free.** The outline takes each cell's density at full detail. A height sample is about
   3 µs of worker time (3.7 ms over a chunk's 1,225), and the 4,500 tiles hold 287,000 cells. That is
   about 0.9 s of worker time to fill the disc at one sample a cell, and three times that if the slope
   needs three. In a 200 m/s flight it is 70–220 ms a second, 5–15% of what 300 chunks a second cost. So
   masks have to be cached by tile and built in their own jobs, and the slope has to come cheaper than two
   extra samples, or they break the 10% ground rule. The figures are estimates.

---

## M7a — The forest spike

### The questions

1. **Do trees stay planted?** Blended ground is exact at k = 0 and k = 1. Between them it is not, because
   the drawn triangle's three corners each have their own k and the tree has one. How large is the error,
   in metres and in pixels?
2. **Do swaps show?** A fully morphed child draws its parent, so a tree should not move when its carrying
   chunk changes.
3. **What does it cost?** Main thread, workers and GPU, at the ground and in flight.
4. **Does it look right?** The generator's tiles have only been judged on flat ground.

### Scope

**In:** one tile at the full key, every land tile drawn, the five LODs by distance, `EarthStress`'s
terrain.
**Out:** density, variants, rotation, tint, the shell, shadows past the default, and the other topologies.

### Ground rules

- **It is thrown away.** Branch `m7-forest-spike`, never merged. What lands on main is this document's
  amendments, with the figures.
- **No core code changes.** Everything it needs can be read from outside:
  - **The ground** is in each chunk's mesh. The first R² vertices of a Land or Coast chunk are the drawn
    grid, with the up, both elevations, the morph target and the depth in `TEXCOORD1` to `TEXCOORD3`. The
    chunk meshes are never made unreadable, so a job can read them through `Mesh.AcquireReadOnlyMeshData`.
  - **The node** follows from the chunk's `Anchor`, by `SurfaceMath.Locate`, and the depth in the mesh.
  - **The visible set** is `TerrainChunk.AllActive`, compared with last frame's. A pooled chunk can come
    back as another node, so the comparison is on the anchor too.
- **Its files stay in `Assets/ForestSpike/`,** the scene included. `AtmosphereSkyTests` fails on any scene
  in `Assets/Scenes/` that it does not list.

### Steps

1. **The tile and the scene.**
   - Generate key `0xffffffffffffffff` at seed 0 with the default settings, from `G:\GSD\gsd-sandbox`:
     5,840 triangles at LOD0 and 512 at LOD4. Its 4 m cells spread to about 5 m on Earth's 39.7 m nodes,
     because trees are placed singly, so R5 is not needed.
   - Import it as the calibration tile is: Generate Lightmap UVs off, Swap UVs off, no compression.
   - Copy `EarthStress` to `Assets/ForestSpike/ForestSpike.unity`. It can use Earth's own settings assets,
     since the spike changes none.
   - Record a baseline first: frame log and GPU time at the fixed views of step 5, with no trees.

2. **Placement.** A component running after `WorldOriginSystem`'s `LateUpdate`, and one Burst job per
   newly shown chunk.
   - **Which chunks.** Land and Coast, depths 15 to 19. A tile is a depth-18 node. A depth-15 chunk
     carries 64 tiles, a depth-18 chunk one, and a depth-19 chunk the 16 trees in its quadrant of its
     parent's.
   - **Each tree.** Its base point in the tile gives (u, v) in the node, and so a cell and a triangle of
     the chunk's grid. The fine ground is the point on that triangle. The coarse ground is the point on the
     parent's triangle, from the morph targets at the even vertices. Both use the mesh's own diagonal,
     `i00`–`i11`.
   - **The record.** Fine ground and elevation, coarse ground and elevation: 32 bytes, relative to the
     chunk's anchor. A header per tile holds the chunk's slot and the up.
   - **In the sea** (fine height at or below `SeaLevel`) a tree is masked out.
   - The job completes in the frame the chunk is shown, so trees and ground arrive together.

3. **Drawing.** `Graphics.RenderMeshIndirect`, one command per LOD.
   - A Burst job culls the tiles against the frustum each frame and picks each one's LOD at the
     generator's distances (122, 244, 487 and 974 m), with a cut-off at 1.5 km.
   - A table holds one render-space position per chunk slot, rewritten on `WorldOriginSystem.OriginShifted`.
     Nothing else has to change on a rebase.
   - No GameObjects and no `LODGroup`.

4. **The shader.** ForwardLit, ShadowCaster, DepthOnly and DepthNormals, each deforming the same way.
   - A vertex moves by its tree's ground less its tree's base, after C5's rotation.
   - k comes from the tree's fine ground point, elevation and up, flattened by `LodVertical` as
     `SonomaMorphFactor` does it. The indirect draw has no object matrix to rely on, so the spike keeps its
     own copy of that function. M7d has to split a world-space form out of `SonomaCommon.hlsl` instead.
   - Light, ambient and haze from `SonomaSky.hlsl`, with the haze per vertex.
   - The LODs past the first are drawn without shadows, since the shadow distance is 50 m.

5. **Measuring.**
   - **The ground error, exactly.** On the CPU, over at least 200 chunks a depth on real terrain including
     the mountain belts: rebuild each tree's drawn triangle with every corner at its own k, and compare the
     surface under the tree with where the shader puts it. Sweep the camera distance over the whole morph
     window. Report the median, the 99th percentile and the worst, in metres and in pixels at 1080p.
   - **Swaps.** Over a scripted flight, each tree's drawn base just before and after its carrying chunk
     changes.
   - **The mutation.** The same measurement with k forced to 0 must fail. Otherwise the measurement is not
     seeing the morph.
   - **Cost.** An IL2CPP development build, in the frame log's format, at three fixed views over
     fully forested land: standing on the ground, 60 m up, and 500 m up. Then a flight at 200 m/s, 50 m up.
     Report main-thread milliseconds, placement worker time per chunk, and GPU time at 1080p and 4K, with
     the forest and without.

6. **Looking.** The user judges it by eye: trees on steep slopes, along a coast, through swaps while flying
   slowly, and frozen mid-morph with F5. Then write the amendments and choose.

### What decides it

Proposed thresholds, to be confirmed before step 5 so that they are not chosen to fit the results:

| question | passes if |
|---|---|
| Ground at k = 0 and k = 1 | within 1 cm |
| Ground between | under a pixel at the 99th percentile, and never over the 0.5 m trunk sink inside 487 m, where trunks are drawn |
| Swaps | no tree moves more than a pixel |
| Main thread | 0.5 ms or less, settled, all of it included |
| Placement | 0.5 ms or less of worker time a chunk, 10% of what a chunk costs |
| GPU | 3 ms or less at 1080p on the RTX 3060 Ti, at the worst of the three views |

**If the ground error fails,** the next thing to try is evaluating k at the triangle's three corners, which
makes it exact for three times the ground data. **If the main thread fails,** move culling to the GPU.
**If the GPU fails,** bring the cut-off in, then cut overdraw. If trees still cannot be afforded to about a
kilometre, stop and rethink M7e and M7f before M7b is tuned for them.

### Definition of done

- The six questions in the table have figures, recorded here as amendments.
- The user has seen it and said whether it looks right.
- D6 has a first figure, and M7d knows whether placement can read the chunk's mesh or has to run beside
  `ChunkMeshJob`.
- The branch is left unmerged, and named here.

### Amendments from building it

Built and measured on 2026-12-28, on branch `m7-forest-spike`, in `Assets/ForestSpike/`. An IL2CPP
development build of `EarthStress`'s terrain, Direct3D 11, RTX 3060 Ti, i5-6600K. The player drives itself
over two sunlit sites, the roughest and the median of 288 by relief: 411 m and 165 m within 1.1 km. The
EditMode suite was not run, since no core file changed.

1. **The answers.** The ground, placement and the GPU pass. The main thread fails, for a reason M7d
   removes. Swaps pass in slow flight and fail in fast flight, where chunks arrive late.

   | question | limit | measured | |
   |---|---|---|---|
   | Ground at k = 0 and k = 1 | 1 cm | 0.14 mm at worst | passes |
   | Ground between, p99 | 1 pixel | 0.08; worst 0.24 | passes |
   | Ground between, inside 487 m | 0.5 m | 0.063 m at worst | passes |
   | Swaps, flying at 20 m/s | 1 pixel | under 0.005 at worst, over 306,000 trees | passes |
   | Swaps, flying at 200 m/s | 1 pixel | 1.4% and 0.2% of trees over it at the rough site in two runs, worst 3.7 | **fails** |
   | Main thread, settled | 0.5 ms | 0.67–0.80 ms | **fails** |
   | Placement | 0.5 ms a chunk | 0.015–0.019 ms | passes |
   | GPU at 1080p, worst view | 3 ms | +1.2 ms | passes |

2. **The mutation fails the 1 cm limit and only that one.** With k forced to 0, trees at k = 1 stand a
   median 0.09 m and at worst 0.98 m off the ground. Between, though, the mutation's p99 is 0.30 pixels and
   its worst inside 487 m is 0.28 m, both inside their limits. So on Earth those two limits alone would have
   passed trees that ignored the morph altogether, and it is the exact ends that show the blend is right.
   The blend costs 16 bytes a tree and a lerp, so M7d keeps it.

3. **One k per tree is enough.** Taking it from the triangle's three corners, the fallback, changed
   nothing to two decimals of a pixel.

4. **The fast-flight pops look like the ground's, not the trees'.** On the frames sampled in the same
   flights every tree was within 0.24 pixels of the ground it stood on, so tree and ground jump together.
   The likely cause is chunks arriving after their parent should have handed over, since generation is
   already known to be behind there. The bare terrain's own pops were not measured. At the rough site 242
   and 407 trees also came or went in a swap, in the two runs.

5. **The main thread's time is in finding out what changed.** 0.49–0.61 ms of it is `Track`, which walks
   all 4,800 visible chunks every frame because the spike may only watch from outside. Culling 24,000 tiles
   takes 0.16 ms and drawing 0.03. The plan's fallback, culling on the GPU, would not help. **M7d should
   have the selector hand over the chunks it showed and hid.** What is left would then be about 0.2 ms, which
   is a subtraction and not a measurement.

6. **Flying at 200 m/s, 50 m up,** the forest took the frame rate from 97 to 89 and chunk uploads from 290
   to 274 a second. The slowest hundredth of the forest's frames average about 12 ms, mostly in `Track`.
   The selector shows 10 ms outliers in the same flights with the forest off, so the likely cause is job
   workers taking the main thread's core on this four-core CPU. Not proved.

7. **GPU time, net.** The forest hides terrain, whose haze is worked out per fragment where the trees' is
   per vertex, so nearby trees save more than they cost. The clock held near 1,900 MHz at 1080p.

   | view | tiles by LOD | triangles | 1080p off → on | 4K off → on |
   |---|---|---|---|---|
   | rough, standing | 61/93/137/508/903 | 1.97 M | 3.40 → 4.57 ms | 8.98 → 9.97 ms |
   | rough, 60 m | 43/94/135/502/885 | 1.85 M | 3.92 → 4.40 | 9.58 → 8.67 |
   | rough, 500 m | 0/0/0/497/1019 | 1.03 M | 3.84 → 4.02 | 8.77 → 8.43 |
   | gentle, standing | 60/86/129/498/883 | 1.90 M | 3.40 → 4.31 | 8.47 → 9.13 |
   | gentle, 60 m | 44/87/134/490/886 | 1.81 M | 3.78 → 4.63 | 8.76 → 8.81 |
   | gentle, 500 m | 0/0/0/370/985 | 0.88 M | 3.54 → 3.81 | 7.84 → 7.92 |

   The forest's shadows, inside the 50 m shadow distance, cost up to 0.3 ms at 1080p.

8. **D6, a first figure: 1.5 km is affordable, and 2 km looks it.** Standing at the rough site at 1080p,
   the frame is 3.33 ms with the cut-off at 487 m, 4.00 at 974 m and 4.57 at 1.5 km. By area, 2 km would
   add about 0.8 ms more, about 2 ms net; that step is an extrapolation. The hard edge at 1.5 km is plain
   from 500 m up, as expected before M7f.

9. **Placement can read the chunk's mesh.** `Mesh.AcquireReadOnlyMeshData` works in a player on every shown
   chunk. In M7d the job should still run beside `ChunkMeshJob`, from the same samples, so that the main
   thread never waits for it in the frame a chunk is shown.

10. **Memory.** 24,000 tiles are resident, five times the 4,500 within 1.5 km, because every chunk from
    depth 15 down is planted however far away it is. At 2 KB each that is 49 MB. M7d should plant by
    distance as well as depth.

11. **For M7e: the grid shows.** Looking along a tile axis from 60 m or 500 m up, trees line up in rows,
    because each is kept inside its own cell. It needs more jitter, turned tiles or gaps from the density.

12. **Not covered.** The ground and swap figures repeat the shader's arithmetic on the CPU; the shader
    itself was checked only by eye, through pictures and an overlay of k. Only the cube sphere was run, so
    C5's other handedness, on a ring, is untested.

13. **The user's judgement by eye: mostly fine, but the edge at 1.5 km cannot stay.** The forest popped in
    there against ground of another colour. Three smaller things can wait for M7e: LOD transitions show,
    tree shadows appear only close up, and tile boundaries show as a grid.

14. **The edge, tried in the spike: M7f's colour has to land with the first forests, not after them.** The
    ground now turns to the canopy's colour from 1,000 to 1,250 m, and the trees shrink away from 1,200 to
    1,500 m, each over a fifth of that band at a distance set by its cell. In stills the stepped line of
    tiles is gone. What is left is texture: grainy trees against smooth ground, and a fringe of single
    trees. The shell's height and some noise in the colour are the next levers. Whether it reads as a pop
    in motion is for the user to judge.

    - **One flat colour is not enough.** The canopy is lit as cones: eight bearings of one side slope, each
      weighed by how far it faces the viewer. The share of ground hidden comes from the crowns' area
      towards the viewer.
    - **Trees one to a cell overlap less than trees at random.** `1 - exp(-a)` left too much ground
      showing. `a (1 + a^p)^(-1/p)` with p = 4 fits better. This is the mean colour's distance from the
      drawn trees', in display levels of 255, over eight bearings from 500 m up:

      | view | site | bare ground | random | p = 3 | p = 4 | p = 6 |
      |---|---|---|---|---|---|---|
      | 35 degrees down | rough | 84.7 | 27.1 | 5.9 | 5.7 | 13.2 |
      | 35 degrees down | gentle | 47.3 | 11.6 | 0.9 | 3.7 | 7.5 |
      | 60 degrees down | rough | 73.9 | 33.4 | 16.7 | 11.6 | 6.4 |
      | 60 degrees down | gentle | 41.4 | 14.6 | 5.2 | 2.7 | 0.9 |

      No single p fits both angles. Views 20 degrees down were run too and do not count, because bare
      ground past 1.5 km was in the frame. That is about the angle the edge is seen at from 500 m, so
      there the match was checked only by eye. R4's curves should replace the fit.
    - **Cost:** between nothing and 0.3 ms of GPU at 1080p, over eight views, which is near the noise.
      Another copy of the player was open during that run, so its absolute times are not comparable with
      the earlier ones.
    - **The spike's forest is everywhere,** at one density. With a real density the tint follows the
      field, and is zero by the shore.

15. **The user's look at the new edge: "a lot better", best at a shallow angle towards the horizon.** It is
    still somewhat noticeable coming in steeply or straight down. The far colour has to be the average of
    what is drawn under it, and from above it is not yet. Two causes, for M7e:

    - **The fit hides too little ground from above.** At p = 4 the far ground is lighter than the trees at
      60 degrees down on both sites, by 11.6 levels on the rough one and 2.7 on the gentle one. A higher p
      closes most of it there (3.0 at p = 10 on the rough one) and spoils the 35 degree view. So the
      overlap has to depend on the angle, which R4's curves would give. Straight down was not measured.
    - **Tundra shows it most.** The rough site is tundra, whose pale ground makes any error in cover plain.
      The user suggests tree sets by biome, with snow on the tundra's trees. That lowers the contrast; it
      does not correct the cover. The far colour must take each biome's trees, snow included, from the
      same function as the trees themselves.

**Still owed:** a look at a coast, and at the trees with the F5 freeze.
`Builds/ForestSpike2/ForestSpike.exe` opens 60 m over the rough site with the usual fly camera, and F6
switches the hand-over off and on.

---

## M7b — Biome library and cover fields

Branch `m7-biomes`. Written in full on 2026-12-28, before building it, and built the same day; the
amendments at the end record where building it differed.

### What lands

1. **Up to eight biomes.** `Biomes.Classify` returns a `BiomeWeights`, two `float4`, and the tables in
   `MacroParams` become `float4x2`. With four biomes or fewer it is the old classifier to the bit.
2. **C1, C2 and C3:** climate in the vertex, the local temperature, and the cover attribute.
3. **`CoverFields`,** pure and without `UnityEngine`: forest, rock and grass density at a surface point.
4. **One route for all of it.** `SurfaceSite.At` gives a point's height, slope, local climate, weights and
   cover. Both sample jobs call it, and so do the exporter and the fly camera's readout, so what is tuned
   in an image is what is drawn.
5. **Exporter images:** the biomes as shaded, one image per cover field, and a close-up.

### The biomes

Shared by all five stress scenes. Every amplitude is at most 1, and the largest on each band is what it was
with four biomes, 1 / 0.9 / 0.9, so the detail's relief factors, measured at 1 / 3 / 1, still hold.

| biome | °C | moisture | low / mid / high | forest / grass / rock |
|---|---|---|---|---|
| Ice | −22 | 0.5 | 1 / 0.9 / 0.6 | 0 / 0 / 0.2 |
| Tundra | −7 | 0.5 | 1 / 0.9 / 0.9 | 0 / 0.4 / 0.4 |
| Boreal | 4 | 0.65 | 0.9 / 0.8 / 0.8 | 0.85 / 0.3 / 0.2 |
| Temperate forest | 13 | 0.7 | 0.8 / 0.7 / 0.7 | 0.8 / 0.5 / 0.1 |
| Grassland | 13 | 0.3 | 0.7 / 0.6 / 0.7 | 0.08 / 0.95 / 0.08 |
| Savanna | 25 | 0.45 | 0.7 / 0.5 / 0.7 | 0.18 / 0.8 / 0.15 |
| Desert | 28 | 0.1 | 0.6 / 0.4 / 0.8 | 0 / 0.05 / 0.45 |
| Rainforest | 26 | 0.9 | 0.8 / 0.8 / 0.6 | 0.98 / 0.3 / 0.05 |

Alpine is left out because C2 gives it. Tundra's colour goes from near-white to brown, now that ice carries
the snow. That was part of what made the spike's forest edge show.

### C1 to C3 in detail

- **C1.** `COLOR` and `TEXCOORD0` hold temperature then moisture, each 16 bits, high byte first.
  Temperature runs from −96 to 64 °C, in steps of 0.0024. The shader's half is a new include,
  `SonomaBiomes.hlsl`, which the trees will use too. Its tables are globals.
- **C2.** The local temperature is `T + LapseRate × (max(b, 0) − max(h, 0))`. `h` is the height the job
  draws, and `b` the base height the generator cooled by, which is the stored one less erosion's
  correction D. The drainage read already fetches D beside the wetness.
- **C3.** `TEXCOORD4`, UNorm8 × 4: forest and wetness, then the two again for the morph target. 0 in the
  water and in `SampleScene`.

### The cover fields

Each biome's forest, grass and rock densities are blended by the *local* climate's weights, then shaped:

- **Forest** goes to exactly 0 across a treeline in local temperature, up a slope ramp, and down a ramp of
  height above the sea. Wet ground multiplies it, so it never puts trees where there were none. A
  zero-mean clearing noise then breaks it up, scaled by `4 f (1 − f)`, so solid forest and bare ground stay
  as they are, and a coarse vertex that leaves the noise out reads about the mean.
- **Rock** rises to 1 with slope. **Grass** falls with slope, and under forest.
- **Slope** is the tangent slope of the detail octaves down to `SlopeWavelength`, 150 m, from the
  derivatives the gully term already sums. So it is the same at every depth that carries those octaves, on
  Earth 12 and deeper, and costs those depths little. It leaves out the macro base height, whose
  derivatives disagree across root quads.
- **The band limit** is the height's own `maxOctave`, for the slope and the clearings both.

The settings are one `CoverSettings` asset on `MacroLayerSettings`, shared like the biomes. None means no
cover.

### Ground rules for this part

- Only the biomes' amplitudes change heights. Cover on or off gives the same heights, to the bit.
- `SampleScene`'s heights are what they were, and its climate and cover bytes are all zero.
- Only `+ − × ÷ sqrt` in the jobs, in double and narrowed once, as `Biomes` does.

### Steps

1. The classifier, the tables and the vertex. The suite green at the old four biomes, so heights are shown
   not to have moved.
2. The slope, `CoverFields` and `SurfaceSite`, with their tests.
3. The shader, and a GPU render check of its classifier. Measure the fragment cost against blending eight
   given weights, which settles D5.
4. The exporter. Then the eight biomes: centres and climate settled on the images first, Earth then the
   others.
5. Re-measure and re-pin: the four continent scenes with Measure Open Scene's tools, the terrarium with the
   explicit ones.
6. The job's cost before and after, against the 10% ground rule.

### Done when

The biome images show eight sensible climates on `EarthStress`, forests stop at treelines and the sea, all
pins are re-measured, the C# and HLSL classifications agree, and the suite is green.

### Amendments from building it (2026-12-28)

1. **The biomes needed one change to the table: tundra's moisture, 0.4 to 0.5.** Two cold biomes at
   different moistures made deep cold at moisture 0 read as tundra before ice. No world's temperatures or
   lapse rate moved. I had expected tundra to swamp Earth, whose land averaged about −3 °C on the maps.
   At the ground's own temperature it averages 2.1 °C, because the maps cool by the base height and the
   drawn ground is often lower.

   Shares of the land, from the exporter's log:

   | | Ice | Tundra | Boreal | Temperate | Grass | Savanna | Desert | Rainforest | mean °C | forest / rock / grass |
   |---|---|---|---|---|---|---|---|---|---|---|
   | `EarthStress` | 15 | 19 | 15 | 14 | 21 | 6 | 4 | 6 | 2.1 | 31 / 20 / 35 |
   | `SmallPlanetStress` | 8 | 13 | 9 | 16 | 25 | 10 | 8 | 12 | 9.3 | 35 / 19 / 39 |
   | `RingworldStress` | 3 | 16 | 17 | 9 | 48 | 3 | 3 | 1 | 5.9 | 28 / 18 / 52 |
   | `NarrowRingStress` | 1 | 3 | 13 | 41 | 30 | 3 | 2 | 6 | 11.5 | 54 / 13 / 40 |
   | `TerrariumStress` | 0 | 0 | 2 | 37 | 31 | 8 | 8 | 13 | 17.0 | 47 / 12 / 39 |

2. **Clearings are 2,500 m and three octaves, not 800 m and two.** At 800 m they were an even speckle over
   the whole close-up. From 2,500 m down they read as stands, glades and a broken treeline.
3. **The close-up picks mountains.** The first one landed on a plateau, where nothing but clearings showed.
   It now prefers relief as well as the treeline: 20 km across, 2 km in the terrarium.
4. **The slope is exact without gullies and near with them.** The gully term's own slope leaves out how its
   damping and stripes vary, by design, so the cover's does too. Against central differences the error is
   1e-5 at worst without gullies. With them it averages 0 to 16% over the three test worlds, worst on a
   cylinder far steeper than any scene.
5. **D5 is settled: the climate stays in the vertex.** Classifying eight biomes per fragment costs 0.25 ms
   over a full 4K screen, against 0.12 for blending eight weights it is handed, so 0.14 ms (RTX 3060 Ti,
   Editor, `BiomeShaderTests.TheClassifierIsCheap`). The shader's weights are within 1e-6 of the C#'s.
6. **The job cost is 4.0%, under the 10% limit.** 4.22 ms a chunk's sampling against 4.06 at four biomes and
   no cover. The biomes are 0.3% of it and the cover the rest (`CoverJobTests.WhatTheCoverCosts`, 60 nodes at
   Earth's last six depths, on one worker, the best of 12 rounds). The four-biome figure runs this branch's
   code, not `main`'s.
7. **The pins, all re-measured.**

   | | macro relief factor | combined relief | largest base height, m | skirt share |
   |---|---|---|---|---|
   | `EarthStress` | 96 → 107 | 1.124 → 0.873 | 7,042.7, unchanged | 0.591 |
   | `SmallPlanetStress` | 109 → 107 | 1.004 → 0.965 | 3,695.1, unchanged | 0.608 |
   | `RingworldStress` | 79 → 86 | 0.620 → 0.702 | 4,783.3 → 4,776.3 | 0.779 |
   | `NarrowRingStress` | 82 → 80 | 0.805 → 0.762 | 3,250.1 → 3,094.5 | 0.989 |
   | `TerrariumStress` | 104 → 69 | 1.542 → 1.551 | 217.5, unchanged | 0.575 |

   Part of Earth's fall is not this branch's: its combined relief was pinned before M5c-2's gullies, which
   lowered it. The working sets are what they were on the four continent scenes and 3,792 in the terrarium,
   all inside their budgets.
8. **The narrow ring's `SkirtFraction` goes from 1.4 to 1.5,** by the rule of half again over its worst edge.
9. **The terrarium has no relief to spare.** It clears its LOD allowance by 1.25 times, which is what is
   asked. Any more relief there, from a biome or from erosion, needs `LodVerticalScale` or `SplitFactor`
   first.
10. **The re-measuring took 34 minutes,** 20,000 nodes a depth over five worlds, one after another on four
    cores. Settle the numbers on the images first, as the risk table says, and run it once.
11. **The greens were too saturated, and the terrarium showed it.** The user saw it close up there. In linear
   light temperate forest's green was 3 times its red and 6 times its blue. Earth's blue haze hides that; the
   terrarium's near-grey air and overhead light do not. Tried on the user's own view, temperate forest went to
   (0.27, 0.36, 0.20), grassland to (0.43, 0.48, 0.28), boreal to (0.21, 0.28, 0.19) and rainforest to
   (0.16, 0.29, 0.15), in every world, since the biomes are shared. A step further read as olive. Colour alone,
   so no height or pin moves.
12. **The cover does not see the walls of eroded channels** (review, 2026-12-29). Its slope leaves out the
   macro base height, which carries erosion's cuts. Over 20,000 random points a scene, on land more than 12 m
   above the sea, against the slope of the same octaves with the base height in, by differences over 30 m:

   | | land at 0.8 or steeper | steepest the cover reads | of that land, forest over 0.25 | the base height's own slope, p99 / max |
   |---|---|---|---|---|
   | `EarthStress` | 0 | 0.71 | none | 0.03 / 0.08 |
   | `SmallPlanetStress` | 0.02% | 0.76 | none | 0.06 / 0.11 |
   | `RingworldStress` | 0 | 0.69 | none | 0.15 / 0.35 |
   | `NarrowRingStress` | 0.02%, two points | 0.70 | both | 0.23 / 1.06 |
   | `TerrariumStress` | 0.86% | 0.50 | 85% | 0.74 / 1.51 |

   Nothing is planted yet, so nothing shows. M7d settled it: the slope now has the base height in (M7d,
   amendment 1).

---

## M7c — Ground materials

**What lands**

1. **The triplanar precision fix,** deferred since M4 (C4 there). At Earth's radius the coordinates are
   quantised to 0.5 m. Push the origin reduced modulo a power of two metres, in double. Every texture
   period must then divide it, so periods are powers of two metres. Today's 0.05 scale, a 20 m period, does
   not qualify.
2. **Textures on `BiomeDefinition`:** albedo, normal and roughness as slices of a texture array, with their
   period and strength. This is the plan's "shader parameter generation": a biome asset holds everything
   that draws it.
3. **Materials that are not biomes:** rock by slope, beach by height above the sea, snow by local
   temperature, and darker ground where it is wet.
4. **Detail normals,** the cheapest close-up detail there is, since the LOD budget never sees them.

**What to watch**

- **The orbit view must not change.** Textures fade with distance to their mean, and the mean has to be the
  biome's colour. A test can hold that from the texture itself.
- **Samples.** Eight biomes, three axes and three maps would be 72 samples. Take the two or three heaviest
  biomes, and the heaviest axes.
- **Repetition** shows from a few hundred metres up. Blend two periods of the same texture.
- **Licences.** Record each texture's source and licence beside it.

**Done when** the ground reads as grass, sand, rock and snow from standing height, the orbit view matches
today's, no texture jumps on a rebase, and the GPU cost is recorded against today's.

Built on branch `m7-ground-materials`, off main at dcb46e2.

### How it works

- **A texture varies the ground and never colours it.** The packer divides each albedo by its own mean, so
  the shader multiplies it by the biome's colour and the result averages to that colour. What the fragment
  gets is `flat + drawn − mean`, which is the flat colour exactly once the textures have faded.
- **Five materials,** each a `GroundMaterial` asset with two 1K BC7 textures:

  | material | Poly Haven | period | drawn on |
  |---|---|---|---|
  | Grass | Leafy Grass | 2 m | grassland, savanna, boreal, temperate forest, rainforest |
  | Gravel | Rocky Trail | 2 m | tundra |
  | Sand | Gravelly Sand | 2 m | desert, beaches |
  | Rock | Rock Face 03 | 4 m | slopes past the cliff threshold |
  | Snow | Snow 02 | 2 m | ice, which the local temperature places |

  `Assets/Settings/Ground.asset` (`GroundSettings`) names the rock and the beach and holds the fades, and
  every stress scene's macro asset names it. Without it a scene draws flat colours.
- **Per fragment:** the two heaviest materials, less the third's weight so nothing jumps where the order
  changes; the two axes the surface faces most; the higher texture showing through where two meet.
- **Two scales.** The near texture fades from 60 to 300 m. The same one sixteen times as large, blurred to
  patches, fades from 1 to 5 km.
- **The origin.** `WorldOriginSystem.TextureOrigin` is the origin modulo 1,024 m, in double. Periods snap to
  powers of two up to 64 m, so the enlarged copy's period divides it too.
- **The beach** is sand up to 2 m above the sea, gone by 6 m, and none below −8 °C.

### Amendments from building M7c

1. **With the textures off the new shader is the old one,** within one level in 255, in all five scenes: the
   old shader was drawn beside it in the same frame. From 3,000 km up over `EarthStress`, textures on and off
   differ in 0.03% of the pixels, along the coasts, where the beach is.
2. **The rebase holds.** Over 2,000 random origins at Earth's radius the coordinate moves by at most 0.29 mm;
   from the float origin it is up to half a metre. On screen, a view from two origins differs by 0.2 levels
   on average.
3. **The cost is 1.4 ms at 4K,** and 1.7 to 2.0 on rock and tundra, which break their tiling (RTX 3060 Ti,
   Editor). About a quarter of that at 1080p. Measured at 8K and divided by four, because at 4K the Editor's
   frame is bound by the CPU and hides part of it.
4. **The slate was dropped.** Forest Ground 04 was downloaded for the forest floor and turned out to be chips
   of slate, which read as green rock under a forest's colour. Leafy Grass has twigs and litter in it and
   does better. M7e can revisit it, once there are trees over it.
5. **Snow 02's normals lean by nine degrees,** which would light every snowfield as if it were tilted. The
   packer takes out each texture's mean slope.
6. **The enlarged copy drew leaves two metres long.** Its footprint is now at least a 64th of the texture.
7. **Rock repeated in rows,** its cracks lining up every 4 m on the terrarium's slopes. `BreakTiling` draws
   the near texture at two offsets that wander with the enlarged copy. A trace is left on the steepest rock.
8. **A trap in driving the terrain from a script in edit mode:** `TerrainChunk.Awake` does not run there, so
   chunks are not registered and a rebase leaves them behind. They showed as arcs of ground across the sky.
   Add them to `TerrainChunk.AllChunks` first, as the tests do. Play mode is not affected.
9. **The shine coloured the ground (review).** URP's whole specular term was added close up and nothing
   further off. A fully rough surface has some too, an even veil, and on dark ground it is a large share of
   the colour. The shine is now the specular less that part. What it adds to dry ground's direct light,
   computed from the packed roughness and normals, the eye near level:

   | | before, red / green | now |
   |---|---|---|
   | rainforest, sun 40° up, across the light | 55 / 18% | 5 / 2% |
   | rainforest, noon | 62 / 20% | 11 / 3% |
   | rainforest, towards a sun 40° up | 263 / 85% | 93 / 30% |
   | grassland, across the light | 8 / 6% | 1 / 1% |
   | tundra, across the light | 6 / 6% | 1 / 1% |

   Towards the sun a glint is left, as smooth ground should have; whether the rainforest's is too strong is
   for the eye. `GroundTextureTests.DryGroundKeepsItsColourInTheLight` holds the first row, on the GPU.
10. **Wet ground is let off the colour rule,** by design: up to 25% darker, fading out by 5 km. Over 20,000
    or more random points a scene that is 2–3% on average over the land, and over 5% on 11–22% of it.
11. **Beaches and the cover fields overlap in the terrarium.** Beach covers 0.03–0.11% of the land on the
    planets and rings and 4.2% in the terrarium, where 0.4% of the land is beach that the cover still gives
    some forest, 2 to 6 m above the sea. M7e, which plants the trees, should keep them off it.
12. **The packer takes Poly Haven's file names as downloaded (review).** It wanted them renamed, and found
    nothing otherwise. It also reads the images before it makes anything, so a missing one leaves no empty
    material behind.

## M7d — The scatter system, with rocks

**What lands**

1. **A payload on the chunk.** Placed instances belong to a chunk as the water does, so they inherit
   selection, residency, eviction, culling and the origin. M7a decides where placement runs.
2. **The layer.** A scatter layer is an asset: meshes and LOD distances, a cover field, a size range, how it
   sits on the slope, and the depth its cells live at. Large boulders live at a coarser depth than small
   stones, so each size appears where it is big enough to see.
3. **Placement** from a hash of the cell's `NodeId`, never of the chunk's.
4. **One instance buffer** with a slot allocator, one culling job for all layers, and indirect draws.
5. **Overlay lines:** instances resident and drawn, placement time, buffer use.

**What to watch**

- **The morph factor has one home.** Split `SonomaMorphFactor` so chunks and instances share it.
  `GeomorphTests.ShaderMorphsInEveryPass` reads that function's body and changes with it.
- **Latency.** A chunk must be able to appear before its small stones do.
- **Channel walls.** The cover's slope leaves out the macro base height (M7b, amendment 12), so in the
  terrarium rocks would miss the channel walls and trees would stand on them. Settle it before planting.
  Adding the base height's own slope is the obvious way: it disagrees slightly across root quads, which
  cover, unlike height, can bear, but two chunks would then no longer agree on it exactly there.
- **Every topology.** The spike ran on a sphere, and this has to hold on the cylinders too, C5 included.

**Done when** rocks lie on all five stress scenes, a test holds placement identical whichever chunk carries
it, a warm frame allocates nothing, and the costs are inside the ground rules' budget.

Built on branch `m7-scatter`, off main at 38f9208.

### How it works

- **A layer** (`ScatterLayerSettings`) names its meshes and levels, a cover field, a density, sizes, the
  slopes it lies on, how it clusters and how far off it is drawn. Three are shipped, in
  `Assets/Settings/Scatter`, shared by the five scenes and the sandbox through `Scatter.asset`:

  (Amendment 16 has the densities now, and the rules that put them in clumps.)

  | layer | size | a square metre, at most | cell | drawn to |
  |---|---|---|---|---|
  | Stones | 0.15–0.6 m | 0.2 | 1.5 m | 150 m |
  | Rocks | 0.6–2 m | 0.015 | 6 m | 600 m |
  | Boulders | 2–8 m | 0.0003 | 40 m | 2,400 m |

  All three follow the rock cover. A smaller one of a layer goes sooner, by its size.
- **A cell holds one candidate,** hashed from the cell's own `NodeId` at the layer's depth: a threshold, a
  place, a size, a turn and a mesh. It is there if the threshold is under the chance, which is the density
  times the cover, the slope's fade and the cluster noise. The cover is read on a lattice fixed for the
  world and not at the chunk's vertices, so every chunk that covers the cell decides the same.
- **It stands on the ground that is drawn.** The job finds its point on the chunk's triangles and on the
  parent's, and the shader blends the two by the ground's own morph factor, taken at the thing's base.
  `SonomaMorphFactorAt` is that function, split out of `SonomaMorphFactor`.
- **The job runs after the chunk's upload,** from the samples the chunk was built of, and lands when it is
  done. The chunk does not wait for it.
- **A slot a chunk.** `IChunkContent` tells the scatter when a chunk is uploaded, shown, hidden and
  released, so it has no selection, eviction or origin of its own.
- **Drawing.** One Burst pass picks what is drawn, with each thing's level and how far it has shrunk at the
  end of its range. Two indirect calls over one mesh draw it: what is near enough to cast shadows, then the
  rest.
- **The colour** is the ground's under it: the biomes' colour by the climate, or the cliff's where the ground
  is drawn as cliff, blended with a rock colour. So rocks sit in every biome without a material each.

### Amendments from building M7d

1. **The cover sees the channel walls.** Its slope now adds the macro base height's own derivative
   (`MacroSampler.ReadBaseGradient`). Over 60,000 random points a scene, against differences of the height
   over 80 m:

   | | land at 0.8 or steeper | of it, the cover reads 0.6 or more on | forest over 0.25 on |
   |---|---|---|---|
   | `TerrariumStress` | 0.40% | 100% | 1% (85% before) |
   | the other four | 0.01–0.03% | 100% | none |

   The sampling differs from M7b's table (80 m against 30, and other points), so the shares of steep land do
   not compare. It moves no height. Across Earth's cube edges the slope disagrees by 6e-4 at most, and the
   cover by nothing measurable.
2. **A child and its parent carry the same things,** each once, on eroded ground of Earth, the wide ring and
   the terrarium, for cells from an eighth of the chunk to twice it. Fully morphed they stand within 0.42 mm
   of each other, which is the floats' rounding from each chunk's own anchor.
3. **A level up is four times the ground.** On the narrow ring, stones drawn to 150 m needed the 46 m chunks
   for the last 13 m alone. With item 4's rounding on top the buffer filled, and 366 chunks came up bare. A
   layer now stops at the split distance of the depth it would have needed, if that is at least 70% of its
   range.
4. **The buffer's ranges give their tails back.** A plain buddy allocator rounds up to a power of two, which
   wasted about 30%.
5. **The culling is where the main thread's time goes.** A chunk's things are sorted, furthest seen first, so
   the pass stops at the first that is out of range. Before that, one boulder made it walk all of a chunk's
   stones, and the narrow ring's settled median was 0.44 ms.
6. **The cost, in an IL2CPP development build** (1080p, RTX 3060 Ti, four hardware threads, each figure from
   the second of two alternating runs with and without the scatter, at the rockiest of 6,000 random points):

   | | `EarthStress` | `NarrowRingStress` | `TerrariumStress` |
   |---|---|---|---|
   | main thread, parked, median / p99 | 0.23 / 0.33 ms | 0.27 / 0.35 | 0.16 / 0.23 |
   | main thread, 200 m/s at 50 m, median / p99 | 0.18 / 1.8 ms | 0.19 / 1.9 | 0.12 / 0.55 |
   | whole main thread, parked, with / without | 5.0 / 4.7 ms | 3.0 / 2.7 | 2.4 / 2.3 |
   | GPU, parked, with / without | 4.6 / 4.1 ms | 4.3 / 3.7 | 3.8 / 3.1 |
   | placing, a chunk that carries any | 0.09–0.11 ms | 0.23 | 0.07 |
   | chunks a second at 200 m/s, with / without | 330–341 / 352 | 364–368 / 391–397 | 548–552 / 559 |
   | things resident / drawn, parked | 89,662 / 4,563 | 206,243 / 6,672 | 32,060 / 2,971 |

   - **Inside the budget settled and in the middle of a flight,** 0.5 ms on the main thread and 10% of a
     chunk's 5 ms. Throughput falls by 2–7%.
   - **Not at the flight's p99.** Those frames are single culling passes of 2 to 8 ms that do in the median
     0.15. With generation on three of the four threads the likely cause is Windows taking the main thread
     away: the terrain's own p99 is 3 to 6 ms in the same flights, rocks or none. Not proved.
   - The small planet and the wide ring were measured in the Editor alone: 0.39 and 0.48 ms a frame before
     item 5, against Earth's 0.41 and the narrow ring's 0.87 there. At 8K in the Editor the rocks cost the GPU
     nothing measurable in any scene, because they hide ground that costs as much to shade.
7. **The buffer** holds 262,144 things, about 24 MB. The narrow ring's rockiest point takes 209,196 of it, 80%,
   the others at most half. A chunk with no room comes up bare and a warning names `Capacity`.
8. **Of the chunks placed at 200 m/s, 15–20% are shown before their rocks,** 4% in the terrarium. The camera
   flew 50 m up, so none was nearer than that. Whether that is seen is for a play session.
9. **A rebase moves nothing:** the same view from two origins differs by 0.03 to 0.11 levels in 255 on average.
10. **Unity renames an asset's main mesh to its file's name.** `RockMeshMaker` looked for the old name on its
    second run, made the asset again, and broke the layers' references. It now writes in place.
11. **Left for later.** Rocks have no colliders (M7g), take no part in the NavMesh, and carry no texture of
    their own.
12. **Rocks settle into the ground with distance.** In the first play session they stood out from afar as
    near-black dots: a rock facing away from the sun is dark however far off it is, and the ground round it is
    not. Its albedo, facing and baked shade now go over to the ground's under it, from a tenth of the distance
    where it vanishes (`_SettleStart` on `Scatter.mat`) to all of it (`_SettleEnd`). So a rock is gone in
    colour before it is gone in size. Rocks also take the beach's colour on a beach, which they did not.

    | mean difference from the same view with no rocks, of 255 | before | after |
    |---|---|---|
    | Earth's grassland, 55 m up | 0.09 | 0.05 |
    | Earth's desert, 30 m up | 1.14 | 0.69 |
13. **The ground has large soft bumps in its light.** Past the ground textures' 300 m the ground was lit by its
    mesh normals alone and read as one even sheet. `SonomaBumps` turns the light by the slope of a noise with
    bumps of about 17, 34 and 68 m (`BumpSize`, `BumpStrength` on `Ground.asset`). It moves nothing and
    colours nothing. It fades with the wide variation, so past 5 km, and from orbit, the ground is what it was
    to the bit, and a beach has none.
    - **Baked, not computed.** Three octaves of noise a pixel cost 4 to 6 ms at 8K. `GroundBumpJob` bakes the
      slope once into a 64³ texture, in 13 ms at a build, and three reads of it cost 0.5 to 0.7 ms at 8K, about
      0.15 at 4K (RTX 3060 Ti, Editor).
    - **It repeats** every 256 m, 512 m and 1,024 m, which divide the reduced origin, so a rebase moves none
      of it. The noise's lattice is turned within the cube, so its grid does not line up with the world's axes.
    - **Unsigned bytes, 128 for none.** In a signed format Unity averages the bytes as though they were
      unsigned. Every mip but the first was then steep noise, which speckled the far ridges.
14. **A rock keeps its look through a swap (review).** Its brightness, and where on the rock texture it is cut
    from, came from its index in the instance buffer, and a chunk that splits or merges puts its rocks
    elsewhere in it. By calculation that moved a rock's own brightness by about 7% on average and 20% at most, 160 m
    away on Earth. Both now come from the rock's turn, which its cell gives it.
    `ARockLooksTheSameWhereverItIsKept` draws one view with the ranges in two places: 690 of 2,067 rock pixels
    changed before, and none do now.
15. **The room for a job's results is made when more jobs wait than ever have,** one allocation each. That is
    the pool warming, but how warm it was hung on the workers' timing: `AWarmFrameAllocatesNothing` counted 6
    in one full run and 0 in others. The test now warms the pool with a walk that lands nothing (review).
16. **Rocks lie in clumps, on branch `m7-rock-distribution`.** In play they looked too evenly spread, and they
    were: one noise a layer, each its own, moved the density by only about 0.6 to 1.4 times. And steep ground
    had the most, because the cover's rock grows with the slope. Four rules replace that, and the table of
    layers above is the old one:
    - **Patches.** One noise of four sizes, 200 m and down, is shared by every layer, so stones gather where
      boulders do. `Scatter.asset` says how much of the ground is patch (0.3) and how soft the edge is, and
      each layer how bare the ground between is (`PatchStrength`). `Density` now means the thick of a patch.
    - **Groups.** A layer can gather round one before it in the list: rocks round boulders, stones round rocks
      (`Around`, `GroupDensity`, `GroupReach`). How near counts by the nearest one and not by a sum, so the
      order does not matter. Each centre draws how wide its company is, so some stand nearly alone. Nothing
      stands inside one.
    - **Valleys.** A site knows how far its ground lies below what a much coarser chunk would draw there
      (`ValleyWavelength` 3 km, `ValleyDepth` 40 m). A layer is 2^`ValleyDensity` times as dense on a deep
      valley's floor, and as sparse on a top. Sizes lean large in valleys and beside a centre, and small on
      tops and slopes (`SizeByPlace`).
    - **Slopes.** The scatter reads the rock cover of level ground, and the layer's own slopes do the rest:
      boulders thin out from 0.2 and are gone at 0.6, rocks 0.3 to 0.85, stones 0.4 to 1.1.

    | layer | a square metre, in a patch | cell | bare between | valley | round | density against it |
    |---|---|---|---|---|---|---|
    | Boulders | 0.0015 | 20 m | 0.97 | 2.2 | | |
    | Rocks | 0.024 | 6 m | 0.95 | 1.4 | boulders, 3.5 sizes | 5 times |
    | Stones | 0.35 | 1.5 m | 0.92 | 1 | rocks, 3.5 sizes | 2.5 times |

    Over a square kilometre of Earth's hills, tops being 27% of the ground and valley floors 17% (15 m above or
    below the mean 250 m round), 10% of the boulders are on tops and 36% in valleys, and 15% and 29% of the
    rocks. On a 0.74 slope the square kilometre held 436 boulders before and one with the first tuning, whose
    slopes these are.
    The small planet and the wide ring lean the same way. In the terrarium boulders are no commoner in valleys
    (13% on 22% of the ground), because most of its low ground is the steep side of a channel.
17. **A chunk works out rocks it does not carry.** A stone may be there because of a rock on the next chunk, and
    that rock because of a boulder beyond it. So the job finds each layer over the chunk and as far round it as
    the layers after it reach, largest first. Past a quad's edge the grid goes on by `SurfaceMath.NodeBeyond`.
    Every answer is the cell's own, so chunks agree without asking one another.
    `TheSameThingsStandWhicheverChunkCarriesThem` now runs a chain of three layers, three times in four at a
    root quad's edge or corner.
    - **`ADistantRockIsTheGroundsColour` failed in one of five whole runs** (0.56 of the rocks' own contrast
      left, against a limit of 0.5) and passed alone. Why that run differed is not known. Two weaknesses are
      fixed: the test runner's scene has a sun of its own, which was the main light in place of the test's, and
      the camera looked along the ground, where a boulder of the ground's colour still stands out against the
      sky. The test now sets its own sun and looks down.
    - **`AWarmFrameAllocatesNothing` failed in one of five whole runs,** cause not found. Twelve repeats, half with
      every core busy, allocated nothing, with about 190 results' room spare. It now names the frame.
    - **The cost** is worker time, in the Editor: 0.29 ms a chunk on Earth against 0.14, and 0.44 to 0.48 on
      the narrow ring against 0.22. A chunk takes about 5 ms. It is not measured in a build. Culling is
      unchanged, over fewer things: at the narrow ring's rockiest point 14,349 are resident against 208,234.

## M7e — Near forests

**What lands**

1. **Masks** from forest density: each cell's bit is the density at the cell against a threshold hashed from
   the tile. They are cached by tile and built in their own jobs (see item 5 above).
2. **A library:** about a dozen seeds of the full key, turned by quarter turns. Request R5 lets one batch do
   it at each scene's cell size.
3. **Variation:** height, tint and lean by tree, with climate deciding the range. Trees shrink towards the
   treeline, and carry snow in the tundra (the user's suggestion). Other species by biome come after M7f.
4. **Tile depth per scene,** from the outline's table: 18 on Earth, 16, 15, 12 and 8.
5. **Shadows** within the shadow distance, and a darker forest floor beyond it. The two have to blend: in
   the spike the user saw shadows appear only close up.
6. **The far edge's colour,** M7f's first item, brought forward: without it the forest pops in at the
   cut-off (M7a, amendment 14). It has to be the average of the trees and ground it replaces, from above
   as well as along the horizon, and in every biome (amendment 15).
7. **The grid hidden.** The user suggests letting trees jitter a little past the tile's boundary. The
   generator keeps each tree inside its cell, so this is a request to it (R6) or an offset by tree at
   placement. Either way two tiles must not put trees on one spot.
8. **Softer LOD transitions,** which the user could see in the spike.

**Done when** forests follow the density image, tile edges cannot be found from the air, and the frame and
throughput budgets hold in a 200 m/s flight over full forest.

## M7f — Far forests

**What lands**

1. **Colour first.** The terrain's albedo takes the canopy's mean colour by density. This alone puts forests
   on the planet from orbit. It lands with M7e (M7a, amendment 14); what stays here is fitting it to R4's
   curves.
2. **The shell:** a displacement along the up beyond the hand-over, in all four passes.
3. **The hand-over,** measured as a sixth LOD pair, with R4's curves from the generator.

**What to watch**

- **The shell must not crack.** Its fade has to be computed from the *morphed* position. A fully morphed
  child's vertices sit on its parent's, and a fade from the unmorphed position would lift them differently.
- **The morph factor still comes from the unmorphed, undisplaced position,** as for the waves.
- **Culling boxes** grow by the shell's height.
- **Density at zero by the shore,** or the shell lifts the coastline.

**Done when** a slow flight towards a forest shows no line where tiles begin, no boundary opens in a
simulated selection with the shell on, and the user agrees by eye.

## M7g — Ground cover, collision and finish

**What lands**

1. **Grass and small plants** within about 100 m, as patches on the finest chunks, thinning with distance
   and sharing one wind with the trees.
2. **Colliders** for trees and large rocks near the player: a pool of capsules parented to their chunks, so
   a rebase carries them. The automatic physics step is off, so moving one needs
   `Physics.SyncTransforms`.
3. **The NavMesh** sees them, through `CollectNavMeshSources`. R3's sidecar gives trunk radii.
4. **The other four stress scenes tuned,** then a measuring pass over all five.

**Done when** a walk through a forest collides and navigates, every stress scene has its content, and the
performance figures in `CLAUDE.md` are current.

---

## Requests to the tile generator

| request | needed by | state |
|---|---|---|
| R1 tree identity, R2 trunk sink | M7a | done |
| R5 a library of (key, seed) pairs at a set cell size | M7e | backlog, Phase 999.1. Until then, one run a seed |
| R4 far-field curves over density | M7f | backlog |
| R6 trees jittered past the cell's and the tile's edge, to hide the grid | M7e | proposed, not yet sent |
| R3 a sidecar per tile | M7g | backlog |

## Risks

| risk | containment |
|---|---|
| Trees float or slide on the drawn ground | M7a measures exactly this, before anything depends on it |
| Content slows generation, which is already behind in fast flight | Its own jobs, behind the chunks'; 10% limit; measured in flight in every part |
| M7b's retune moves pins repeatedly | Settle climate and amplitudes on images first, and pin once |
| The hand-over at 1.5–2 km shows | Its own part, with colour landing first. Falling back to colour alone still gives forests from the air |
| Overdraw in dense forest | Measured in M7a at the worst view; the cut-off is the lever |
| Texture work is open-ended | Four materials first on `EarthStress`; the rest once those look right |

## Out of scope

- Broadleaf and rainforest trees, and any species but pine (D2).
- Lakes and rivers above sea level, and the terrain's ambient occlusion tint, which is its own task
  (`Docs/Atmosphere_Plan.md`).
- Cutting trees, or anything else that changes content at runtime.
- Animals, settlements and roads.
