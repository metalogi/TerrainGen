# M6 — Collision, Tooling, Polish: Plan

`SonomaRevisedPlan.md` §5 lists M6 as one milestone. It is several pieces of unrelated work, so it
lands in parts, each its own branch, in this order:

| part | what | why here |
|---|---|---|
| **M6a** | The frame budget: the fixes M4's profiler pass called for | Everything after it (colliders, the overlay, forests in M7) adds main-thread work to a frame already three times over budget |
| **M6b** | Debug overlay | Resident, in-flight and per-depth counts, upload time, LOD freeze, jump-to-coordinate, force-regenerate |
| **M6c** | Colliders at the finest depths, through `Physics.BakeMesh` jobs; a NavMesh surface hook | Needs M6a's headroom: a bake is per chunk, on the finest depths, where the churn is |
| **M6d** | A heightmap cache for revisited nodes | Measure first: generation runs on workers, and throughput follows the frame rate, which M6a moves |
| **M6e** | The macro build's startup cost | A one-off pause, not frame time; measure it in a build first |

Two items stay optional: 2:1 balancing (§6's risk table) and chunk throughput in a fast low flight
(CLAUDE.md, Performance Targets), which M6a's measurements will say more about. `ocean-c` follows M6
and changes the selector and the scheduler again, so M6a should leave the node state easy to extend
with a predicted kind.

This document plans M6a in detail. The others get their sections when they start.

---

## M6a — The frame budget

### What was measured

`Docs/M4_FloatingOrigin_Plan.md`, amendment 25, on 2026-10-17: a Mono development build of
`EarthStress`, the last 2,000 frames of a descent from orbit. `TerrainRoot.Update` ran at a median
5.85 ms (p99 8.17), over 2 ms in every frame, and 5.83 ms in frames with no job running, so the cost
is selection, not generation. About 98% of it was the terrain's own C#, with no marker inside it. It
allocated 2.49 MB in 26,899 allocations, about six per chunk built.

Much has changed since: the ocean, the flattened LOD world, the per-chunk skirts and the planets at
`SplitFactor` 4, whose worst-case working sets are now 8,222 on Earth against M4's 5,118. The walk
is linear in the working set, so it is probably slower now, not faster. The first job is to know.

### Ground rules

- **Selection does not change.** Every step keeps the wanted set, the split decisions, the
  visibility and the eviction order bit-identical. No pinned working-set count may move, and
  `EarthReplicaWantsWhatTheSelectorWants` keeps holding the replica to the real selector.
- **The frame path stays allocation-free.** `SelectorDoesNotAllocatePerFrame` keeps passing.
- **Measure each step** with Tools → Sonoma → Export Profiler Capture, in a development build, and
  record the numbers in this document's amendments.

### Steps

1. **Markers.** Profiler markers inside `TerrainRoot.Update`: the shader-globals push; in
   `LodSelector.Run` the descent, the release, the eviction, the visibility assignment and its
   application; in `GenerationScheduler.Update` the scheduling and the collection, around the
   existing `GenerationScheduler.Upload`. The exporter's summary reports each phase's mean and worst
   a frame, so one capture attributes the cost. Nothing else changes, so the capture taken here is
   the baseline every later step is measured against.

2. **Cache each node's bounding sphere.** `LodMath.NodeDistance` evaluates the surface frame at
   the node's centre and four corner points for `NodeWorldSize`, every frame, for every node, and
   again for each child `Preload` considers. None of it depends on the camera. Split it into
   `LodMath.NodeSphere(surface, root, node, minHeight, maxHeight, vertical)`, returning the centre
   and radius, and `LodMath.SphereDistance(sphere, camera)`, and keep `NodeDistance` as their
   composition so `WorkingSetTests` and the selector still share one piece of arithmetic. The
   expressions stay as they are, float height sum included, so the distance is the same bits.
   - The selector stores the sphere in the node's state, computes it when the node is created and
     again in `OnChunkReady`, when its heights arrive, and per frame takes only the distance.
   - Spheres are in absolute world space, so a rebase does not touch them.
   - A new test holds every cached distance to `LodMath.NodeDistance` to the bit, over a session
     with chunks arriving and nodes evicted.

3. **Cut the per-node hash traffic.** About ten dictionary and set operations per node per frame:
   `_wanted.Add`, the `TryGetValue` and write-back of the struct `NodeState` in `Want` and again in
   `Descend`, `_frameSplit`, `_visibleNow` and the two-set difference in `ApplyVisibility`, and the
   scheduler's own `_wanted`.
   - Hold each node's state in a pooled class record, so one lookup a visit returns a reference and
     nothing is written back. Records are recycled through a free list, so a new node allocates only
     while the pool grows, as `ChunkPool` does.
   - A frame stamp on the record replaces `_wanted`: `ReleaseUnwanted` walks the records and drops
     those not stamped this frame, with no probe.
   - Stamps replace `_frameSplit` and the visible sets too; `ApplyVisibility` walks a list of last
     frame's visible records and this frame's.
   - The scheduler's wanted set stays for now: it is touched only for nodes not yet resident.
   - The eviction order is the furthest-first drain it is now, from the same cached distance.

4. **Allocation-free uploads.** `ChunkMeshBuffers.VertexAttributes()` is already built once, since
   `ocean-a`'s S1. What is left:
   - `Upload` names each chunk with an interpolated string that boxes four ints. Name it only in the
     Editor.
   - Attribute whatever remains with the exporter's allocation-site table.
   - Consider pre-warming `ChunkPool` to the resident budget at startup, since its growth allocates
     through `AddComponent`, and price that against startup time and memory.

5. **Re-measure, on IL2CPP as well as Mono.** The same descent as amendment 25, and a hover low over
   Earth's coast, where the working set is largest. If the walk is still over budget, the next step
   is a Burst selection pass over flat `NodeId`-keyed arrays, planned then, against these numbers.

### Definition of done

- The markers attribute `TerrainRoot.Update`'s time, and the baseline capture is recorded.
- Steps 2–4 are in, with every pinned count unchanged and every test green in the Editor.
- `TerrainRoot.Update` is re-measured on Mono and IL2CPP development builds, and the figures and the
  decision on a Burst pass are recorded here.
- `CLAUDE.md`'s Performance Targets say what was measured.

The 2 ms budget itself is not in the definition of done, because whether steps 2–4 reach it is what
step 5 finds out.

---

## Amendments from implementing M6a

1. **The branch.** `m6-frame-budget` is cut from `main` at 0d708b8, G2's merge.

2. **Step 1, the markers, is in; the baseline capture is not yet taken.** Eight markers: in
   `TerrainRoot.Update`, `TerrainRoot.PushShaderGlobals`, `LodSelector.Run` and
   `GenerationScheduler.Update`; inside `Run`, `LodSelector.Descend` (which includes `Preload` and
   the scheduler's re-pricing it calls), `ReleaseUnwanted`, `EvictToBudget` (with the kind tally),
   `AssignVisible` and `ApplyVisibility`; inside `Update`, `GenerationScheduler.ScheduleWork` and
   `CollectResults`, which encloses the existing `Upload`. The exporter's summary lists every marker
   with one of those prefixes, by its mean over the whole capture and its share of
   `TerrainRoot.Update`'s. No test covers the markers: a `ProfilerRecorder` reads a completed frame,
   and an EditMode test does not complete one. `SelectorDoesNotAllocatePerFrame` covers that they
   allocate nothing. The baseline is a development build of `EarthStress`, the descent from orbit
   amendment 25 measured, exported with the Profiler's frame count raised above 2,000.

3. **Step 2, the cached spheres, is in.** `LodMath.Sphere` returns a `NodeSphere`, centre and radius,
   by the expressions `NodeDistance` used; `LodMath.SphereDistance` is the clamped distance to it;
   and `NodeDistance` is the two composed, so `LodVerticalTests`' frozen copy still holds it to the
   bit. `LodSelector.NodeState` carries the sphere. `Want` computes it for a new node, unpadded, and
   `OnChunkReady` again with the chunk's heights. `Want` now returns the state with this frame's
   distance, so `Descend` reads it rather than looking the node up a second time, and `Preload`
   measures nothing itself. `LodSelectorTests.CachedSpheresGiveTheFreshDistance` flies 600 frames
   across a tile, down and back up, and after each `Run` holds every wanted node's distance to a
   fresh `LodMath.NodeDistance` from its current heights, and after each scheduler update its
   sphere. It also asserts that some nodes had relief and that some were released and wanted again.
   On the first run it checked 46,840 distances, with 36 releases and 20 re-creations. Leaving the
   sphere unrefreshed in `OnChunkReady` fails it on the first chunk to land, the root at frame 0.
   The frame cost is not yet measured; the baseline capture comes first.

4. **Step 3, the hash traffic, is in.** `LodSelector.NodeState` is a sealed class, pooled through a
   free stack: `Forget` pushes a record and `Want` pops one for a new node, with every field reset.
   The dictionary keyed on `NodeId` stays, and with it one lookup a node in `Want` and one in
   `AssignVisible`. Its sequence of inserts and removes is unchanged, so its iteration order, which
   decides the release order and ties in eviction, is too. Everything else per node is gone:
   - **The sets.** `_wanted`, `_frameSplit` and `_visibleNow` are frame stamps on the record
     (`WantedFrame`, `SplitFrame`, `VisibleFrame`), against a frame number `Run` advances.
   - **The write-backs.** `Want`, `Descend`, `Collapse` and `OnChunkReady` change the record in
     place.
   - **The visible sets.** They are two lists of records. `ApplyVisibility` walks last frame's
     list and this frame's rather than taking two set differences. A `Shown` flag stands for
     membership of the old `_visiblePrev`, which lost a node when it was forgotten or its chunk was
     replaced; `Forget` and `OnChunkReady` now clear the flag instead.
   - **Forgotten records in the old list.** A record forgotten in a frame may still be in last
     frame's list when `ApplyVisibility` walks it, and is skipped by an `Alive` flag. Nothing takes
     it from the pool before then, because `Want` runs only in the descent, before any `Forget`.
   - **Eviction.** Its candidates are records, so the furthest-first drain reads their distances
     without lookups.

   The scheduler's wanted set stays, as planned.
   - **The guard.** `ReferenceSelector`, in the tests, is the selector as step 2 left it (ed4eb98),
     struct states and sets included, with its side effects taken out. It listens to the same
     scheduler as the real one. `LodSelectorTests.SelectionMatchesTheReferenceSelector` runs both
     over the flight, with no budget and with a budget of 40 that binds. After every `Run` and every
     scheduler update it holds them to the same nodes in the same dictionary order, the same states
     to the bit, the same visible set, and every resident chunk active exactly where the reference
     says visible.
   - **Jumps.** The flight now jumps, low, every fourth stretch of 50 frames. That is the only way
     to create a node already inside its split distance, or to forget one that split the frame
     before. In smooth flight a recycled record's `HasChildren` is overwritten before anything reads
     it. On the original single tile not even a jump reaches it, because the root splits from
     anywhere on the tile and so no split node is ever forgotten. The comparison therefore runs on a
     row of eight tiles and jumps to the last one, from which the first tile's root is beyond its
     preload distance.
   - **Mutations.** Not resetting `HasChildren` in `Acquire` fails the comparison on both budgets,
     at the jump back. `Collapse` leaving the parent's split stamp fails it under the budget, at
     frame 5; `EvictionTakesCompleteSiblingGroups`, which checks only residency, passes it.
   - **Counts.** In the full suite the two runs compared 225,128 and 215,088 node states, of which
     98,878 and 48,360 were hidden chunks, with working sets of up to 264. All 294 EditMode tests
     pass in the Editor.
   - **Not yet measured.** The frame cost, as for step 2.
