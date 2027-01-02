# M7 — Content: Plan

`SonomaRevisedPlan.md` §5 lists M7 as scattering, shader parameters, a biome library and forests. Like
M6 it is several pieces of work, so it lands in parts, each its own branch, in this order:

| part | what | why here |
|---|---|---|
| **M7a** | Forest spike, thrown away afterwards | The riskiest question first: do trees stay planted on the drawn ground through LOD swaps, and what do they cost |
| **M7b** | Biome library and cover fields | Decides what grows where. It moves the terrain and its pins, so it goes before anything is tuned to them |
| **M7c** | Ground materials | Textures and detail normals per biome, with rock, beach and snow |
| **M7d** | The scatter system, with rocks | The production form of the spike, proved on the simplest content |
| **M7e** | Near forests | Trees by the density field, the light under them, and the far ground in their colour |
| **M7f** | Far forests | Skipped by the user on 2026-12-31. Its colour and treetops landed in M7e |
| **M7g** | Ground cover, collision, finish | Grass, wind, colliders the NavMesh sees, tuning by eye, the measuring pass |
| **M7h** | The look as a whole | Relief in the ground's light, Earth's colours from space, then colour grading. Last, because it judges finished scenes |

M7c needs only M7b, so it can run beside M7d.

This document plans M7a to M7e and M7g in detail and M7h in outline. M7f was skipped, and its outline is kept.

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
| D2 | Tree species | Pines only through M7; since amendment 26 the stress scenes grow white pines. Broadleaf and rainforest trees need generator work and come after | taken |
| D3 | Textures | A CC0 library, not procedural | taken; Poly Haven, in M7c |
| D4 | Scenes | Tune on `EarthStress`, then carry to the other four stress scenes. `SampleScene` keeps its look and its heights | taken |
| D5 | What the vertex carries for biomes | The climate, not the weights (C1) | settled in M7b: 0.14 ms at 4K |
| D6 | Where the forest hands over to the far ground | 0.7–1.3 km by scene | proposed in M7e (E2); was 1.5–2 km |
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

Written in full on 2026-12-29, before building it. Branch `m7-near-forests`, off main at 71472f8.

### What lands

1. **Trees on all five stress scenes,** standing where the forest density says, out to 0.7–1.3 km by scene.
2. **Light under and in the forest** that does not change where the shadow map ends.
3. **The ground past the trees in the forest's own mean colour,** from any angle, out to orbit.
4. **No visible grid, and softer LOD swaps.**

The canopy's height past the trees is M7f. Colliders are M7g.

### What was checked before writing this

A script rasterised a forest of the real tile's trees, 32 × 32 of Earth's 5 m cells, along the view and along
the sun. It is geometry only: no shader, no haze, one tile. The figures below come from it unless they say
otherwise.

- **From straight above, a full forest hides only 40–50% of its ground.** That is why the spike's edge showed
  most from above: over half of what is seen there is floor, and the spike's floor was bare, unshaded ground.
- **One table is enough.** The share of ground hidden, by density and by the view's elevation, serves three
  uses. On a slope it is read at the angle whose tangent is `tan e − s`, with s the ground's rise towards
  the viewer. That came within 0.045 on the slopes tried.
- **The same table gives the light.** A sunbeam hits a crown exactly where a viewer in the sun would see one.
  So the floor's sunlit share is `1 − cover(density, sun)`. At height h of a tree, 0 to 1, it is
  `1 − cover(density × (1 − h)², sun)`, since that is the share of the crowns still above it. Side on to the
  sun, against traced shadows, at density 0.8 and a sun 40° up:

  | height in the tree | 0.1 | 0.3 | 0.5 | 0.7 | 0.9 | floor seen |
  |---|---|---|---|---|---|---|
  | traced | 0.57 | 0.63 | 0.80 | 0.92 | 0.98 | 0.32 |
  | the rule | 0.43 | 0.62 | 0.79 | 0.93 | 0.99 | 0.34 |

  It leaves out one thing: with the sun behind the viewer, shadows hide behind the trees that cast them, and
  the forest is brighter than the rule says.
- **The far colour then matches the trees,** over three densities, three slopes, two suns and five bearings.
  Both sides use the rule above. Mean / worst difference in display levels of 255, before haze:

  | view | bare ground, temperate | far colour, temperate | bare ground, tundra's | far colour, tundra's |
  |---|---|---|---|---|
  | 90° down | 10 / 20 | 0.6 / 1.8 | 20 / 38 | 0.5 / 1.3 |
  | 60° | 11 / 28 | 0.8 / 5.0 | 23 / 50 | 0.8 / 2.8 |
  | 35° | 13 / 39 | 1.4 / 8.7 | 30 / 78 | 1.4 / 8.0 |
  | 20° | 16 / 41 | 3.2 / 21 | 37 / 84 | 3.7 / 19 |

  The large errors are all on ground falling away from the viewer at nearly the angle of view. On level ground,
  at 20° and 35°, the worst is 3.1.
- **Snow on the tundra's trees has nothing to stand on any more.** The user suggested it when tundra was
  near-white. Since M7b tundra is brown and has no forest, and wherever trees grow ice is at most 2% of the
  ground's colour. Snowy trees would stand on brown ground (see E4).

### Decisions

Proposed here, to be taken with this design.

| | decision | choice | why |
|---|---|---|---|
| E1 | How many tiles | One, the full tile at seed 0 that the spike used | Each tree is placed, turned and sized by itself (F2), so 64 trees do the work of a library. More are more draws and no new code |
| E2 | How far trees reach | 1,270 m on the planets, 917 on the wide ring, 1,099 on the narrow one, 737 in the terrarium | Where the next depth of chunk takes over. One depth further doubles the range and holds four times the tiles: 28,000 on Earth against 7,200 |
| E3 | Shadow distance | 50 m, then 100 m with the white pines (amendment 26) | Past it the forest's shade is the rule above, which has the same mean. The setting is project-wide, `SampleScene` included. Try 100–150 m by eye once that is in |
| E4 | Snow on trees | Not in M7e | See above. If wanted, first give tundra's coldest ground some snow, and then the trees by the same rule |
| E5 | Pines outside the pine biomes | Kept (D2), with tint and size by biome | Savanna and rainforest get pines of another green and size until there are other trees |

E2 replaces D6's 1.5–2 km. A 9 m tree at 1,270 m is 6.6 pixels tall at 1080p, and at 737 m 11.

### How it works

#### F1 — A cell holds one tree, and the cell is the world's

A forest cell is a node three depths below the tile: 5 m on Earth. Whether its tree stands, where, which way
round and how large come from a hash of the cell's own `NodeId`, as a rock's do.

- **It stands if its threshold is under the density at it.** The density is `CoverFields`' forest, read on the
  scatter's lattice, which the same job has already filled for the rocks. That settles the cost the outline
  feared ("What has changed", item 5): there is no mask to cache.
- **Trees gather in stands.** A noise of 120 m and 60 m moves the chance by `4 f (1 − f)`, so full forest and
  bare ground are left alone and the mean stays the density, which is what the far ground draws. It is read
  two depths above the cell, so one evaluation serves 16 trees.
- **Trees are as dense everywhere on a cube face.** A node by a face's edge has down to 0.71 of the area of one
  at its middle, so the chance is cut by the tile's own area against the nominal. Rocks could be a third denser
  there and nobody would see it. A forest's far colour would.
- **No tree stands in a boulder.** Boulders are placed first, reach further than trees everywhere, and `Near`
  already says where one buries what is under it. This meets the scatter's known edge case, a reach under about
  a third of the centre's size, over which chunks can disagree. `Needs` has to reach at least as far as `Near`
  buries, and that is fixed first. Rocks, at most 2 m across, are left alone.
- **No tree stands on a beach or in the sea.** `CoverSettings` gets a shore range for forest alone, 6 to 14 m
  above the sea, since beach ends at 6. It moves no height, and grass and rock keep their range. The lattice's
  points are 38 m apart on Earth, too far to follow a shoreline, so a cell whose lattice height is near the sea
  reads its own full-detail height (`HeightAtPoint`), and only such a cell pays for it.

#### F2 — A tile is a bag of 64 trees, and each is put where its own cell says

The tile stays as the unit that is culled and drawn, because one draw of 64 trees costs far less than 64. But
nothing in the mesh says where a tree stands. The shader takes each vertex about its tree's base, sizes it,
turns it about the up by the tree's own angle, and sets it on the tree's own ground.

- **The grid goes.** A tree is placed over the middle 0.9 of its cell, and not 0.44 of it as the generator
  does. For evenly spread offsets the strength left at the grid's own spacing is
  `(sin πj / πj)²`: 0.50 at the generator's 0.44, and 0.012 at 0.9. Tiles have no edge of their own left to
  see. Trunks stay at least a tenth of a cell apart, so no two trees share a spot.
- **The repeat goes.** Which of the mesh's 64 trees a cell gets is its bit XOR six bits of the tile's hash,
  which is still one each. With its own turn and size, no tile looks like the next.
- **R5 and R6 are not needed,** and are withdrawn (see "Requests").
- **Trees that do not stand** collapse to a point, as in the spike. A tile with none is not kept.

A tree is 16 bytes, against the spike's 32: its place from the tile's corner at 2 mm, the rise from its own
chunk's ground to the parent's, turn, size, tint, density and the slope of the ground. A tile's header holds its
corner, axes, elevation, depth, slot and quadrants. With 7,200 tiles resident on Earth that is 7.4 MB. Size and
tint are the biomes' own, blended by the climate, times the tree's, so the trees' shader classifies nothing. The
terrain's does already, for its ground colour.

#### F3 — The job is the scatter's

`ScatterPlaceJob` places the trees after the rocks, into a second output. It has everything they need: the
chunk's samples, the lattice, the boulders and the slot. `TerrainScatter` keeps the slots, tickets, positions and
rebase, and hands the forest's part to a new `TerrainForest`, which owns the tile buffers, the culling and the
draws. So a chunk still has one content job and one owner of its samples.

Chunks carry trees from two depths above the tile's down, up to 16 tiles and 1,024 trees. A chunk deeper than
the tile carries the cells inside it, as in the spike.

#### F4 — A forest never blinks at a swap

At 200 m/s, 15–20% of chunks are shown before their rocks have landed (M7d, amendment 8). For rocks nobody
has noticed. For trees it would bare a patch tens of metres wide for a frame or two at every split.

So a parent's trees stay until its children's are ready. When a chunk is shown with its own still being placed,
the nearest ancestor that has trees goes on drawing that quarter of them. This is right as well as cheap: at the
swap the child is drawn fully morphed, which is its parent's ground. The parent's chunk is still resident, since
the selector keeps a drawn node's ancestors. Tiles are stored by quadrant, so a quarter is one range, and for a
chunk deeper than the tile it is a bit in the header. The chunk itself waits for nothing.

#### F5 — One table, baked from the mesh

`ForestCanopy` rasterises the farthest level as the script did, over densities to 2 and elevations from 5° to
90°, and writes a small texture: the share hidden, and the mean height of what is seen, which picks the crown's
colour. It runs in the Editor (Tools → Sonoma → Bake Forest Canopy), and the result is an asset beside the tile.
It stands in for the generator's R4 as far as colour goes.

The table is by trees to an area, and scenes have cells of 3.8 to 5.7 m for trees of one size. So the density
read from it is the forest's, times the bake's cell area over the scene's, times the mean of size², since a tree
half as large hides a quarter as much. In the terrarium the first factor is 1.67, and on the narrow ring 0.75.

#### F6 — `SonomaForest.hlsl`, one include for all of it

| function | used by | what |
|---|---|---|
| `SonomaForestSun(density, h, slope, toSun)` | trees, terrain, rocks | the sunlit share at height h; the floor is h = 0 |
| `SonomaForestStanding(cell, distance)` | trees | a tree's size through the far band |
| `SonomaForestGround(...)` | terrain | the lit ground as the forest on it looks |

- **Shade.** The sun's light is the shadow map's inside the shadow distance and the rule's outside it, blended by
  URP's own shadow fade. The two have the same mean over the forest, so what the user saw in the spike, shadows appearing only
  close up, becomes detail appearing in shade that was already there.
- **Rocks take the floor's shade too,** or they would shine in a dark forest. The density takes seven bits from
  their turn's fifteen.
- **The far band conserves the mean.** From half the range (amendment 21) to all of it, each tree shrinks away at its own
  distance. At any distance the trees left hide `C_left` of the ground and all of them would hide `C`, so the
  ground shows canopy over `(C − C_left) / (1 − C_left)` of itself. Trees and ground together are then the same
  mean all the way through. In the spike the two ran on separate bands and it was not.
- **Trees are lit per vertex,** haze included, as in the spike. Only the shadow map is read per fragment.
- **Nothing changes without a forest.** An unset density table leaves the terrain its bits, and `SampleScene`
  never compiles the path.

#### F7 — LOD swaps, a tree at a time

- **Each tree changes level at its own distance,** over the last fifth before the generator's switch. A tile in
  the band is submitted at both levels, and each vertex shader keeps only the trees whose level it is, so no
  tree is drawn twice or not at all. Over full forest that is 1.26 M triangles in view against 0.91 M.
- **The far levels are widened when seen from above.** From overhead at density 0.8 the five levels hide 0.43,
  0.45, 0.47, 0.41 and 0.33 of the ground, so the forest thins at the last two swaps. At 20° down they agree
  within 0.015. A widening by `sin²` of the view's elevation, one number a level from the bake, evens it out and
  leaves the side view alone. The table is baked with it on. (Built; amendment 24.)
- **If swaps still show,** the next step is a dithered cross-fade, which costs early depth rejection.

#### F8 — Drawing

- **Culling is by tile,** in one Burst job on the main thread: frustum, distance, and every level some tree in
  the tile may need. At most 5,500 tiles are in drawn chunks on Earth. The spike took 0.16 ms for 24,000.
- **Two indirect calls** over one combined mesh of the five levels, as the rocks do: the tiles that cast shadows,
  whichever way the camera faces, then the rest. Casters go 40 m past the shadow distance, for a low sun.
- **Four passes,** all placing trees by one function. The morph factor is `SonomaMorphFactorAt`, on the tree's
  own ground.

### Settings

`ForestSettings` (`Assets/Settings/Forest.asset`), named by `MacroLayerSettings.Forest`, null for none. It holds
the tile, its canopy table, the material, the tile width (39 m; the nearest depth to it is used, giving 18, 16,
15, 12 and 8), how many depths up trees are carried (2; this sets the range), the spread of sizes, the stands,
the LOD distances and the buffer's size. `BiomeDefinition` gets a tree tint and a tree size.

### Budgets

| | limit | expected |
|---|---|---|
| Main thread, forest, settled, median | 0.2 ms, inside content's 0.5 | about 0.1, from the spike's culling and drawing |
| Placing, average over the chunks of a 200 m/s flight | 0.5 ms a chunk with the rocks | 0.3–0.5; the deepest chunks have 16 trees, the shallowest 1,024 |
| Chunks a second at 200 m/s | within 10% of none placed | rocks alone cost 1–8%, before M7d's clumps, which roughly doubled their placing |
| GPU at 1080p, worst view | 7 ms (2 until 2026-12-31, amendment 29) | the spike's 1.2, with 38% more triangles |
| GPU, the far colour, whole 4K screen | 3 ms (0.5 until 2026-12-30, amendment 25) | not known |
| Memory | 16 MB | 7.4 on Earth over full forest, hidden ancestors included, relief not |

All in an IL2CPP development build but the far colour's, which the Editor can measure at 4K. If placing is over,
the first lever is the stands' noise and the second is a chunk's second job. If the GPU is over, it is the LOD
distances, then the range.

### Steps

Each leaves the project working, and the suite green.

1. **The tile, the table and the settings.** Import the tile to `Assets/Meshes/Trees` with the spike's import
   settings, build the combined mesh, bake the table, add the assets. The spike's folder stays, untracked, until
   the user has judged step 5.
2. **Placement,** pure (`ForestPlacement`) and in the job, with the reach fix and the shore range. No drawing.
3. **Drawing:** `TerrainForest`, the shader's four passes, the parent's trees held through a swap. A first look
   for the user, on Earth.
4. **Light in the forest:** the shade rule on trees, floor and rocks.
5. **The far ground.** A second look: the edge from steep and shallow, and from orbit.
6. **LOD swaps,** and the widening.
7. **The other four scenes, a measuring pass in a build, and the docs.** Then the user's judgement in play. The
   measuring reports the GPU cost and the triangle count of the finest tree level on its own, to size the pass
   below.

**A later pass, not part of steps 4–7: the look of the trees.** The user, at the first look: "At some point, not
necessarily now, I would like to iterate on the look of the trees, they are going to need more detail at highest
lod, which may effect frame budget". So the tile's meshes stay as they are through M7e, and that pass starts from
step 7's figures for the finest level. The canopy table is baked from the finest and the coarsest level, so new
meshes mean baking again.

**For later too: trees popping in by the chunk in fast flight.** The user, after the second look (2026-12-30):
when the camera moves too fast for the chunks to stream in, "you see whole chunks worth of trees popping in at
once, but when the camera is moving slower it looks smooth". It is the streaming that falls behind (CLAUDE.md,
Performance Targets: "Not met in a fast low flight"), not the trees' own fade, which goes by distance and so is
already over when a late chunk lands. Neither cure is built:
- **Limit the camera's speed,** the user's suggestion, best by how far the tree is behind rather than a fixed
  number.
- **Let a late chunk's trees grow in** over a fraction of a second. It would hide the pop at any speed, but it
  adds a clock to a look that is otherwise a function of place and camera alone, and the far ground's share has
  to follow it.

Step 7's build should give the speed at which chunks begin to land late, in each scene.

### Tests

- **Placement** (pure): the same trees whichever chunk carries them, on three topologies and across root quad
  edges, with rocks; each cell's tree in one chunk of a depth; the count against the density, with stands on, at
  a cube face's middle and corner; none on beaches, in the sea, past the treeline or in a boulder; the 64 trees
  of a tile each used once.
- **On the ground:** each tree within 1 cm of its chunk's drawn triangles and of the parent's, through the
  16-byte record.
- **Swaps:** a chunk shown before its trees draws its parent's quarter, once, and never both; and none are left
  behind when the parent goes. The mutation, no held parent, has to show a bare patch.
- **LOD:** over a sweep of distances every standing tree is drawn at exactly one level.
- **The table:** the bake against known cover (none at density 0, all at a grazing view, a lone cone's area), and
  the far band's mean constant through the band.
- **On the GPU,** through a probe as the biomes are: the biome tint and size against the C#; the far ground
  against drawn trees, within 5 levels on average and 10 at worst on level ground, at 20°, 35°, 60° and 90° down;
  the mean light on the floor either side of the shadow distance, within 5%.
- **Every pass** compiles, places trees by the one function and morphs with the ground.
- **A warm frame allocates nothing,** and a full buffer warns once and leaves chunks bare.
- **Without a forest** the terrain's picture is what it was, to the bit.

### What to watch

- **With the sun behind the camera** the rule is too dark. In the worst case tried, a view 35° down along the
  sunbeams, the floor seen was 93% lit against the rule's 34%. The forest would then darken where the shadow map
  ends. Look for it at the second look. The cure is a term by the angle between view and sun, in the one function
  that trees and ground share.
- **The far ground's density is a vertex's,** and coarse vertices miss narrow treelines and clearings. At the
  hand-over they are 5 m apart or less on the planets. From orbit, compare with the exporter's forest image.
- **The table is LOD4's, at one spread of sizes.** Changing the tile, the spread or the placing means baking
  again; the asset keeps a hash of them, and a test compares it.
- **The narrow ring** already pays the most to place rocks, 0.44–0.48 ms a chunk in the Editor. If the average
  breaks the limit anywhere, it will be there.
- **Forest colours change every distant view,** orbit included, and Earth's look was tuned without them. Expect
  to touch the biomes' greens or the tree tints, not the atmosphere.
- **Tests that look at ground or rocks** in scenes with forests will see trees. They build their own worlds, and
  should leave `Forest` null.

**Done when** forests follow the density image on all five scenes; the user finds no grid, no line at the edge
and no blink at swaps, from the ground, from 500 m and coming down from orbit; and the budgets above hold in a
build.

### Amendments from building M7e

Steps 1–3 are 1–10, as built on 2026-12-30. The user's first look at them passed the same day: "looks good, apart
from the hard edge to be addressed in step 5". Steps 4 and 5 are 11–20, built on that; 21–23 are
the second look, 24 step 6 and 25 step 7.

1. **The ranges on the cylinders are longer than E2 says.** E2 took a node's edge for its size. The LOD takes
   its diagonal (`SurfaceMath.NodeWorldSize`), so trees reach:

   | scene | tile depth | E2 | built | ground per tree cell |
   |---|---|---|---|---|
   | `EarthStress`, `SmallPlanetStress` | 18, 16 | 1,270 m | 1,270 m | 22.8 m² |
   | `RingworldStress` | 15 | 917 m | 1,279 m | 22.8 m² |
   | `NarrowRingStress` | 12 | 1,099 m | 1,553 m | 32.8 m² |
   | `TerrariumStress` | 8 | 737 m | 1,005 m | 14.0 m² |

   A disc of that radius holds about 3,500 tiles in every scene, so E2's reasoning and the buffer's 16,384 tiles
   stand. The tile's own depth goes by a node's real width, not by the LOD's size, and comes out as proposed.
2. **Tiles past the range are cut by true distance.** A flattened LOD distance is never longer than the true one
   (`LodVertical`), so inside the range the ground is always a chunk that carries trees. The trees therefore end
   on a circle, a tile's width rough, and not at chunk edges. Step 5's far band replaces the line.
3. **A cell near the sea reads its whole site, not only its height** (F1). The shore range thins the density, so
   the cell takes its own density from `SurfaceSite` at full detail. "Near" is the shore range widened by a
   quarter of the lattice's spacing. Of 2,019 trees on test beaches none stood below the range, and 454
   stood where it had thinned the density.
4. **A parent's trees are told apart by sixteenths, not quadrants** (F4). Each tree holds which sixteenth of its
   chunk it is in, and the draw carries a mask of 16 bits. A chunk may then have its trees drawn by an ancestor
   one or two depths up. Three up, a chunk's share is smaller than a sixteenth, so it waits bare.
5. **The held parent does what F4 asks, and little of it shows.** In the terrarium with landing paused through a
   descent from 120 to 60 m, the trees drawn were exactly those there once everything had landed, each once.
   Without the held parents 492 were missing. On a flight at 200 m/s over Earth 603 chunks were shown before
   their content, at most one parent held at a time.
6. **Trees stand on the drawn ground** within 2.4 mm on Earth and 2.1 mm in the terrarium. The same tree on a
   child and its parent is at most 3.4 mm apart, all through the 16-byte record. The shader puts them where the
   C# does to 0.02 mm.
7. **The count follows the density** within 5% at a cube face's middle, edge and corner, with the stands on.
8. **What it costs so far,** in the Editor on `EarthStress` (RTX 3060 Ti), not yet in a build:

   | | median | p99 |
   |---|---|---|
   | main thread, forest, settled, four heights in a wood and at an edge | 0.07–0.11 ms | 0.14–0.26 ms |
   | main thread, all content, the same | 0.15–0.27 ms | 0.24–0.53 ms |
   | main thread, forest, 200 m/s at 50 m | 0.24 ms | 1.35 ms |
   | main thread, all content, the same | 0.52 ms | 2.16 ms |

   - Placing averaged 0.21 ms a chunk over that flight, rocks included, against the limit of 0.5. Only the
     shallowest chunks are dear: 661 trees in 0.33–0.36 ms, beside rocks that were made unusually thick there.
   - The buffer peaked at 7,367 tiles of 16,384 over full forest, close to the 7,200 expected.
   - The flight's content is a little over its 0.5 ms in the Editor. Step 7 measures it in a build, with the
     GPU and the chunks a second, which have not been measured against no trees at all.
9. **A forest needs the scene's `ScatterSettings`,** whose job places it. One without is an error in the log, as
   is a forest whose settings cannot be used; the rocks stay either way.
10. **The F4 overlay and the frame log show the forest:** tiles, trees, time, buffer and placing; and
    `forestMs`, `forestTiles`, `forestDrawn`.
11. **The table takes two levels of the tile, not one** (F5). What is seen from far off is the coarsest level, but
    the shadows that are drawn are the finest's, and the two do not hide the same: a full forest shades 0.74 of
    its floor by the finest and 0.69 by the coarsest with the sun 45° up, 0.53 and 0.42 with it overhead. Read
    from the coarsest alone, the floor came out 11.5% brighter than the shadow map. The table's third number is
    the finest level's share in shade. With it the floor is within 1.6%.
12. **The shade fades out for an eye that looks along the sunbeams.** This is the case "What to watch" names, and
    the cure it proposes: the density that shades is times `1 − exp(−2.6 c)`, with c the distance between the unit
    vectors to the eye and to the sun (`SonomaForestShadeSeen`). The constant is fitted to a ray trace of the
    tile's floor over two densities, three suns and ten views, whose own best is 2.7. Trees, ground and rocks
    share it.
13. **How much shade a tree stands in is a compromise, not a fit.** A tree does not stand in its own shade, so it
    takes 0.65 of the density. The two measures of it disagree, and why is not known. Against pictures lit by the
    shadow map, less shade is better: over six views the forest is 2.5% too dark at 0.5, 3.7% at 0.65, 5.1% at
    0.85 and 7.2% at 1.15. The ray trace asks for about 1.15. If the light is seen to change about 50 m from the
    camera, this is the number to try first.
14. **What the shade rule comes to,** against the shadow map over a whole view: 1.5 display levels off on average
    and 2.8 at worst, 3.7% less light on average. Looking 60° down with the sun ahead, and straight down, it is
    7–8% too dark; with the sun behind, 30° and 60° down, within 1%.
15. **The far ground is within 1.4 levels of its trees on average and 4.0 at worst,** in full forest and at 0.4 of
    it, at 20°, 35°, 60° and 89° down with the sun ahead and behind. The limits were 5 and 10.
16. **Trees, ground and rocks measure the far band from one place,** the camera the trees are culled for, pushed as
    `_SonomaForestEye`. A shadow pass may not have the camera's position, as with the morph.
17. **A scattered thing's turn has 8 bits and its forest density 7,** out of the turn's 15.
18. **Without a forest the terrain's picture is what it was, to the bit.** Four views each with `TerrainBiomes.mat`
    and with `SampleScene`'s material, drawn by this shader and by the committed one: no pixel differs. That
    comparison was made once and is not in the suite. `WithoutAForestNothingChanges` is, and holds that a forest
    leaves nothing behind when it goes.
19. **What steps 4 and 5 cost,** in the Editor on `EarthStress` (RTX 3060 Ti), not yet in a build:

    | | measured | limit |
    |---|---|---|
    | GPU, the far colour, a whole 4K screen of forest from 3 and 20 km | **0.72 and 0.70 ms** | 0.5 |
    | the same from 1,000 km, much of it sea | 0.46 ms | 0.5 |
    | main thread, forest, settled, eleven views | 0.05–0.12 ms, p99 at most 0.21 | 0.2 |
    | main thread, all content, the same | 0.13–0.25 ms, p99 at most 0.41 | 0.5 |
    | main thread, all content, 200 m/s at 50 m | **0.56 ms**, p99 1.54 | 0.5 |
    | placing, a chunk, rocks included, the same flight | 0.20 ms | 0.5 |

    - **The far colour is over its limit** by 0.2 ms at 4K, which is about 0.05 ms at 1080p. The ground works out
      the biome weights and the sunlight too, but the compiler shares them already: sharing them by hand left the
      compiled pass at the same size. What is left is the shading itself. The first lever is the sum over eight
      sides of the crowns, which could be a table.
    - The flight is slightly over in the Editor, as it was after step 3 (0.52). Step 7 measures it in a build.
20. **For step 6 and the second look:**
    - The levels do not cover the same from above: 0.53 of the ground at the finest, 0.42 at the coarsest. F7's
      widening is what evens that out, and the far ground now matches the coarsest.
    - Past the last trees the colour carried on and the grain did not, and at the second look the user still
      found the edge "very noticeable". Amendment 21 is the answer.
    - From orbit forests are now dark blue-green, closer to the sea's colour than the bare ground was.
    - `AWarmFrameAllocatesNothing` fails in some whole-suite runs, by 1 to 3 allocations in one frame of 240, with
      trees and without. It did so before M7e. In the one failing run that was instrumented it was not the
      content: `GenerationScheduler._baking`, the collider bakes in flight (M6c), starts empty and had to grow
      when more bakes overlapped than ever before, which depends on the workers. Giving it and `_bakesLanded`
      room at the start should end it. That is not done, being outside M7e.
21. **The far ground is drawn with treetops, and the trees thin out from half their range, not three quarters.**
    The user asked for a longer fade or for texture behind the trees. The longer fade alone left the edge plain:
    what the eye finds is where the grain stops. So past the trees each pixel follows the eye's ray down through
    crowns that are not there (`SonomaForestCrowns`), in a small repeating texture baked at startup in about
    42 ms (`ForestCrownJob`, 64 texels a side). They hide each other, show their sunlit and shaded sides, and
    fade out where a crown is too small to see, between 1.5 and 5 m a pixel.
    - **The mean stays F6's.** Each crown's light, colour and share hidden vary about the canopy table's mean.
      The far ground is within 1.7 levels of its trees on average and 4.5 at worst, against 1.4 and 4.0
      without crowns. `TheFarCrownsKeepTheMean` holds the crowns alone to it.
    - **The texture holds ranks, not heights:** each texel is the share of the cube that is lower. So a share s
      of any ground is over 1 - s, and the canopy table says how much to cover. Every mip is ranked by itself,
      and the read is spread out again for its blending. Plain averages crowd round a half, and the forest
      thinned out to bare ground at the first mip.
    - **Unity's `math.hash` is linear in what it hashes.** Crowns placed by it lay in rows, plain to see from
      1,500 m up over thin forest. They are placed by a `Random` from the cell's index. `GroundBumpJob` hashes
      its corners with it too (M7d); whether its bumps show rows has not been checked.
    - **Broad light and dark patches were tried further out and dropped:** they smeared into streaks.
    - **It should flicker less than the trees do:** half a pixel's turn of the camera changes the far crowns by
      about 4 levels of 255 and the real trees by 6. That is from still pictures, not a flight.
    - **It costs 0.8 to 1.2 ms at 4K** where forest fills the view, on top of the far colour's 0.8 to 1.45 ms in
      the same views (`NarrowRingStress`, RTX 3060 Ti, Editor). Together that is 1.7 to 2.6 ms, against F6's
      limit of 0.5. Both are per pixel, so about a quarter is expected at 1080p, which was not measured. Six
      steps of the ray in place of ten saved about 0.2 ms in an earlier version, and are the first lever. The
      main thread does nothing new each frame.
    - **What M7f's shell still adds** is relief: a forest's outline against the sky and over a ridge is still
      the bare ground's.
22. **Burst got the cube's edge table wrong once the crown bake was in the assembly.** All of `Sonoma.Core`'s jobs
    compile into one module, and with `ForestCrownJob` in it Burst read four of the 24 links' reversed flags the
    wrong way round in `ErosionGraphJob`: the south and north edges of faces 1 and 2, with safety checks on. A
    fresh compile of the same source did it again; with safety checks off, or without Burst, it was right. The last
    green suite was before that job, which is the evidence that it is the trigger; nothing else was tried. Rivers
    would have been cut to the wrong neighbours along those edges, on the planets only, in the Editor. Why is not
    known.
    - `SurfaceMath.CubeEdgeLink` now switches to one packed number a link instead of an `EdgeLink`. The table is
      the same, and Burst agrees with the managed build under both settings.
    - `MacroMapsTests` caught it, eight tests at once. Nothing on screen or in the log did. **Run the whole suite
      after adding any Burst job**, not the new job's tests alone. A player's own Burst compile was not checked;
      step 7's build is the place.
23. **The second look passed** (2026-12-30): "edges look good". The user also saw whole chunks of trees pop in
    when flying too fast; that is under "For later too", above.
24. **Step 6 is built: each tree changes level by itself, and the levels hide the same ground.**
    - **The swap is F7's.** A tree's level goes by its distance and a number of its own, not the one it thins out
      by, over the last fifth before each switch. `ForestCullJob` submits a tile at each level one of its trees
      may be at, and `SonomaPlaceTree` keeps a tree at only its own. The combined mesh's vertices carry their
      level, because every bit of a visible entry is used. Drawn on the GPU, every standing tree is at exactly one
      level (`TheShaderPutsTreesWhereTheirCellsSay`).
    - **The widening is right at two angles, not one.** Matched from overhead alone, level 3 still hid 0.04 too
      little at 50 degrees down. It is now right in the mean of the two, -1.6, -4.5, +7.0 and +17.1% for levels 1
      to 4, and every level hides within 0.027 of the finest at each angle and density tried, against 0.109
      without (`TheLevelsHideTheSame`). The shadow table is still the finest level's, which is not widened.
    - **A swap does not change the forest's tone.** Full forest drawn all at one level and then all at the next,
      from where they meet, differs by 0.3 levels of 255 on average and 0.5 at worst. In open forest from overhead
      the last swap is 0.3, and 1.2 without the widening (`TheLevelsLookAlike`). The far ground stays within 2.0
      of its trees on average and 5.1 at worst. So the dithered cross-fade is not built. How a swap looks in
      motion is for the user to judge.
    - **The cost is not measured in a build.** The forest's main thread time was 0.12 to 0.14 ms in the Editor
      over sparse forest on Earth. F7's 1.26 M triangles were an estimate, and far too low (amendment 25).
    - **Burst can go on running old code after a failed compile.** `Sonoma.Core` compiled, the tests did not, and
      from then on Burst kept its old jobs while the rest of the code was new: the bake read a garbage length and
      hid nothing. A script reload and a clean rebuild did not cure it, since the assembly came out the same.
      A real edit to `Sonoma.Core` did. If a Burst job disagrees with its own source, compare the dates in
      `Library/BurstCache/JIT` with the assembly's before looking for a bug. Amendment 22's fault was
      another matter: there a fresh compile was wrong too.
25. **Step 7: the measuring pass,** in an IL2CPP development build at 1920 x 1080 (RTX 3060 Ti, i5-6600K), on
    2026-12-30, with the generator's first tile, `Forest.asset`. Each scene was measured at its densest forest in
    the light, standing in it and 60, 500 and 3,000 m up. The pictures of all five scenes show even forest, no grid
    and no line where the trees end. Forests follow the density with nothing tuned by scene.

    | | Earth | small planet | ring | narrow ring | terrarium | limit |
    |---|---|---|---|---|---|---|
    | GPU, whole forest, worst view | **2.2 ms** | **3.0** | 1.7 | **3.6** | 1.6 | 2 |
    | triangles submitted there, most of any view | 2.5 M | 3.4 M | 2.5 M | 3.5 M | 3.5 M | |
    | GPU, far colour and shade, worst view at 1080p | 0.6 ms | 0.8 | 1.0 | 0.8 | 0.9 | |
    | the same at 4K | 2.4 ms | 2.2 | 2.7 | 2.3 | 2.5 | 3, was 0.5 |
    | main thread, forest, settled, worst median | 0.06 ms | 0.10 | 0.07 | 0.09 | 0.08 | 0.2 |
    | main thread, all content, the same | 0.12 ms | 0.20 | 0.26 | 0.25 | 0.18 | 0.5 |
    | main thread, all content, 200 m/s at 50 m, median | 0.17 ms | 0.18 | 0.20 | 0.19 | 0.28 | |
    | placing at 200 m/s, a chunk, with rocks | 0.27 ms | 0.28 | **0.53** | **0.87** | 0.36 | 0.5 |
    | of it, the trees, a chunk that has them | 0.16 ms | 0.10 | 0.15 | 0.08 | 0.11 | |
    | chunks a second at 200 m/s against none placed | -9% | -3% | **-17%** | **-20%** | uneven | -10% |
    | tiles in the buffer at most, of 16,384 | 7,220 | 9,308 | 7,257 | 7,340 | 7,937 | |

    - **The finest level on its own,** for the pass on the trees' look: standing in the forest it is 0.75 M
      triangles and 0.45 ms on Earth, 1.00 M and 0.77 on the small planet, and 1.69 M and 1.8 on the narrow ring,
      about half of that forest's whole cost. From 60 m up it is 0.5 to 1.9 ms. On the ring and in the terrarium it
      came out below nothing standing, because it hides ground that costs more to shade than the trees do.
    - **The trees are over their GPU limit in three scenes, standing among them.** F7's 1.26 M triangles was far too
      low. The lever is the LOD distances, the first of them most. It was not pulled: the first tile is about to be
      replaced or not, and a new one needs its own.
    - **The far colour was over its limit of 0.5 ms at 4K in every scene.** That limit was set for a colour alone, before the
      treetops that made the edge good (amendment 21). The known levers, six ray steps for ten and a table for the
      sum over eight sides, will not bring 2.7 ms to 0.5.
      The user raised the limit to 3 ms on 2026-12-30, which every scene meets.
    - **Placing is over on the two rings, and it is the rocks.** Rocks alone take 0.52-0.57 ms a chunk on the ring
      and 0.79-0.91 on the narrow ring, and cost those scenes all of their lost chunks a second. That is M7d's
      clumps (its amendments 16 and 17), first measured in a build here. The lever is their search for neighbours
      and not the stands' noise.
    - **When chunks land late:** the share of chunks whose trees first appear nearer than half the range, where
      they should stand full grown, flying level at 50 m. None were at 25, 50 or 100 m/s in any scene.

      | | Earth | small planet | ring | narrow ring | terrarium |
      |---|---|---|---|---|---|
      | 200 m/s | 0 | 0 | 0 | 5% | 0 |
      | 400 m/s | 0 | 29% | 0 | 98% | 20% |
      | nearest at 200 m/s, of the range | 0.99 | 0.68 | 1.08 | 0.47 | 0.59 |

      Under 1.0 a chunk's trees appear part grown, and that shows a little too. A limit near the ground of about
      200 m/s would suit every scene but the narrow ring, which wants about 150.
    - **The buffers hold 17.6 MB** at `Capacity` 16,384, over the 16 allowed; the most used was 10.0.
    - **A player's Burst build is right** (amendment 22's open question). A hash over every macro texel and every
      drainage value is the same in the player and the Editor, in all five scenes.
    - **How the GPU was timed.** A frame's GPU time, taken plainly, was wrong by a millisecond and more: the CPU is
      the slower here, and the GPU's waits in mid-frame count as its time. So each frame began with 10 ms of blits,
      by when the whole frame was queued, and the modes were compared round by round, eight rounds of 25 frames.
      The levels then summed to 2.04 ms against 2.06 for all of them at once. The driver is not in the repository.
      Flights are noisier: 4 of the 30 ran at about 60% of the others' rate, with and without trees, and are left
      out above. Earth was flown again for that. In the terrarium the passes without content differed by 30%.

26. **White pines (2026-12-30).** At the user's request the stress scenes and the sandbox now grow a second tile,
    `ForestBoreal.asset` with `WhitePineTile.fbx`, from the generator's `--species white_pine`. The first,
    `Forest.asset`, is kept with its settings unchanged. There is one tile set a scene, not one a biome.
    - **The levels.** 3,698, 1,250, 227, 46 and 16 triangles a tree, changing at 30, 100, 400 and 800 m. The first
      try had thin needles and no level between, and popped badly. Now the finest is closed cushions of leaves and
      the next is the same cushions, simpler. The user found the popping "still noticeable but probably good enough".
    - **A tree of plates shades itself,** which the shade rule cannot know, so past the shadow map the trees were
      far too light and the change at 50 m was jarring. `OwnShade` 0.52 takes that share of a tree's sunlight.
      Over 36 views it leaves the mean within 1% of the shadow map's, 8% either way, and at worst 26% too light,
      looking 20 degrees down towards a high sun. Without it the trees are about 70% too light.
      `WhitePineTests.TheTreesShadeThemselves` measures it. Measure it again if the tile's shape changes.
    - **`ShadowBlend`** is the last share of the shadow distance over which the map gives way to the rule: 0.3, 30 m.
    - **The shadow distance is 100 m** (E3), in `PC_RPAsset` and `Scatter.asset`, so for the whole project,
      `SampleScene` included.
    - **Shadows have their own draw.** Every tree near enough to cast a shadow used to be drawn in the picture too,
      behind the camera or not. Now those go into the shadow map alone, and at `ShadowLevel` 1 at the finest, which
      changes the light by about 2% at most.
    - **`ShadowStrength`** softens the shadows on the trees alone, near and far by the same amount, so that no edge
      comes back. The user set 0.6, then 0.777 on 2026-12-31, and `EarthStress`'s sun to a shadow strength of 0.8.
    - **Cost, over the budget.** In the Editor at 1080p in dense forest, with shadows, about 10 ms against about 4
      for the first tile, good to a millisecond or so. It was 13 to 14.5 before the shadows' own draw, at 50 m. More
      than half is shadows. Amendment 25's figures are the first tile's, and no build has been measured with this.
    - **The tests' worlds leaked their origin.** `ScatterJobTests.World` put back the world origin but not the
      shaders' copies, so a test after a rebase drew its haze somewhere else. It now keeps and restores both.
27. **The white pines in a build (2026-12-30),** measured as amendment 25 did, at the same places, at f5bddc3.

    | GPU at 1080p, standing in dense forest | Earth | small planet | ring | narrow ring | terrarium |
    |---|---|---|---|---|---|
    | whole forest (limit 2 ms) | **9.2 ms** | **11.7** | **7.9** | **17.5** | **4.4** |
    | of it, the trees' shadows | 5.8 ms | 8.0 | 5.3 | 12.8 | none, axial light |
    | whole forest, first tile (amendment 25, shadows to 50 m) | 2.2 ms | 3.0 | 1.5 | 3.6 | 0.7 |
    | whole forest from 60 m up | 5.8 ms | 9.4 | 5.7 | 13.2 | 2.5 |
    | whole forest from 500 m up | 0.4 ms | 0.8 | 0.3 | 0.4 | 1.0 |
    | triangles in the picture | 13.7 M | 16.8 M | 12.3 M | 20.9 M | 18.3 M |
    | triangles in the shadow map, a cascade | 14.0 M | 18.6 M | 13.1 M | 30.8 M | none drawn |

    - **The shadows are two thirds of it.** Every tree within the shadow distance and its margin, whichever way the
      camera looks, goes into all four cascades: two cascades cost half as much. The picture alone is 2.6 to 4.7 ms.
    - **At 4K** the whole forest costs about the same or less: 8.3, 8.8, 5.0, 16.3 and 2.3 ms.
    - **The main thread** is as amendment 25 has it: the forest 0.11 ms at most, settled, and all content 0.36.
    - **What each saving takes off,** standing in the forest and from 60 m up. The difference is the mean over a
      picture, of 255, from 60 m up, where the light is.

      | | Earth | narrow ring | difference |
      |---|---|---|---|
      | shadows from level 2 at the finest | 4.6, 3.4 ms | 10.1, 8.5 ms | 0.3, 0.0 |
      | two cascades for four | 3.0, 2.3 | 6.2, 5.5 | 0.2, 0.1 |
      | shadows to 50 m | 1.5, 1.3 | 2.6, 3.0 | 1.0, 0.2 |
      | levels ending at 15 and 50 m for 30 and 100 | 3.8, 3.6 | 8.6, 8.7 | 3.3, 0.4 |
      | the first, third and fourth together | 6.4, 5.0 | 13.2, 11.2 | 3.3, 0.5 |

    - **The first is the one to take:** `ShadowLevel` 2. It leaves about 4.5 ms on Earth and 7.5 on the narrow ring.
      Then the shadow draw could leave out the trees whose shadow cannot fall in view, which changes nothing seen.
      The two together with everything else will not reach 2 ms with this tile.
28. **The pines cast the shadows of their third level (2026-12-30):** `ShadowLevel` 2, 226 triangles a tree for 1,249.
    The user looked at it in play: "Looks good". The rest of 27's savings are not built.
    - **What is left,** from 27's trials: about 4.5 ms on Earth and 7.5 on the narrow ring, standing in the forest.
      The other scenes were not tried with it.
    - **The light it leaves.** Against each tree's own shadow, nothing at the ground under a low sun to 6.8% lighter
      from 20 m up under a high one. `TheSimplerShadowsLeaveTheSameLight` now allows 8%, where it allowed 4%.
    - **`OwnShade` is 0.43 for 0.52,** since a tree with a simpler shadow shades itself less. Left alone, the trees past
      the shadow map were 4.7% darker than those in it. Now they are the same on average, 3.1% either way, and 8.5%
      at worst, against 26% before. It was changed after the user's look. Set the two together.
29. **Trees whose shadows cannot show stay out of the shadow map (2026-12-30).** Asked for by the user after 28.
    - **The rule** (`ForestCullJob.Shades`). A tile casts if some point down the light from it may be both in view and
      within the shadow distance: the part of the light's line that is so near the camera, cut by each plane of the
      view, all widened by the tile's sphere and by 2 m for the soft edge. It can keep a tile it need not, never the
      reverse. With no `RenderSettings.sun` every near tile casts, as before.
    - **It is for the main light alone.** A point or spot light that casts shadows would miss the trees behind the camera.
    - **The picture is the same to the bit.** `TheShadowsLeftOutDoNotShow` holds that over fifteen views and suns, and
      `OnlyShadowsThatMayShowAreDrawn` the job alone. A missing shadow shows only under a low sun behind the camera,
      in three of the fifteen, so keep those. In the build fifteen pairs of pictures matched but for the moving sea.
    - **Measured** in an IL2CPP development build at 1080p, at amendment 27's places. GPU ms, limit 2 at the time:

      | whole forest | Earth | small planet | ring | narrow ring |
      |---|---|---|---|---|
      | standing in it, as committed (27) | 9.0 | 11.3 | 8.0 | 17.3 |
      | with 28 alone | 4.5 | 5.6 | 3.7 | 7.1 |
      | **with 28 and 29** | **3.6** | **4.0** | **2.8** | **5.7** |
      | of that, the trees' shadows | 0.5 | 0.3 | 0.4 | 0.8 |
      | with the sun behind the camera, where most trees must cast | 3.6 | 4.5 | 3.7 | 6.8 |
      | from 60 m up | 1.6 | 2.8 | 1.0 | 3.0 |

    - **What is left is the trees in the picture,** so nothing more done to shadows can reach 2 ms. The levers are nearer
      level switches, a lighter tile, or a higher limit. The terrarium has no tree shadows and stays at 4.4.
      **The user raised the limit to 7 ms on 2026-12-31,** which every view measured meets. The narrow ring with the
      sun behind the camera, 6.8, has almost nothing to spare.
    - **The main thread** takes no more than before: the forest a median 0.08 to 0.12 ms.
    - **Beware.** A failed compile left Burst running the old job against the new layout: no trees and an index out of
      range. A real edit to `Sonoma.Core` cured it, as CLAUDE.md says.
30. **The shade rule takes the sun's own shadow strength (2026-12-31),** found in PR #41's review. URP softens the
    shadow map by it and the rule did not know, so on `EarthStress`, whose sun is at 0.8 (26), the forest grew
    darker where the map ends, and the far ground's forest was too dark as well. The other scenes' suns are at 1.
    - **The fix.** `TerrainForest.Push` hands 1 less the strength of `RenderSettings.sun` to the shader
      (`_SonomaForestShade.w`), and `SonomaForestThrough` lets that share through the rule's shade, on the ground,
      the trees, the rocks and the far ground alike. A sun that casts no shadows, the terrarium's, keeps the whole
      shade, and a sun at 1 keeps its picture.
    - **Measured** by `TheShadeIsTheShadowMapsMean`, which now tries a sun at 0.6 too. The rule against the map: the
      floor 0.2% too dark, for 12.1% without the fix, and forest seen with its trees 0.4%, for 5.1%.
    - `EarthStress`'s forests are a little lighter past the shadows for it. Not yet looked at in play.

## M7f — Far forests (skipped)

**Skipped by the user on 2026-12-31,** who went on to M7g. M7e already draws the ground past the trees in the
forest's colour, with treetops on it. What is not built is the canopy's height: from about 1.3 km a forest is flat
against the sky and over a ridge. The outline below stands if that is wanted later.

**What lands**

1. **Colour first.** The terrain's albedo takes the canopy's mean colour by density. This alone puts forests
   on the planet from orbit. It lands with M7e (M7a, amendment 14), baked from the tile itself (F5), so what
   stays here is whatever its look leaves open.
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

Written in full on 2026-12-31, before building it. Branch `m7-ground-cover`, off main at 8873ad2. Revised the same
day after the user's review: vegetation has a colour of its own (H4), and ambient occlusion is to be seen, not
turned off (K4, H0). The rings' far camera goes in first (K10), and the look as a whole is M7h.

### What lands

1. **Grass and small plants** out to 100 m on all five stress scenes, in colours of their own that
   average, with the soil between them, to the ground seen from further off.
2. **One wind** that moves the grass and the trees together.
3. **Trunks, rocks and boulders that collide** near the camera, and a NavMesh that goes round them.
4. **A walk mode** for the camera, to judge all of it from eye height.
5. **Ambient occlusion that shows,** and anti-aliasing, both settled before the grass.
6. **The finish:** rock placing back under its limit on the rings, the other four scenes tuned, a camera that
   does not outrun the terrain, a measuring pass in a build, and the docs.

### What was checked before writing this

Read from the code and the assets, or calculated. Nothing here is measured in a build yet.

- **Screen-space ambient occlusion runs every frame and is never seen.** `PC_Renderer` has the feature on, with its
  source set to depth normals, which makes URP draw the terrain, the rocks and the trees a second time in a
  prepass. No shader of ours samples the result.
- **It can show without the prepass and without touching a shader.** With its source on depth and *After Opaque*
  on, URP works it out from the finished depth and darkens the finished picture. That is from URP's code, not yet
  tried here. What the prepass costs, and so what this gives back, has to be measured.
- **It fades to nothing at its `Falloff`, 100 m,** and its radius is 0.3 m. So it darkens the foot of a tree, a rock
  or a tuft. It does nothing for hills and valleys, which is the other half of a flat picture.
- **Nothing anti-aliases the picture:** it is off on every scene's camera, and MSAA is off in the pipeline.
- **A soil can be found for each biome.** With a greener or drier plant colour chosen for each of the five grassy
  biomes, and full grass hiding 40, 60 or 80% of the ground, the soil that brings the mean back to the biome's
  colour is a possible one every time. Grassland at 60%: plants (0.36, 0.47, 0.18), soil (0.51, 0.49, 0.37), and
  together the biome's (0.43, 0.48, 0.28).
- **Within 59 m of the camera the finest chunks are drawn unmorphed in every scene.** The morph starts at 137 m on
  Earth, 134 on the small planet, 98 on the ring, 75 in the terrarium and 60 on the narrow ring. So there the
  drawn ground, the collider and the foot of every tree are the same surface, and a collider can stand still.
- **The finest chunks alone do not reach 100 m on the narrow ring (69 m) or in the terrarium (88 m).** There grass
  has to stand on the next depth up as well.
- **The trunks can be measured from the tile, so R3 is not needed.** The mesh already says which tree each vertex
  is of. The pines' trunks are 0.17 to 0.33 m in radius at the ground, 0.25 at the median. Half the trees have
  foliage below 1.8 m, so a walker will push through branches. That is accepted: only trunks are solid.
- **Rocks have a mesh coarse enough to collide with:** their levels are 1,280, 320, 80 and 20 triangles.
- **Rock placing reads a four-octave noise for every stone on ground with any rock cover,** however little. A stone's
  chance has a cheap upper bound without the noise, so on thin cover most can be turned away first, with the same
  rocks left standing. That this is where the rings' time goes is a reading, not a profile.

### Decisions

Proposed here, to be taken with this design.

| | decision | choice | why |
|---|---|---|---|
| K1 | Where grass is placed | On the GPU, by a compute shader, each frame | A finest chunk has 4,096 grass cells on Earth, sixteen times its cells for stones, and placing is already over its limit on the rings. It would be the project's first compute shader. The fallback is the forest's way, tiles of 64 tufts placed in the vertex shader, which costs more vertices |
| K2 | How far grass reaches | 100 m, fading from 60 | A 0.35 m blade is 3 pixels tall there at 1080p |
| K3 | What grass costs on the GPU | At most 1.5 ms at 1080p in open grassland, and a forest with grass and wind stays within its 7 | The narrow ring's forest has 0.2 ms left of its 7, so this holds only if the prepass goes (K4), or something else gives |
| K4 | Ambient occlusion and anti-aliasing | Both on, and settled before the grass (H0). The user wants occlusion seen | They decide which passes grass needs, how thin a blade can be, and what is left of the GPU's time. Other post effects are M7h's |
| K5 | What collides | One mesh a chunk, of its trunks and rocks, in place of the outline's pool of capsules | It rides on its chunk, so a rebase carries it, and is baked on a worker like the ground's own. Capsules cost the main thread a transform each and a physics sync |
| K6 | Grass shadows | It receives them and casts none | Casting would draw it up to four times more. Its blades darken towards the root, and occlusion darkens the soil |
| K7 | Where the grass meshes come from | An Editor script, as for the rocks | No licence, no download, and they can be made again |
| K8 | Outrunning the terrain | The fly camera slows near the ground when chunks fall behind | Trees popping in by the chunk above 150–200 m/s (M7e, amendment 25). It is a tool's limit, not the terrain's |
| K9 | What colour vegetation is | Its own, by biome. The soil under it is worked out so that the two average to the biome's colour | The user's review: plants are rarely the colour of the ground they grow from. The biome's colour stays what is tuned from the air |
| K10 | The rings' far camera, branch `ring-far-camera` | Its own pull request, before step 1 | It changes how many cameras a ring is drawn with, which occlusion, anti-aliasing and grass all have to fit. It is built and tested, and only falls further behind main |

### How it works

#### H0 — The rings' far camera, then occlusion and anti-aliasing, before any grass

**The far camera.** Near the ground on a ring the far plane is 200 km off, and the land and sea of the arch overhead
are clipped. `FarCameraStack` cures it. `Docs/Far_Camera_Plan.md` has the design. Merged on 2026-12-31 (PR 43):

- **Two cameras, not one.** This plan first leaned to a single camera with no far plane, as cheaper with the same
  picture. That was wrong: Unity draws no sun shadows for such a camera, which nobody could see before there were
  trees. It is gone.
- **The far camera is drawn last,** against the near one's depth, with a renderer of its own that has no occlusion.
- **The cost in a build** at 1080p: about nothing in a forest, 0.3 to 1.4 ms with the arch in view, and 0.5 to
  0.9 ms of main thread.
- **Occlusion the cheap way takes 1 to 3 ms off** the views measured on the rings, in the same build, because the
  depth-normals prepass goes.
- **Still open: a look in motion** by the user, climbing through the height where it switches off, 251 m on the
  narrow ring and 351 m on the wide one, and a fast descent.

`EarthStress` has the same limit: from the ground, mountains past 200 km are not drawn. The component could serve
there too. It is not part of this.

**Occlusion and anti-aliasing.**

- **Occlusion, the cheap way first:** depth source, after the opaque pass. It darkens sunlight and haze as well as
  the ambient, which is wrong in principle and may not matter within 100 m. The user judges it on Earth, among
  rocks and in a forest, with radius and strength tuned by eye.
- **If that looks dirty in sunlight,** the terrain, rock and tree shaders read it instead and it dims mostly the
  ambient. That needs the prepass, so grass would be drawn twice.
- **`SampleScene` keeps its look.** It shares `PC_Renderer`, so the stress scenes' cameras get a renderer of their
  own, and its copy of the feature stays unseen as it is now.
- **Anti-aliasing:** SMAA and 4× MSAA, compared by eye and by cost. Not TAA for now: it reuses the last frame, so
  it needs motion vectors for everything the wind moves, and a rebase moves the whole world between two frames.

#### H1 — A tuft belongs to a cell of the world

A grass cell is a node of the depth whose width is nearest under 0.36 m: 0.30 on the planets and the wide ring,
0.36 on the narrow ring, 0.23 in the terrarium. It holds at most one tuft. Whether it stands, where, which way
round, how tall and what kind all come from a hash of the cell's own `NodeId`, computed in the shader, as with
rocks and trees. So a tuft is the same one through every swap, rebase and visit.

- **The chance** is 7.5 tufts a square metre times the grass density there. At 16 blades a tuft, full grassland
  has about 120 blades a square metre close up.
- **The density is `CoverFields`' grass,** worked out on the GPU from the climate, forest and height the chunk
  already carries, and the drawn ground's slope. The biome classifier is already shared (`SonomaBiomes.hlsl`).
  The slope differs a little from the cover's own, which nothing else depends on here.
- **Plants share the cell.** A second threshold above the grass's gives a low broad-leaved plant, commoner in
  forest and on wet ground, where grass is thin. That is the undergrowth.
- **None** in the sea, on a beach or inside a boulder's or rock's base. The first two come from the cover. Rocks
  are drawn over what stands in them, so the third needs nothing.

#### H2 — The ground it stands on

`ScatterPlaceJob` gets a third output, for the finest depths alone: the chunk's 33 × 33 vertices at 32 bytes each.
Each has the position, the rise to the parent's ground there, the elevation, the normal, the climate, the forest
and the wetness. It is a copy of samples the job already has, 34 KB a chunk, into one buffer with ranges, as
the rocks' is.

A tuft's foot is on the triangle its chunk draws, and moves to the parent's by `SonomaMorphFactorAt`, like
everything else that stands on the ground (C4). Its colour's inputs come from the same three vertices.

#### H3 — Placing and drawing

1. The main thread picks the drawn chunks within reach and in view, about 90 on Earth and 240 on the narrow
   ring before the view's cut, with `ScatterCullJob`'s planes.
2. One indirect dispatch tests their cells: 60,000 to 150,000 in view, by scene. Those that stand are appended
   to three lists by distance.
3. Three indirect draws, one a level.

| level | distance | triangles a blade |
|---|---|---|
| near | 0–12 m | 5 |
| middle | 12–35 m | 3 |
| far | 35–100 m | 1 |

- **A blade is never thinner than 1.5 pixels,** or it would shimmer. Anti-aliasing (H0) may let that
  come down. Past 7.5 m blades widen with distance, and their number falls to match, so they hide the same ground.
  Full grassland then has about 140,000 blades and 250,000 triangles in view, by calculation.
- **Which blades go** is by each one's own hash, a little at a time, so no ring shows where a level changes.
- **Between 60 and 100 m** each tuft sinks into the ground at its own distance.
- **One pass,** since occlusion went the cheap way (H0). It is opaque, and drawn after the occlusion and before the
  sea, so occlusion does not see it (amendment 11).

#### H4 — Plants and soil average to the ground's colour

The biome's colour is what the ground looks like from further off, which is plants and soil together. So close up
it is taken apart, and it has to add up again. This is what M7e does for forests (its F5 and F6), for something
smaller.

- **Plants have their own colour,** set by biome in `GrassSettings`: grass and undergrowth each, varied from tuft to
  tuft and from dark root to light tip about that colour.
- **The soil is worked out, not set.** Where vegetation hides a share C of the ground seen from above, the soil is
  `(biome − C × plants) / (1 − C)`, in linear light. C comes from the density at that point, so bare ground keeps
  the biome's colour and only the ground between plants turns to soil. The inspector shows the soil each biome
  gets, and refuses a plant colour that would need an impossible one.
- **How much is hidden depends on the angle.** From above, a good deal of soil shows. Along the ground, only plants
  do. A small table baked from the tufts, by density and elevation, gives C, as the canopy's does.
- **So the ground past 100 m depends on the angle too.** It is drawn as `C × plants + (1 − C) × soil` with the C of
  the view there, darkened as the tufts darken each other. That is the biome's colour looking down, and nearer
  the plants' towards the horizon, as real grassland is. It goes back to the plain biome colour by 5 km, as the
  ground textures do, so the view from the air and from orbit does not change.
- **Through the fade,** as tufts sink away between 60 and 100 m, the ground takes the plants' colour over the share
  they no longer hide, so the mean holds all the way.
- **Lit the same:** the ground's normal, bent a little by the blade's own, and the same sun, forest shade, ambient
  and haze. Rocks settle with distance into this combined colour and not the soil's.
- **Occlusion darkens the near ground alone,** since it ends at 100 m. The match is therefore made with it on.

M7e found that the eye catches where the grain stops even when the mean is right, which is why the fade is 40 m
long. A tuft's height and the share of plants are the biome's too: tall in savanna and grassland, short in tundra.
`BiomeDefinition`'s grass density stays as it is.

#### H5 — One wind

`SonomaWind.hlsl` gives a wind at a point and a time, and grass and trees both read it.

- **The gusts** are four sines travelling downwind, 30 to 200 m long. Each repeats within 1,024 m exactly, so
  they take `_SonomaTextureOrigin` and a rebase moves none of them. The time's part is computed on the CPU in
  double and wrapped, as the waves' is.
- **The direction** is one world direction, the waves' own, laid flat on the ground's plane. On a planet it dies
  away at the two points it is square to, so there is no seam and no spinning.
- **Grass** bends from the root, by the square of the height, and keeps its length.
- **Trees** lean by the square of the height, about 0.2 m at the top in a gust, each with its own time, and near
  ones stir their branches a little. The foot does not move, so nothing leaves its collider. It fades out between
  200 and 400 m, where 0.2 m is under a pixel.
- **All of a tree's passes lean alike,** through the one function that places a tree. The culling spheres grow by
  the lean.
- **Zero strength is today's picture to the bit.** `TerrainRoot.WaveTimeOverride` stops this clock too, so tests
  and captures hold still.

#### H6 — What collides

- **At landing,** a chunk at a collider depth keeps a short list on the CPU: each trunk's foot, up, radius and
  height, and each rock's place, size, turn and variant. Stones, under 0.6 m, are left out.
- **When it comes within 96 m of the camera,** a job turns the list into one mesh. A trunk is an eight-sided cone
  to 0.6 of the tree's height. A boulder is its 320-triangle level and a rock its 80. A finest chunk on Earth
  has at most 16 trees, so that is some hundreds of triangles, up to about as many as its ground.
  `ColliderBakeJob` cooks it.
- **It is attached** to one of 192 pooled colliders, a child of the chunk, one a frame at most. The chunk never
  waits for it. It goes when the chunk is hidden or passes 110 m.
- **In fast flight** the cap keeps the cost small, and some trunks near the camera are then not yet solid.
- **What was hit** can be told: the triangle's number gives the entry in the list, so a game can ask which tree.
- **Trunk radii** are measured by the canopy bake, one for each of the tile's 64 trees, and kept in its table.

96 m is the NavMesh's reach. Past 59 m a tree can stand off its collider by what the ground morphs, at most about
half a metre (Collision, `CLAUDE.md`).

#### H7 — The NavMesh

`CollectNavMeshSources` adds each attached mesh as a second source, marked not walkable, so agents go round
trunks and do not climb boulders. Attaching or dropping one moves `TerrainChunk.ColliderVersion`, which already
starts a rebuild. A build has more to voxelise, so its time is measured. The unexplained 0.3 s frames of M6d's
NavMesh drives are looked at again here with the Profiler, since this adds to the same work.

#### H8 — Walking

F6 puts the fly camera on foot: 1.7 m up, 1.5 m/s, faster with shift, space to jump. It moves a capsule by
casts against the colliders. Unity's `CharacterController` always stands along world Y, which is up only at a
planet's pole. Gravity is along the surface's up, and the physics step stays off.

#### H9 — The finish

- **Rock placing.** Turn a stone away on its cheap bound before reading the patch noise: the same rocks to the
  bit. If the narrow ring is still over 0.5 ms a chunk, read the patches from a world lattice of a few metres
  instead, which moves some stones.
- **The camera's speed (K8).** Within 500 m of the ground the fly camera's top speed falls as wanted chunks near
  it go missing, and returns as they land. It starts from the measured 200 m/s, 150 on the narrow ring. The wheel
  and shift cannot pass it, and a setting turns it off.
- **Tuning.** Each of the other four scenes is looked at in five places: a coast, grassland, forest, a mountain
  and a desert or tundra. Biomes and cover are shared, so a change is checked in all five.
- **The allocation test that sometimes fails.** `GenerationScheduler`'s two bake lists start empty and grow when
  many bakes land at once. They get their room at the start.

### Settings

`GrassSettings` (`Assets/Settings/Grass.asset`) and `WindSettings` (`Wind.asset`), named by `MacroLayerSettings`
beside the forest, null for none. `ScatterSettings` gets the collider range, and `ForestSettings` a switch for
solid trunks. `SampleScene` has none of them and stays as it is.

### Budgets

| | limit | expected |
|---|---|---|
| Main thread, all content, settled, median | 0.5 ms | 0.12–0.26 now; grass and colliders to add under 0.1 |
| Main thread, all content, 200 m/s at 50 m, median | 0.5 ms | 0.17–0.28 now; the ground copies' upload to add a few hundredths |
| Placing at 200 m/s, a chunk | 0.5 ms | 0.27–0.87 before M7g; about a quarter less on the narrow ring since step 1 (amendment 4), and the copy adds 0.16–0.19 where grass grows (amendment 17) |
| Chunks a second at 200 m/s | within 10% of none placed | −17% and −20% on the rings now |
| GPU at 1080p, open grassland, grass alone | 1.5 ms (K3) | 0.2–0.9 (amendment 17) |
| GPU at 1080p, worst forest, with grass and wind | 7 ms, the trees and grass alone | 4.4 with still grass (amendment 17), 4.2 with wind (amendment 20), in the views measured |
| GPU at 1080p, occlusion and anti-aliasing | 1.0 ms over neither, set at step 1 | 0.6–1.0 (amendment 3) |
| Memory, grass | 24 MB, raised to 34 in building (amendment 15) | 34 KB a chunk, so 1,000 chunks |

All in an IL2CPP development build. If grass is over, the levers are the 100 m, then the blades a tuft. If the
forest is over, it is the grass density under trees, then the trees' level distances.

### Steps

Each leaves the project working and the suite green.

0. **The rings' far camera** (H0): rebased onto main, checked with rocks and trees, the suite run, and the user's look
   in motion. Its own pull request.
1. **Occlusion and anti-aliasing** (H0), with the stones' cheap bound and the bake lists' room. A first look for the
   user, on Earth. Measured in a build before and after, since K3 rests on it.
2. **Grass on the ground:** the meshes, the settings, the ground copies, the compute shader and the draws, still
   air. A second look.
3. **Wind,** on grass and then trees. A third look.
4. **Colliders,** the walk mode and the NavMesh. The user walks through a forest.
5. **The other four scenes tuned,** and the camera's speed.
6. **The measuring pass** in a build over all five scenes, and the docs. Then the user's judgement in play.

### Tests

- **Grass placement:** the shader's hash, density and tufts against a C# twin, through a probe on the GPU; the same
  tufts whichever chunk carries them, on three topologies; none in the sea, on a beach or past the treeline.
- **On the ground:** each foot within 1 cm of the drawn triangles, at any morph factor.
- **The colour:** plants and soil together against the ground as it is drawn past 100 m, at 5°, 20°, 45° and 90° down,
  in every grassy biome, within 3 levels of 255 on average, occlusion on. The mutation is grass over ground left
  in the biome's colour. Bare ground, and all ground past 5 km, keep today's colour to the bit.
- **The soil:** the C# against the shader, and every shipped biome's within range.
- **Levels:** over a sweep of distances the ground hidden is constant to a few percent.
- **Wind:** the same at a fixed point through a thousand rebases, with the float origin as the mutation; the foot of
  a tree still; and zero strength the old picture to the bit.
- **Colliders:** a ray at a trunk and at a boulder lands within 5 cm and 5% of its size of what is drawn; a ray
  between trees reaches the ground; everything still true after a rebase; nothing left behind when a chunk goes;
  and trunk radii against the tile.
- **The NavMesh:** a path through a stand goes round every trunk, and without the second source it goes through one.
- **Stones:** the same instances to the byte before and after the cheap bound.
- **A warm frame allocates nothing,** with grass, wind and colliders on.

New Burst jobs can change how others compile, so the whole suite runs after each (M7e, amendment 22).

### What to watch

- **Shimmer.** Thin bright things in motion, whatever the anti-aliasing. The 1.5 pixels is a guess to settle by eye.
- **Occlusion on grass** can turn to noise, since a blade is thinner than what it samples.
- **Grass on steep ground** seen side on can hide the slope's own shading.
- **Two cameras.** Grass is placed for the terrain's camera, so the Scene view shows that camera's grass, as it
  does the trees.
- **The first compute shader.** If it does not run on some target, the scene must come up without grass and say so
  once, not fail.

**Done when** a walk through a forest collides and navigates, grass meets the ground with no edge the user notices,
every stress scene has its content, and the performance figures in `CLAUDE.md` are current.

### Amendments from building M7g

**Step 1, 2026-12-31.** Figures are medians from an IL2CPP development build at 1080p on an RTX 3060 Ti.

1. **Occlusion went the cheap way:** depth source, drawn after the opaque pass, radius 0.8 m, strength 1, on
   `PC_StressRenderer`, renderer 2 of the pipeline asset, which the five stress scenes and `ContinentSandbox`
   use. Six settings were compared in pictures: 0.3 m draws only thin lines, 2 m darkens the whole forest, and
   strength 2 leaves black smears in the pines. The user judged it right on Earth, 2026-12-31.
2. **URP's default pattern shimmers.** Blue noise changes every frame, for TAA to average, and we have none. With
   the camera still, up to 20% of the pixels changed from one frame to the next, by up to 175 levels. The fixed
   pattern (`AOMethod` 1) changes none and costs the same.
3. **4× MSAA, not SMAA.** It was the nearest to a 32-sample picture in all nine views, and among rocks on Earth and
   the narrow ring SMAA was further from it than no anti-aliasing at all. It costs up to 0.4 ms more than SMAA.
   Occlusion and MSAA together cost 0.6–1.0 ms over neither. The depth-normals prepass they replace cost more than
   that in a forest, and on three scenes less in the open:

   | GPU, ms | Earth | small planet | ring | narrow ring | terrarium |
   |---|---|---|---|---|---|
   | in a forest, before | 8.27 | 6.95 | 6.67 | 9.03 | 6.64 |
   | in a forest, now | 6.55 | 5.66 | 5.26 | 6.82 | 5.23 |
   | open rocky ground, before | 3.88 | 3.74 | 4.43 | 5.17 | 4.40 |
   | open rocky ground, now | 3.70 | 4.25 | 5.34 | 6.25 | 4.38 |

   "Before" is main, whose occlusion was computed and never seen. **So three scenes pay 0.5–1.1 ms more in the
   open,** which is where grass goes. This first said the narrow ring's forest had 0.2 ms left of its 7. That set a
   whole frame against a limit meant for the trees alone (M7e, 29), and was wrong: amendment 17 has the right sum.
4. **Stones are settled early** (`ScatterPlacement.Stands`): the patch noise is read only where it could change
   the answer, and the same stones stand, to the bit. At 200 m/s a chunk's placing went from 0.220 to 0.194 ms on
   Earth, 0.544 to 0.399 on the narrow ring and 0.257 to 0.203 in the terrarium, two flights each way. **That does
   not yet show the rings under 0.5.** M7e's flights measured the narrow ring at 0.87 and the wide one at 0.53, on
   other routes, and the wide ring was not flown here. Step 6 repeats M7e's flights.
5. **The bake lists have room for 256 from the start,** so they do not grow in a warm frame.
6. **The Mobile level lists its one renderer three times,** because a camera asking for a renderer the pipeline has
   not got logs a warning every frame. It draws as before.
7. **`SampleScene` keeps its look:** `PC_Renderer` unchanged, and MSAA off on its camera, since the pipeline's
   sample count is every camera's.
8. **No shader of ours reads URP's copy of the opaque picture** (`m_RequireOpaqueTexture`). Leaving it out changes
   no pixel and saved at most 0.3 ms, mostly under 0.1, so it is left on.

**Step 2, 2026-12-31.** Grass and undergrowth on all five stress scenes, in still air.

9. **It is built as H1 to H4 say,** but for what follows. `GrassPlacement` and `GrassCover` are the C# side,
   `SonomaGrassPlace.compute` and `SonomaGrass.hlsl` the GPU's, and `GrassTests` holds them together: 41,789 tufts at
   most 0.003 mm apart, and every foot within 0.40 mm of the drawn mesh.
10. **The colours add up.** Six biomes, two directions of sun, at 5, 20, 45 and 90 degrees down: the near ground with its
    grass is 1.54 levels of 255 from the ground past the grass on average and 7.6 at worst, in savanna at 5 degrees.
    The limits are 3 and 8. The same grass over ground left in the biome's colour is 4.0 off on average.
11. **Grass is drawn after the occlusion.** With the opaque things, as first planned, the occlusion outlined every blade
    in black and took near half the light of near grass. So blades neither give nor take occlusion, and the soil between
    them has the ground's own.
12. **The soil's shine and the ground textures' occlusion** apply to the soil's share of the ground and not the plants'.
13. **Undergrowth thins from 26 m,** not from 7.5 as grass does. Its leaves are wide, and thinned from 7.5 m the few left
    grew into flags.
14. **A level is drawn without the blades that have all gone** by where it starts (`GrassMesh.BladesAt`), and
    undergrowth's last level has eight leaves in place of sixteen. The levels hide the same ground within 10 to 15%.
    Reading the shadow map at a blade's corners instead of its pixels saved nothing that could be measured, and was
    taken out again.
15. **Room for 1,000 chunks' ground, 34 MB.** The most any scene held was 884, on the small planet, and none was refused.
16. **Comparing two builds of the world is worth nothing under 1.5 ms.** Grass was first priced against the same world
    rebuilt without it, and seemed to cost up to 1.8 ms from 30 m up. But a bare world rebuilt twice, pixel for pixel
    the same picture, took 4.54 ms one time and 6.12 the next, and it goes back and forth with each rebuild. The order
    the chunks are drawn in would do that, and has not been checked. Grass is now taken out and put back in
    one build of the world, in turns of 40 frames.

    **It was the draw order, and it is fixed.** Unity sorts opaque things front to back only coarsely. The near chunks
    all tie, and it drew them in the order they were made or its reverse, which changed over at every rebuild. Forcing
    each order in one build of Earth gave both figures, every time:

    | forced order, GPU ms | build 1 | 2 | 3 | 4 |
    |---|---|---|---|---|
    | left to Unity | 6.11 | 4.61 | 6.01 | 4.82 |
    | nearest first | 4.57 | 4.58 | 4.52 | 4.55 |
    | as the chunks were made | 4.75 | 4.76 | 4.73 | 5.09 |
    | the reverse | 6.22 | 6.20 | 6.22 | 6.35 |

    The time is in the opaque pass, 4.84 ms against 3.42: ground shaded and then hidden by nearer ground. The first
    build after loading is a slow one, so ordinary play had it. `LodSelector.DrawOrder` now gives each chunk of ground
    its place by distance. Five builds running take 4.47–4.53 ms on Earth and 4.65–4.75 on the narrow ring, with the
    same picture to the pixel, for 0.01 ms of main thread settled and 0.04 at 200 m/s. Ordering by depth does not do:
    the chunks that tie are mostly the finest, all at one depth.

    **The deep sea followed.** The sea is drawn furthest first, since it blends, so every wave behind a wave was shaded
    and then hidden. But an Ocean chunk's water is deeper than `_ShoreFadeDepth` everywhere, and so opaque.
    `DrawOrder` now puts Ocean chunks nearest first and below 0, before the water that does blend, a Coast chunk's, which
    stays at 0. Medians at 1080p with grass on, over four builds of each world:

    | GPU ms | Earth before | after | narrow ring before | after |
    |---|---|---|---|---|
    | the coast from 30 m, looking out | 11.7–12.6 | 8.9–9.9 | 14.3–14.8 | 10.0–10.9 |
    | 18 m over the sea | 15.0–15.4 | 6.4–7.6 | 16.8–17.3 | 7.8–8.1 |
    | 200 m/s, 50 m over the sea, one build | 11.4 | 8.1 | | |

    A forest view inland does not change. 900–2,800 pixels do at the coast and over the sea, by at most 15 levels, in
    lines along the chunks' seams; two builds without it already differ there by 530–920, by up to 10. It costs the main
    thread up to 0.02 ms. Coast chunks were tried both ways. Nearest first, all of them change pixels by up to 47 levels,
    because the floor shows through the shallows; and the ones deep enough to be opaque gain nothing steady.
17. **What grass costs,** medians from an IL2CPP development build at 1080p on an RTX 3060 Ti, over four builds of each
    world:

    | GPU, ms | Earth | small planet | ring | narrow ring | terrarium | limit |
    |---|---|---|---|---|---|---|
    | open grassland, eye height | 0.33–0.47 | 0.27–0.41 | 0.78–0.93 | 0.41–0.68 | 0.22–0.68 | 1.5 |
    | the same from 30 m up | 0.60–0.86 | 0.42–0.59 | 0.50–0.57 | 0.45–0.73 | 0.48–0.76 | 1.5 |
    | in forest and wood, three views | 0.03–0.67 | 0.20–0.91 | 0.44–0.52 | 0.30–0.62 | 0.17–0.50 | |
    | trees and grass together, dearest of those views | 3.9 | 3.0 | 2.7 | 4.4 | 1.8 | 7 |
    | whole frame, dearest of those views | 7.8 | 6.8 | 7.1 | 8.3 | 6.7 | none set |

    Both limits are met in these views. They are not M7e's, whose dearest forest was 6.8 with the sun behind the
    camera on the narrow ring, before step 1. Grass on top of that one could pass 7, so step 6 measures it again.

    On the main thread all content takes a median 0.19–0.42 ms settled and walking, and 0.32–0.39 at 200 m/s, 50 m up,
    of which grass is 0.09–0.14. Placing takes 0.19–0.40 ms a chunk in that flight, the ground's copy 0.16–0.19 of it
    where grass grows, which is far over the 0.01 expected. These are not M7e's routes, which step 6 repeats.
18. **A test must not change an asset it loads.** The grass tests set the rock layers' density to 0 in the Editor's memory,
    and five rock tests then failed. They work on copies now.
19. **Step 3, the wind, as built.** `WindField` is the gusts, pure; `TerrainWind` pushes them every frame;
    `SonomaWind.hlsl` bends the grass and sways the trees; and `Wind.asset` is shared by the five stress scenes and
    the sandbox. What H5 left open:
    - **The gusts** lie within 30 to 230 m, not 200, since each must fit a whole number of times into 1,024 m. The
      shipped ones are 32 to 223 m. They travel at 8 m/s, and the wind swings by up to three quarters of its mean.
    - **Grass** leans 20° at the tips in the mean wind and undergrowth 8°. Each tuft shakes in a time of its own by a
      quarter of that, and is lighter by up to 12% of the gust, so that a gust can be seen crossing a meadow.
    - **Trees.** `TreeLean`, 0.15 m, is the top's lean in the mean wind for a tree of size 1. A tree's own sway and the
      gusts go on top: 0.18 m was the most over the points the test samples, and the culling allows 0.59. Branches
      stir by 5 cm within 30 m of the camera and not at all past 60.
    - **The things' own swings** go a whole number of times into a 64 s clock, so its wrap is not seen.
    - **The first lean was half what its setting said,** a stray ½ in the shader and in the bound alike, so the two
      agreed. The test that asks for a visible lean found it.
20. **What the wind costs,** medians from an IL2CPP development build at 1080p on an RTX 3060 Ti, the wind switched on
    and off every 50 frames inside one build of the world, six views a scene:

    | GPU, ms | Earth | small planet | ring | narrow ring | terrarium | limit |
    |---|---|---|---|---|---|---|
    | the wind, three open views | 0.03–0.21 | 0.02–0.16 | −0.06–0.07 | −0.03–0.07 | −0.15–−0.05 | |
    | the wind, in forest and wood | 0.25–0.53 | 0.21–0.25 | 0.03–0.14 | 0.11–0.24 | 0.08–0.19 | |
    | trees, grass and wind together, dearest view | 4.2 | 2.9 | 2.5 | 3.8 | 2.4 | 7 |

    Under about 0.15 ms is noise, as the negative ones show. The dearest view for trees, M7e's with the sun behind the
    camera on the narrow ring, is still step 6's to measure. All content takes 0.18–0.42 ms of main thread with the
    wind and the same without, to 0.03. On Earth `TerrainRoot.Update` read up to 0.12 ms more with the wind on,
    though it runs the same code either way; the other scenes showed at most 0.05. Not explained.
21. **The third look:** the user judged the wind right in play, 2026-12-31, with nothing changed. The levers are
    `Strength`, `GrassBend`, `TreeLean` and `Speed` on `Wind.asset`, all taken up during play.
22. **Step 4, the colliders, as built.** `TerrainSolids` makes them from `SolidThing`s, each worked out as the shaders
    place the tree or rock. `SolidMeshJob` makes a chunk's one mesh and `SolidPickJob` picks the next chunk. H6 stands,
    but for these:
    - **The pool is 320 colliders, not 192.** At 96 m the terrarium's forest filled 192 standing still, and Earth's
      took 180. The fullest view since is the narrow ring's wood, 291. When none is free, the farthest chunk gives its
      collider up to a waiting one over 4 m nearer.
    - **How near the drawn thing it is.** Rays at trunks land 9 mm off in the mean and at rocks 15 mm. Of 957 rays
      that meet a drawn boulder, 923 meet its collider, and none meets the collider alone. The baked trunk
      radii are 6 mm off the mesh in the mean and 44 mm at worst.
    - **The settings:** `SolidRange` 96 and `SolidFrom` 0.6 on `ScatterSettings`, `SolidTrunks` on `ForestSettings`.
23. **What they cost,** medians of the main thread from an IL2CPP development build at 1080p, in ms:

    | | Earth | small planet | ring | narrow ring | terrarium | limit |
    |---|---|---|---|---|---|---|
    | all content, settled in forest | 0.31 | 0.30 | 0.37 | 0.29 | 0.30 | 0.5 |
    | the colliders' own, settled | 0.007 | 0.006 | 0.006 | 0.005 | 0.007 | |
    | all content, 200 m/s at 50 m | 0.43–0.44 | 0.34–0.35 | 0.48–0.49 | 0.34–0.35 | 0.46 | 0.5 |
    | the colliders' own in that flight | 0.068 | 0.047 | 0.070 | 0.060 | 0.051 | 0.1 with grass |
    | their 99th percentile there | 0.42–0.53 | 0.17–0.21 | 0.34–0.41 | 0.23–0.43 | 0.16–0.17 | |
    | chunks solid, standing in forest | 180 | 153 | 130 | 202 | 208 | 320 |

    - **The dearest settled view** is the small planet's open ground, 0.40, and it is that without the
      colliders too.
    - **The ring has almost nothing left** in the fast flight. Step 6 measures it again.
    - **Single frames** go over: the worst was 11 ms, once, on the narrow ring, and 1–2 ms elsewhere.
    - **In that flight something in range is waiting nearly all the time,** as H6 expected. Driving at 20 m/s it is
      10–15% of the frames, and 76% on the narrow ring, whose wood is the fullest.
24. **The NavMesh, and the cause of M6d's 0.3 s frames.** Each collider is a Not Walkable source, and over 89 paths
    through a stand none came nearer than 0.62 m to a trunk's middle, against 0.00 without them.
    - **A boulder is hollow,** and a NavMesh had a place to stand inside one of two over 3 m. So each over 2.5 m has a
      box inside it that nothing can stand in.
    - **The 0.3 s frames were the NavMesh build's own tiles.** A tile is one job, 256 voxels across by default. On bare
      ground its detail mesh took over 0.3 s, three of them held all three workers, and the frame waited for a worker
      to cull with. The Profiler shows that in each of the four longest frames. They came with no rebase
      and no trunk.
    - **The cure is smaller tiles,** 64 voxels, and a worker left free (`TerrainNavMesh.TileSize` and `MaxWorkers`).
      Driving at 20 m/s on Earth for 12 s a run:

      | | longest frame | 99th percentile | a build | builds landed |
      |---|---|---|---|---|
      | bare ground, as it was | 318, 330 ms | 41, 45 ms | 1.3 s | 9 |
      | bare ground, now (three runs) | 28, 35, 82 ms | 14–16 ms | 0.11 s | 47 |
      | with trunks, as it was | 54, 63 ms | 21, 25 ms | 0.18 s | 47 |
      | with trunks, now | 39, 110 ms | 16, 21 ms | 0.16 s | 46–47 |
      | with trunks and 23 rebases, now | 33, 236 ms | 17, 44 ms | 0.33 s | 35–37 |

    - **What is left.** The 236 ms frame was one of two bursts of slow frames in that run, and did not come back in the
      next. A run with rebases and no NavMesh had such a burst too, 217 ms at worst. So it is probably not the
      NavMesh. The cause is not known.
25. **Walking, as built.** `TerrainWalker` moves the capsule; F6 on `TopologyFlyCamera`. In a build, by real keys, it
    went 95–101 m in 25 s in a forest and in the open of each of the five scenes, its feet never more than 0.13 m under
    `HeightAt`, which is finer than the mesh it stands on.
    - **Getting out.** F6 over a tree or a boulder would stand one inside it, and so can a collider that arrives late.
      Whoever is inside a trunk is put beside it, and inside a boulder on top of it.
    - **Three faults the build's walks showed,** each a jolt at 20–46 m/s. A trunk leaning overhead was taken for one
      stood inside of. A step up onto a trunk's flared foot was taken, and then slid off. And the slide from ground too
      steep to stand on began a whole step down. All are gone: nothing over 8 m/s, a run or a
      fall downhill, in the same ten walks.
    - **A fourth, found in review:** the slide down too steep ground went by the frame rate, 3.0 m/s at 60 frames a
      second, 1.9 at 120 and none at 240. It is about 4 at any now.
    - **Crowns are not solid,** and young pines' lowest branches hang at head height. One walks through them.
26. **For the user's walk.** Nothing is tuned by eye yet: the speeds, the 1.7 m, the step of a boulder one may climb.
27. **Step 5, the camera's speed (K8), as built.** `LowSpeedLimit` on `TopologyFlyCamera`, 200 m/s in the stress scenes
    and the sandbox, 150 on the narrow ring, and 0, no limit, in `SampleScene`. It holds to 500 m up and rises with the
    square of the height from there. The wheel and sprint do not pass it.
    - **What it goes by** is `LodSelector.Reach`: the nearest the camera has come to ground still drawn coarse, as a
      share of the distance it should have turned finer at. That means the same at every depth, so it is one number.
      Under 0.7 the limit falls, to a tenth at 0.3, within 0.2 s, and it comes back over 1.5 s.
    - **Measured** in an IL2CPP development build at 1080p, flying level 50 m over a forest, asked for 1,000 m/s, 10 s each:

      | | Earth | small planet | ring | narrow ring | terrarium |
      |---|---|---|---|---|---|
      | the speed it settles at, median | 108 m/s | 144 | 115 | 127 | 188 |
      | its 5th and 95th percentiles | 99, 117 | 138, 151 | 99, 127 | 125, 129 | 182, 192 |
      | `Reach`, median and 1st percentile | 0.53, 0.48 | 0.60, 0.56 | 0.57, 0.46 | 0.65, 0.61 | 0.72, 0.63 |
      | `Reach` at a fixed 200 m/s | 0.21, 0.06 | 0.42, 0.34 | 0.35, 0.00 | 0.25, 0.17 | 0.70, 0.58 |

      So a fixed 200 m/s was too fast for the finest ground in every scene but the terrarium. Amendment 25 of M7e found it
      slow enough by the trees, which a coarser depth carries.
28. **The controls, the user's,** 2027-01-01. E and Q go up and down, as they did. Flying into the ground, or into water
    shallow enough to wade, stands the camera on it. Holding jump for 0.35 s takes off, and it climbs while held. A gamepad
    flies and walks it: left stick to move, held in to sprint, right stick to look, bumpers up and down, A to jump.
    - **It could not get low enough to land** on a coast: it was kept 16 m above the sea's level everywhere, over dry land
      too. Now that holds over water alone, and comes down with the waves the depth there can raise.
    - **Taking off it rises 1.5 m by itself,** F6 included, or it would land again at once. Jump held since before it
      landed does not count.
    - Checked in a build through a virtual gamepad and keyboard, on Earth, in a forest and in the open.
29. **The white pines' needles (2027-01-01).** The user found the pines rough and low poly close up, and suggested bevels,
    scalloped edges or cards with a picture. Close up each cushion of foliage, about a metre across, reads as one broad
    leaf, and a smoother or scalloped edge only makes a better leaf. So near the camera it is not drawn at all: it draws
    in to nothing, and a bunch of cards with a picture of a spray of needles grows in its place.
    - **The tile is as it was,** its canopy table, `OwnShade`, widening and shadows with it. `ForestNeedles.Measure` finds the
      7,121 cushions in the mesh at load, as the pieces that hang together. Nothing is baked.
    - **By distance.** `ForestSettings.NeedleReach`, 45 m. A cushion and its needles change places over the last two fifths,
      by where the cushion's middle is, in both shaders (`SonomaNeedlesThere`). Nearer, a bunch thins from 26 cards to 16 and
      9, one card at a time, and those left widen. So nothing switches.
    - **`ForestNeedleJob`** picks the cushions in view, nearest trees first, and one indirect call draws them. They go with
      the wind and the ground's morph as the trees do, through `SonomaPlaceTree`. They receive shadows and cast none.
    - **After the occlusion and before the sea,** as the grass is, and for its reason. Edges are the multisampling's.
    - **The picture** is made by Tools > Sonoma > Make Needles (`NeedleMaker`), 1024², and averages 1 where there are needles,
      so the tone stays the biome's: a forest comes out at most 5% darker than with the cushions.
    - **Tried first:** a dark core left behind the needles, at 0.6 and at 0.3 of the cushion. It showed as a smooth slab
      through every gap. And fuller sprays with fewer cards, which from 15 m looked like oak leaves.
    - **The finest level now ends at 18 m, not 30.** All it still shows there is its branches.
    - **The shadow map must not take its trees from the first two levels,** whose cushions are gone close up, so
      `TerrainForest` holds `ShadowLevel` to the third or later where there are needles.
    - **Measured** in Editor play mode at 1080p with 4x multisampling, by switching within one world and taking the
      frame without trees from the frame with them. It is not a build, so compare the two rows, not either with amendment
      29 of M7e. Narrow ring, GPU ms of the forest in four views:

      | | eyes at 1.7 m, three ways round | 6 m up |
      |---|---|---|
      | before | 4.6, 4.5, 4.3 | 3.9 |
      | with needles, and the finest level to 18 m | 5.1, 5.4, 5.2 | 5.6 |

      On Earth the needles are 0.6 to 1.3 ms, and ending the finest level sooner gave back about 0.2. Picking
      the cushions takes 0.14 to 0.23 ms of the main thread, for 6,000 to 11,000 of them. Owed: a build's figures.
    - **If it is too much,** lower `NeedleReach` first: 35 m saves about 0.2 ms on Earth. Tree and grass density were left alone.
    - **Left as they were:** the trunks and branches, which were still smooth tubes (amendment 30).
30. **Bark (2027-01-02).** The user judged the needles good, and that the trunks and branches now need some texture too.
    - **The mapping is made at load** (`ForestBark.Wrap`), as the cushions are found, so the tile is as it was. The stems are
      tubes of seven sides and the branches of three, and the tile's two UVs are spent on other things. A tube's normals point
      straight out from its middle, which gives the way round it, and a whole number of widths goes round each. The finest
      level's tubes get twice the sides.
    - **A stem's bark stays put as its tree changes level.** Up the stem it goes by height alone, and its size is taken from
      the ring at half a metre, which both levels have. Fitting the plates to the stem as it narrows would look a little better
      high up, and would slide at every swap, because the levels' rings are at different heights.
    - **The picture** is made by Tools > Sonoma > Make Bark (`BarkMaker`), 0.9 m of bark by 1.8, as 1024 x 2048: long
      plates, furrows that come and go, and thin scales over them. It holds the slope and a share of the tile's own colour that
      averages 1, so the trees keep their colour. Nothing is downloaded.
    - **Lit at the fragment, and bark alone.** Foliage is lit at its vertices, as it was. In the shade, where there is no
      sun to show a slope, the sky's light does, as coming from up the stem.
    - **Out to 50 m** (`ForestSettings.BarkReach`), fading over the further half. The second level's branches are flat strips
      and have none, which from 18 m does not show.
    - **Measured** in the Editor as in amendment 29, switched on and off within one run, at 1080p in dense forest, in four
      views on Earth and three on the narrow ring (the run stalled before its fourth). Bark adds 0.2 ms of GPU on average. By
      view it read from -0.3 to 0.9 ms, which is the noise of the method, another Editor being open on the same GPU. Main
      thread: no difference seen. Owed with the needles': a build's figures.


## M7h — The look as a whole

In outline, from the user's notes of 2026-12-31: the picture looks flat; and from space the day side looks washed out
and the night side oversaturated, where it should look more like Earth. It comes after M7g because it is judged on
finished scenes. In this order, since each changes what the next is tuned on.

**1. Relief in the ground's light.** Valleys are lit like ridges. Screen-space occlusion sees 0.3 m and cannot help
there. The tint planned in `Docs/Atmosphere_Plan.md` ("Separate task — an ambient-occlusion tint on the ground") can.

**2. Earth from space.** Both faults show in a rough calculation from Earth's shipped settings, looking straight
down through the air, before tonemapping. It has single scattering only, and was not checked against a picture.
Saturation is 0 for grey and 1 for a pure colour:

| ground | its own | by day, sun overhead | by night |
|---|---|---|---|
| grassland | 0.42 | **0.15** | 0.50 |
| desert | 0.45 | 0.21 | 0.55 |
| rainforest | 0.48 | 0.55, but blue | 0.67 |

- **By day the haze is too strong.** By itself it is a (0.18, 0.38, 0.63) sky blue over everything. The settings
  scatter 1.5 times as much blue as the real air, and `SkyIntensity` multiplies that by 1.37. Both were tuned for a
  blue sky from the ground, where they look right. Setting `SkyIntensity` to 1 barely helps.
- **By night nothing takes the colour away.** The night ambient lights the ground evenly in full colour, with no haze
  over it. It is there so that one can see at night on the ground, and from space it should hardly show.
- **So both want to change with the camera's height,** and not everywhere: the sky seen from the ground, tuned by eye
  with the user, stays as it is. Levers, to be tried on pictures side by side with photographs of Earth:
  - the strength of the haze as seen from above the air;
  - the night ambient, fading as the camera climbs, and greyer where it is dim, as eyes see;
  - exposure and contrast by height, since one exposure now serves the ground at noon and a whole planet.
- **The biomes' colours come last,** if the rest is not enough. M7g works its soil out from them, so a change there
  carries through, but the plants' own colours would want another look.
- **What this cannot give is clouds,** which cover about two thirds of the real Earth and are much of how it looks
  from space. They would be a part of their own, and are not planned.
- **All the worlds share the model.** Each has its own settings, so Earth is tuned first and the others are checked.
  The tests that hold the shader to `AtmosphereModel` have to hold with whatever is added.

**3. Post effects.** Colour grading, exposure, light shafts and depth of field, tuned once, from the ground and from
orbit.

**Done when** the user judges Earth from orbit, by day and by night, to look like Earth, the view from the ground has
lost nothing, and hills read as hills at noon.

---

## Requests to the tile generator

| request | needed by | state |
|---|---|---|
| R1 tree identity, R2 trunk sink | M7a | done |
| R5 a library of (key, seed) pairs at a set cell size | — | not needed: M7e places, turns and sizes each tree itself (F2) |
| R4 far-field curves over density | M7f | not needed while M7f is skipped. M7e bakes the cover and colour itself (F5) |
| R6 trees jittered past the cell's and the tile's edge, to hide the grid | — | not needed, for the same reason; never sent |
| R3 a sidecar per tile | — | not needed: M7g measures the trunks from the tile itself (H6) |

## Risks

| risk | containment |
|---|---|
| Trees float or slide on the drawn ground | M7a measures exactly this, before anything depends on it |
| Content slows generation, which is already behind in fast flight | Its own jobs, behind the chunks'; 10% limit; measured in flight in every part |
| M7b's retune moves pins repeatedly | Settle climate and amplitudes on images first, and pin once |
| The hand-over at the trees' edge shows | Its own part, with colour landing first. Falling back to colour alone still gives forests from the air |
| Overdraw in dense forest | Measured in M7a at the worst view; the cut-off is the lever |
| Texture work is open-ended | Four materials first on `EarthStress`; the rest once those look right |

## Out of scope

- Broadleaf and rainforest trees, and any species but the two pines (D2).
- Lakes and rivers above sea level, and the terrain's ambient occlusion tint, which is its own task
  (`Docs/Atmosphere_Plan.md`).
- Cutting trees, or anything else that changes content at runtime.
- Animals, settlements and roads.
