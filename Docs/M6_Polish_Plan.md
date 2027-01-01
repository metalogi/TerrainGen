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

5. **Step 4, the uploads, is in, and the allocation test was measuring nothing.**
   - **The counter.** `SelectorDoesNotAllocatePerFrame` had read
     `GC.GetAllocatedBytesForCurrentThread` since M3a. Under the Editor's Mono that counter does
     not move: a thousand 1 KB arrays read as 0 bytes, and so did a thousand interpolated strings.
     The test could not fail. The Profiler's `GC.Alloc` marker, through a `Recorder` filtered to
     the main thread, counts them: 1,000 for the arrays and none for plain arithmetic. That is what
     the Test Framework's `Is.Not.AllocatingGCMemory()` reads. `GcAllocations.Count`, in the
     tests, wraps it, and both allocation tests use it. `SelectorDoesNotAllocatePerFrame` passes
     on it, so the selector really is allocation-free.
   - **The name.** `GenerationScheduler.NameChunks` gates `Upload`'s chunk name, and defaults to
     `Application.isEditor`, so a build leaves every chunk `ChunkPool`'s "Chunk". Each name was six
     allocations: four boxed ints, the format's argument array and the string.
   - **The test.** `LodSelectorTests.FramesDoNotAllocateOnceThePoolIsWarm` flies the jump flight
     on eight tiles once to warm everything, then twice more, counting each whole frame, the
     selection and the scheduler's update. A frame in which the pool grew is left out; none did.
     - Without names, 1,200 frames and 1,609 uploads made 0 allocations. The rest of the upload
       path allocates nothing: the native arrays, `AllocateWritableMeshData`,
       `ApplyAndDisposeWritableMeshData`, the materials, the bounds and the rebase.
     - With names, 1,611 uploads made 9,666 allocations, exactly six an upload, so the test sees
       the uploads.
     - Six a chunk built is M4's figure, "about six per chunk built": on a warm pool the name was
       all of it. M4's descent also grew the pool, and its count is a total, so how its 26,899
       allocations divide between the two is for the re-measurement to say.
   - **Pre-warming the pool, priced and deferred.** A chunk the pool creates costs 57 µs and 7.0
     allocations in the Editor: the GameObject, its components, the mesh and their managed
     wrappers. Reusing one costs 3.7 µs and none, measured over 2,000 chunks at R 33. Creating
     Earth's budget of 9,400 at startup would cost about half a second there, and would take the
     growth allocations out of a session's first descent only, since a pool never shrinks. Whether
     that is worth it depends on whether the descent's GC spikes show in a build at all, so it
     waits for step 5's measurements.

6. **The first Mono capture held only the bottom of the descent, so the terrain now logs every
   frame itself.**
   - **The capture.** A Mono development build of `EarthStress`, 2026-11-28. The session was a 116 s
     descent from orbit with 5 rebases, and its working set peaked at 6,938 chunks against a budget
     of 9,400. The Profiler keeps at most 2,000 frames, about 10 s at these frame rates, so the
     export held 340 frames of generation finishing near the ground and 1,660 of a settled tree.
     - **Settled.** `TerrainRoot.Update` ran at a median of 1.83 ms. The 0.27 µs a chunk first
       recorded here divided that by the session's peak, which these frames did not hold
       (amendment 7). M4's 5.85 ms at about 4,400 chunks was 1.33 µs a chunk.
     - **While generating.** A mean of 3.32 ms, p99 4.7, worst 15.8.
     - **The phases.** Mean milliseconds a frame: `Descend` 1.03, `AssignVisible` 0.52,
       `EvictToBudget` 0.24, `ReleaseUnwanted` 0.20, the scheduler 0.05. `EvictToBudget` pays its
       0.24 under budget, in `CountResident`'s pass over every node with Unity's overloaded
       `chunk == null`.
     - **Allocations.** None in any frame but one, 32.8 KB when `ReleaseUnwanted`'s scratch list
       grew. The four `GC.Collect`s, 1.4 ms each, came from `TopologyFlyCamera.OnGUI`, about
       1.2 KB a frame, and Unity's GUI setup.
     - **Rebases.** The slowest was 2.81 ms over 6,898 chunks, 0.41 µs a chunk.
   - **The frame log.** `TerrainFrameLog` records every frame of a session through
     `ProfilerRecorder`s, which a development player runs without the Profiler attached, and writes
     a CSV and logs a summary when the terrain shuts down. `TerrainRoot.FrameLog` chooses when:
     development players by default, the Editor too with `Always`.
     - **The row.** The main thread's time, every phase step 1 marked, the uploads and rebases with
       their counts, the main thread's GC, the wanted, resident and visible counts and the resident
       kinds, the jobs in flight and queued, and the camera's altitude and clearance.
     - **The table.** `FrameLogTable` holds 120,000 rows by default, preallocated, so recording
       allocates nothing. It is pure, and `FrameLogTableTests` holds its CSV and its summary.
     - **Timing.** A recorder reads the last completed frame, so each `Update` records the one
       before, with the state that frame left. The first is skipped: it is `Start`'s, with the
       macro build.
     - **Where it writes.** `persistentDataPath/FrameLogs`, beside `Player.log`; in the Editor,
       `Logs/FrameLogs`.
     - **What it leaves out.** The jobs' worker time, which needs each job's exact marker name
       under Burst. `ProfilerCaptureExport` still reads that from a capture.
     - **The check.** A 12 s Editor session of `EarthStress` recorded 1,016 frames, with 1,218
       uploads for the 1,218 chunks built. All 300 EditMode tests pass in the Editor.
   - **Next.** Step 5 measures a descent and a coast hover in Mono and IL2CPP development builds,
     from the frame log, with the Profiler disconnected. Attached, the Profiler cost 0.8 ms a frame
     in `Profiler.FlushMemoryCounters` alone.

7. **The first frame-log run: a Mono descent, and the selector at twice the cost the capture
   measured.**
   - **The run.** A Mono development build of `EarthStress`, 2026-11-28, from e08489d. The Profiler
     autoconnected (Autoconnect Profiler is on in the build settings) but its buffer kept the
     Editor's frames, so it was not recording the player. The session ran 113 s and 25,936 frames:
     45 s parked in orbit, a descent from 55 s to about 90 s, and 25 s parked 16 m up. It had 6
     rebases, and the working set peaked at 6,934 against a budget of 9,400.
   - **Over 5 s windows.** The terrain's time a frame, its mean in each window:

     | time | altitude | wanted | uploads | terrain ms | frames over 2 ms |
     |---|---|---|---|---|---|
     | 5–45 s | orbit | 1,218 | 0 | 0.44–0.50 | 0% |
     | 55 s | 62 km | 3,358 | 1,769 | 1.24 | 5% |
     | 60 s | 11 km | 4,962 | 2,241 | 2.62 | 94% |
     | 70 s | 1.2 km | 6,222 | 2,134 | 3.90 | 100% |
     | 80 s | 155 m | 6,874 | 1,937 | 4.66 | 100% |
     | 90–110 s | 16–22 m | 6,900 | 264 → 0 | 3.4–4.5 | 100% |

     Every frame below about 10 km is over the budget, and it stays over once generation stops,
     so the cost is the selection over the working set, not generation. `GenerationScheduler.Update`
     is a median 0.003 ms a frame.
   - **Settled at the ground.** Over the last 2,000 frames the terrain's time was a median 3.54 ms,
     p99 6.58. The phases' means were `Descend` 1.87, `AssignVisible` 1.04, `EvictToBudget` 0.43,
     `ReleaseUnwanted` 0.31 and `ApplyVisibility` 0.07, with 6,913 nodes wanted and 5,186 visible.
     The main thread took 9.1 ms a frame.
   - **Against amendment 6's capture.** That capture ran the same steps, with the tree taken to
     be settled at 6,938, and measured `Descend` 1.03, `AssignVisible` 0.52, `EvictToBudget` 0.24 and
     `ReleaseUnwanted` 0.20, and a median of 1.83 ms. Every phase is 1.6–2.0 times that here.
     - **Rebases are no slower.** The slowest took 2.51 ms over 6,274 chunks, 0.40 µs a chunk,
       against 0.41. A rebase is mostly native `Transform` writes, and the selector's phases are
       managed code.
     - **Not script debugging.** The build's `boot.config` has `player-connection-debug=0`, and the
       player connection reports the same flags as the earlier run.
     - **The frame log's own cost?** It runs outside the markers it reads, and nothing it does is
       inside `Descend`. Its 15.6 MB table holds no references, so the GC should not scan it.
     - **Not the frame log either.** The same descent and hover, rebuilt with `FrameLog` off and the
       Profiler recording, measured the same over its last 2,000 frames, parked at the ground:
       `TerrainRoot.Update` a median 3.52 ms, p99 5.09, every frame over 2 ms; `Descend` 1.79,
       `AssignVisible` 1.00, `EvictToBudget` 0.41, `ReleaseUnwanted` 0.31. The main thread took
       7.2 ms a frame, 0.82 of it `Profiler.FlushMemoryCounters`. Its 6 rebases peaked at 2.60 ms
       over 6,922 chunks, and its working set at 6,930.
     - **So amendment 6's capture was not of this tree.** Its frame took a median 4.69 ms on the
       main thread against 7.2 here, so it was drawing less, and an export holds no chunk counts.
       The 6,938 it was divided by is the session's peak, not the count in its last 2,000 frames.
       Its 0.27 µs a chunk is therefore not a measurement, and the baseline is this one:
       **3.5 ms settled at the ground over 6,900 wanted and 5,200 visible, about 0.5 µs a node**,
       twice the 2 ms budget.
   - **Allocations.** The log counts every main-thread allocation, and finds some in every frame:
     1.5 KB and 6.8 allocations a frame in orbit, which is `TopologyFlyCamera.OnGUI` (amendment 6).
     During the descent it is 3.3–4.7 KB and 15–23 allocations, with the pool's growth on top.
     49.9 MB are in the first frame recorded, at startup.
   - **The summary's settled figure misleads.** It counts orbit's 15,600 frames at 0.45 ms with the
     ground's, so "settled, median 0.46 ms" says nothing about the ground. Read the CSV by time
     or altitude.

8. **IL2CPP takes about a third off the selector, and the terrain is still over budget at the
   ground.**
   - **The run.** An IL2CPP development build of `EarthStress` (Release C++ configuration),
     2026-11-28, the same descent and hover as amendment 7's. `FrameLog` was still Off from the
     rerun, so it wrote no log. The Profiler recorded it, and the export is of its last 2,000 frames,
     parked at the ground, with 188 uploads in 70 of them. The working set peaked at 6,942, and the
     slowest of 6 rebases took 2.26 ms over 6,093 chunks, 0.37 µs a chunk.
   - **Against Mono.** Milliseconds a frame, each over its last 2,000 frames with the Profiler
     recording:

     | | Mono | IL2CPP |
     |---|---|---|
     | `TerrainRoot.Update`, median | 3.52 | 2.55 |
     | p99 | 5.09 | 3.38 |
     | `Descend` | 1.79 | 1.25 |
     | `AssignVisible` | 1.00 | 0.79 |
     | `EvictToBudget` | 0.41 | 0.27 |
     | `ReleaseUnwanted` | 0.31 | 0.20 |
     | the main thread | 7.2 | 6.0 |

     Every frame is over 2 ms in both. The main thread includes the Profiler's
     `FlushMemoryCounters`, 0.83 ms. An export holds no chunk counts, so the IL2CPP frames are
     taken to be the same tree because the descent and the peak were the same.
   - **Allocations.** Two in the frame path, 2,112 bytes, when `ReleaseUnwanted`'s scratch list
     grew, as in amendment 6.
   - **What it means.** IL2CPP is not enough on its own: the terrain has to lose about a fifth
     of its IL2CPP time, and over 40% of its Mono time, to fit the budget. That is the next step's work.
   - **The setting.** `EarthStress`'s `FrameLog` is back on `DevelopmentBuilds`.

9. **Step 6, the passes over the working set: three of the selector's five walks are gone from a
   settled frame.** Amendment 8 found every frame at the ground over budget in IL2CPP too. Before
   planning a Burst pass, this step takes out the walks over every node that a settled frame does
   not need. Selection is unchanged: `SelectionMatchesTheReferenceSelector` holds it to the
   reference, frame by frame.
   - **The visible set comes from the descent.** `AssignVisible` walked the split tree a second
     time, one dictionary lookup a node: 0.79 ms in IL2CPP. `Descend` now appends the visible
     records as it goes, in the order the walk visited them. A node whose children all cover keeps
     theirs. A node that splits without covering cuts its subtree's choices back off and adds
     itself, if it has a chunk. `VisibleFrame` is stamped once the set is final, so a choice cut off
     leaves no stamp. A frame that collapses a group forgets four nodes the descent may have chosen,
     so it gathers the set by the old walk instead. That is rare, and the reference test's budget of
     40 runs it.
   - **The resident tallies are kept, not counted.** `CountResident` walked every node a frame,
     0.27 ms in IL2CPP. The tallies now change where a chunk is taken or let go, in `OnChunkReady`
     and `Forget`. Each record keeps the kind its chunk was counted in by, so it is counted out by
     the same kind. `ResidentCount` is their sum, and it is current after a chunk lands as well as
     after `Run`. The reference test recounts the kinds after every `Run` and every update.
   - **A frame that wants every node releases nothing.** `Want` counts the distinct nodes it sees,
     and when that is `_nodes.Count` the dictionary walk in `ReleaseUnwanted` is skipped. When
     something is unwanted the walk is the one it was, so the release order, and the dictionary's,
     are unchanged.
   - **A reference test for a chunk.** The hot paths test a record's chunk with `ReferenceEquals`.
     Unity's overloaded `==` asks the engine whether the object is alive, a call a node in every
     pass. Chunks are never destroyed during play, only pooled, so the two agree. `Dispose` and
     the test accessors keep the engine's test.
   - **Priority only when queued.** `Want` returns before pricing a node that has a chunk.
   - **What is left.** `Descend`, one lookup and one distance a node, and `ApplyVisibility`, a
     walk over the visible lists. From amendment 8's IL2CPP figures that predicts about 1.4 ms
     at the ground, under the budget, if nothing else moved. It has to be measured.

10. **Step 6 measured: in IL2CPP the terrain is under the budget at the ground, and over it in
    1.3% of a descent's frames.**
    - **The run.** An IL2CPP development build of `EarthStress` with step 6, 2026-11-28, from the
      frame log, the Profiler not recording. The session ran 108 s and 25,846 frames: 45 s parked
      in orbit, the descent from about 45 s to 85 s, and 25 s parked 16 m up. It had 6 rebases, the
      slowest 2.24 ms over 6,327 chunks, and the working set peaked at 6,930.
    - **Settled at the ground.** Over the last 2,000 frames, with 6,878 nodes wanted, 5,160
      visible and no uploads, the terrain's time was a median **0.97 ms**, p99 1.12, max 1.36, against
      amendment 8's 2.55 for IL2CPP. `Descend` was 0.87 ms against 1.25; the code changes in it are the
      reference test for a chunk and pricing only the nodes queued, and amendment 8's run had the
      Profiler recording, which this one did not. `AssignVisible`, now only the stamping, was 0.055
      against 0.79. `ReleaseUnwanted` and `EvictToBudget` were 0.000 against 0.20 and 0.27.
      `ApplyVisibility` was 0.041. That is about 0.14 µs a node. In orbit, at 1,218 nodes, it is
      0.13 ms.
    - **Over 5 s windows.** The descent's frames, its mean in each window:

      | time | altitude | wanted | uploads | terrain ms | frames over 2 ms |
      |---|---|---|---|---|---|
      | 50 s | 267 km | 2,118 | 872 | 0.25 | 0% |
      | 55 s | 25 km | 4,470 | 2,561 | 0.84 | 1.5% |
      | 65 s | 2.0 km | 5,930 | 2,273 | 1.53 | 3.2% |
      | 75 s | 158 m | 6,890 | 2,167 | 1.90 | 18% |
      | 80 s | 35 m | 6,878 | 1,516 | 1.60 | 13% |
      | 85–105 s | 16 m | 6,878 | 200 → 0 | 0.97–1.05 | 0–0.3% |

    - **The frames over 2 ms.** There were 348, 1.3% of the session, all in the descent. On average
      they spent 1.60 ms in `Descend`, with the camera moving fast through the largest working set, and
      0.62 in `GenerationScheduler.Update`, 4.6 uploads a frame. The worst six, 7.5–10.6 ms, are
      single generation spikes: `ScheduleWork` taking 6–9 ms in four, and one `Upload` 6–7 ms in two.
      Those are the next thing to attribute, from a capture, since the frame log has no worker or
      allocation detail.
    - **Mono.** Not yet re-measured with step 6. Mono ran about 1.4 times IL2CPP's cost in
      amendment 8, which would put it near 1.4 ms at the ground.
    - **The main thread.** 8.0 ms a frame at the ground, of which the terrain is now one eighth;
      the rest is rendering 5,160 chunks.
    - **The decision on a Burst pass.** Not needed for the settled tree. The descent's over-budget
      frames are generation spikes and `Descend` under a moving camera, and those come first.

11. **The generation spikes look like the main thread losing its core, not like work.**
    - **How rare.** `ScheduleWork` is a median 0.048 ms while anything is in flight, p99 0.24 and
      p99.9 3.5. It went over 2 ms in 13 frames of 25,846, and `Upload` over 1 ms in 14.
    - **Without work to account for it.** Two of the 13 came after the tree had settled, 2.1 and
      2.3 ms with nothing left queued, so at most a few nodes were scheduled. A schedule is ten
      native allocations, `Mesh.AllocateWritableMeshData` and three job schedules, about 0.05 ms.
      None of the spike frames allocated more than 25 KB on the main thread.
    - **What fits.** `ScheduleWork` ends in `JobHandle.ScheduleBatchedJobs`, which wakes the
      workers, and `Upload` hands a mesh to the render thread. This machine has 4 cores, and Unity
      runs 3 job workers there besides the main and render threads, so when the workers wake the
      operating system can take the main thread off its core for a few milliseconds.
    - **How to tell.** A capture of the busy part of the descent would show whether the spike is
      the marker's own time with no child samples. A cheaper test is the frame log with one
      worker fewer (`JobsUtility.JobWorkerCount`), at the cost of a third of the generation
      throughput.
    - **Where it stands.** M6a closes without it. What a player sees is a frame now and then a
      few milliseconds long during a descent, and the fix, if it is the core count, belongs with
      chunk throughput, which this trades against.

---

## M6b — Debug overlay

A screen of what the terrain is doing, and four tools for looking at it, for the work M6c, `ocean-c`
and M7 will do in the selector and the scheduler. Its own branch, `m6-debug-overlay`, cut from
`m6-frame-budget`, because it reads the selector and the scheduler M6a changed.

### Ground rules

- **Off costs nothing.** With the overlay hidden, a frame does no work for it and allocates nothing.
  That means no `OnGUI` at all, because a component with one costs an IMGUI pass a frame whether or
  not it draws. Amendments 6 and 7 found the height readout doing exactly that, 1.2–1.5 KB a frame.
- **Nothing in `Sonoma.Core` depends on it.** The overlay is a tool in `Assets/Scripts/Tools/`. Core
  gains only read-only stats and the three controls below, each usable from a test.
- **Selection is unchanged unless frozen.** `SelectionMatchesTheReferenceSelector` still passes, and
  the frozen path has a test of its own.
- **Shown, it stays cheap.** Text is rebuilt a few times a second, as the height readout's is.
  Per-depth counts walk the tree only then.

### Steps

1. **Stats.** `TerrainRoot.GetStats(ref TerrainStats)` fills a struct the caller owns, with no
   allocation:
   - wanted, resident, visible, and the resident kinds;
   - in flight and queued;
   - `TerrainRoot.Update`'s own time last frame, from a `Stopwatch` timestamp, so it works in a
     release build where the markers do not;
   - uploads and their total time since startup, counted in `CollectResults`; the overlay turns the
     difference over its window into a rate and a time per chunk;
   - rebases, from `WorldOriginSystem.RebaseCount`.

   `LodSelector.CountByDepth(int[] wanted, int[] resident, int[] visible)` walks the nodes when
   asked. A test holds it to `WantedNodes`, `IsResident` and `IsVisible`.
2. **The overlay.** `TerrainDebugOverlay`: F4 shows and hides it. It holds the key in its `Update`
   and draws from a second component, enabled only while it is shown, so a hidden overlay has no
   `OnGUI`.
   - **What it shows.** The counts, a table by depth (wanted, resident, visible), the terrain's time
     against 2 ms, uploads per second and milliseconds per upload, rebases, and the camera's
     altitude.
   - **The height readout.** It gets the same split, which takes the last per-frame allocation out
     of the stress scenes.
3. **LOD freeze.** `TerrainRoot.FreezeLod`. While it is on, selection and the morph both measure
   from the absolute position the camera had when it froze, each frame taken back into render space
   against the current origin, so a rebase does not move it. That lets the camera fly out and look
   at the frozen tree. Freezing the selection alone would crack every boundary, since the morph
   would measure from somewhere else.
   - **The test.** With the freeze on, the camera moving and the origin rebasing, the selector's
     wanted set stays as it was, and the pushed view position names the frozen point.
4. **Jump to a coordinate.** On a sphere, latitude, longitude and height above the ground; inside a
   cylinder, angle, distance along the axis and height; on a plane, x, z and height. The jump
   rebases the origin onto the target in double, rather than moving the camera megametres in float
   and letting the next rebase round it. It also faces the camera along the local horizon. The
   conversions are pure (`SurfaceCoordinates`), with round-trip tests on every topology.
5. **Force regenerate.** `TerrainRoot.Rebuild(bool macro)` tears the terrain down as `OnDestroy`
   does and builds it again from the current settings, so a value changed in the inspector during
   play takes effect.
   - **What it keeps.** With `macro` false it keeps the macro maps, the 2.2 s of Earth's startup; a
     change to the macro or continent settings needs `macro` true.
   - **The test.** Two rebuilds in a row leave no native allocation, pooled chunk or job behind,
     and the rebuilt tree converges to the same nodes as the first.
6. **A depth tint (optional).** `_SonomaDebugView`, a global float that the terrain's ForwardLit
   pass reads in a uniform branch: 0 draws as now, 1 tints by depth, 2 by morph factor. It is not a
   keyword, so no variants are added and the other passes are untouched.

### Definition of done

- Steps 1–5 in, every test green in the Editor, and step 6 in or left out on the record.
- With the overlay hidden, `FramesDoNotAllocateOnceThePoolIsWarm` holds, and a development build's
  frame log shows no main-thread allocation in a settled frame, or a capture attributes what is
  left to something outside the terrain and its tools.
- The overlay checked by eye in `EarthStress` and one cylinder scene, frozen and jumping.

## Amendments from implementing M6b

1. **The branch.** `m6-debug-overlay` is cut from `m6-frame-budget` at a50666b, with this plan
   uncommitted on it.

2. **Steps 1–5 are in; step 6, the depth tint, is left out for now.** The overlay's table by depth
   already says what the tint would show by colour, and the tint means a shader change.
   - **Stats.** `TerrainStats`, filled by `TerrainRoot.GetStats`. `GenerationScheduler` counts
     uploads and their main-thread time by `Stopwatch` timestamps (`UploadCount`,
     `UploadMilliseconds`), and `TerrainRoot` times its own frame the same way, so both read in a
     release build. `LodSelector.CountByDepth` fills the table; `CountByDepthMatchesTheNodes` holds
     it to `WantedNodes`, `IsResident` and `IsVisible` part way through a fill, and to no allocation.
   - **The overlay.** `TerrainDebugOverlay` reads F4 and F5 in its `Update` and rebuilds its text
     four times a second; `TerrainDebugOverlayGui`, enabled only while shown, draws it in the top
     right with the controls. `TopologyFlyCamera` adds an overlay at `Start` when the scene has none,
     so every scene it flies has one and no scene file changed.
   - **The readout.** `FlyCameraReadout` draws the height readout, enabled only while F3 has it shown;
     the fly camera's `OnGUI` became `DrawReadout`. The fly camera ignores WASD while a text field has
     the keyboard, and the overlay hands the keyboard back on a jump or when hidden.
   - **The freeze.** `TerrainRoot.FreezeLod` holds the absolute point; `RunFrame` measures from
     `FrozenRenderPosition(frozen, origin)` while it is on, for the selector and the morph alike.
   - **The jump.** `SurfaceCoordinates` converts both ways and gives the surface's up;
     `WorldOriginSystem.RebaseTo` puts the origin on the target in double; `ShiftOrigin` is now that
     rebase by its float delta, the same bits as before. A jump lands the given height above the
     ground, or above the sea where it covers the ground, and clamps to a cylinder's rims and a plane
     grid's edges. "Here" fills the fields from the camera.
   - **The rebuild.** `Start` and `OnDestroy` became `Build`, `Teardown` and `Shutdown`, and
     `Update` calls `RunFrame`. `Rebuild(macro)` tears down and builds again, keeping the macro maps
     unless asked; the frame log carries on across it.
   - **For the tests.** `RunFrame`, `Shutdown`, `WantedNodes` and `WorldOriginSystem.MakeActive` are
     public, so a test can build and drive a real terrain in edit mode, where `Start`, `Update` and
     `OnDestroy` do not run.

3. **The tests: nine new, 309 in all, green in the Editor.**
   - `SurfaceCoordinatesTests`, four, pure: the round trip on each topology, the sphere's convention,
     and that each coordinate names a point on the base surface whose up is `SurfaceFrame`'s normal.
   - `WorldOriginTests.RebaseToLandsTheOriginExactly`, with a float shift of the same delta landing
     elsewhere as its mutation, and `FrozenViewNamesTheSamePointThroughRebases`, over 200 rebases.
   - `TerrainRootTests`, Editor-only, on SampleScene's settings: a rebuild keeping the maps and one
     not both converge on the first build's tree and leave no chunk behind, and a freeze holds the
     tree, and the pushed view position, through a camera move and rebases, while thawing lets it
     follow.
   - `LodSelectorTests.CountByDepthMatchesTheNodes`.

4. **A smoke run in play mode.** A temporary Editor script drove `EarthStress`: it showed the
   overlay, jumped to latitude 10, longitude 20 at 500 m, froze, moved the camera 3 km up, thawed,
   rebuilt the chunks and hid the overlay, with no exception. The jump landed on the coordinates to
   five decimals, 500 m over the sea. The frozen tree held 4,690 nodes while the camera climbed, the
   rebuild kept the macro maps and refilled, and the hidden overlay's drawing component was disabled.

5. **Checked by eye in `EarthStress`** by the user, 2026-11-28: it looks right. The overlay starts
   hidden, and F4 needs the Game view to have focus in the Editor. Not yet done: a cylinder scene,
   and a development build's frame log for the settled frame's allocations.

## M6c — Colliders and a NavMesh hook

Collision at the finest depths, where something can stand on the ground, and a hook a game can
build a NavMesh from. Its own branch, `m6-colliders`, off main at 201ae60.

### What was measured first

A spike in the Editor, on a 33 × 33 position-only grid: `Physics.BakeMesh` in an `IJob` takes
0.6–0.7 ms on a worker, with or without `CookForFasterSimulation`. Attaching the baked mesh to a
`MeshCollider` and activating it then costs 0.016 ms on the main thread, against 0.57 ms for a mesh
nobody baked, which `MeshCollider` cooks on the spot. So a bake moves 97% of a collider's cost off
the main thread, and an unbaked collider is over a quarter of the frame budget for a single chunk.

### Ground rules

- **Collision follows what is drawn.** A chunk at a collider depth gets its collider before it is
  handed to the selector, so the atomic swap that changes what is drawn changes what collides in
  the same frame, and nothing at those depths is ever drawn without collision.
- **No cooking on the main thread.** Every collider mesh is baked by a job before it is attached,
  and detached before its mesh is rewritten, since a mesh modified under an attached collider is
  cooked again on the main thread.
- **Nothing else changes.** The visual mesh, its job and its bits are untouched; a scene with no
  collider depths builds what it built. The selector and the reference comparison are unchanged.
- **A warm frame still allocates nothing,** colliders included.

### Steps

1. **Which depths.** `TerrainSettings.ColliderDepths`, the number of finest depths with colliders,
   default 2 (§4.3's "finest 1–2 depths"): depths `MaxDepth − ColliderDepths + 1` to `MaxDepth`. 0 is
   none. Depth, not distance, for the same reason as everything else in the LOD: the tree near the
   camera reaches `MaxDepth` only when the camera is near the ground, which is where collision is
   wanted. A camera kilometres up has no collision under it; anything that needs collision far
   from the camera needs nodes requested there, which is not this milestone.
2. **The collider mesh.** A second mesh per chunk, positions only, the R × R grid and nothing else:
   no skirts, which are walls under every edge, and no water, which would make the sea a floor. Its
   indices are the grid's, the prefix of the shared index buffer, so the winding is the drawn one
   and raycasts, which ignore back faces, hit it from the side it is seen from. `ChunkColliderJob`
   writes it from the fine samples with the visual mesh's own position expression, so its vertices
   are the drawn grid's to the bit. It depends on the sample jobs and runs beside the mesh job.
   Every kind gets one, Ocean too: the sea floor is still a heightfield.
3. **The bake.** At upload a collider chunk's two meshes are applied, the collider detached and the
   chunk hidden, and a `ColliderBakeJob` scheduled on the collider mesh. `CollectResults` polls the
   bakes beside the generation jobs, under the same upload budget: a finished bake is attached and
   enabled, and only then does `ChunkReady` fire. A node no longer wanted when its bake finishes
   goes back to the pool. A chunk reused at a depth without colliders has its collider disabled.
4. **What it costs.** The selector sees a collider chunk a frame or more later than it would, which
   preload hides. The stats and the overlay gain the active colliders and the bakes in flight.
5. **The NavMesh hook.** In `Sonoma.Core`, with nothing from the AI Navigation package:
   - `TerrainRoot.CollectNavMeshSources(centre, radius, list)` adds a `NavMeshBuildSource` for every
     drawn chunk with a collider whose bounds reach the sphere, from the collider mesh, in render
     space. `TerrainChunk.ColliderVersion` changes whenever a collider is shown or hidden, so a
     builder knows when to collect again.
   - `TerrainNavMesh`, a component, keeps a NavMesh round a target (the camera by default): it
     collects the sources, builds with `NavMeshBuilder.UpdateNavMeshDataAsync` when they change or
     the target has moved, in a frame turned to the surface's up at the target, since on a planet
     world Y is up only at a pole, and moves the data with the world on a rebase.
   - **What it does not do.** Agents are game code: a `NavMeshAgent` moved by a rebase has to be
     warped, and the hook says so rather than doing it.

### Definition of done

- Steps 1–5 in, every test green in the Editor:
  - the collider mesh is the drawn grid to the bit, with the grid's triangles and nothing else;
  - a chunk at a collider depth arrives with an enabled baked collider, and one above them with none;
  - over a settled `SampleScene` terrain, every drawn chunk at a collider depth collides, a ray down
    from the camera hits the ground `HeightAt` gives, and a rebuild leaves no bake behind;
  - `FramesDoNotAllocateOnceThePoolIsWarm` holds with colliders on;
  - a NavMesh built from the hook's sources covers the ground under the camera.
- Checked in play in `EarthStress`: the bakes' cost in the frame log or a capture, and something
  dropped on the ground stays on it.

## Amendments from implementing M6c

1. **The branch.** `m6-colliders`, off main at 201ae60, with this plan uncommitted on it.

2. **Steps 1–5 are in, as planned, with five differences.**
   - **The collider is disabled, never emptied.** The first build detached a reused chunk's
     collider by setting `sharedMesh` to null. The coverage test failed at frame 201: a resident
     chunk at a collider depth had an enabled collider with no mesh. A spike in the Editor showed
     why. In Unity 6000.4 a `MeshCollider` that has held a mesh, been set to null, and is then given
     the same mesh back once it has changed reads null and collides with nothing. That happens baked
     or not, and with the GameObject active or not. Disabling it instead, keeping the mesh, cooks
     nothing during the rewrite: the rewrite costs only the vertex copy. A reassignment after the
     bake then collides with the new shape exactly, against a fresh collider, at 0.009 ms on the main
     thread. `TerrainChunk.DetachCollider` disables it, and `AttachCollider` reassigns and enables it.
   - **The pool makes each chunk's collider.** `ChunkPool` creates a chunk's collider mesh and a
     disabled `MeshCollider` with the chunk when the terrain has collider depths. A chunk's first
     collider is then the pool's allocation, which `FramesDoNotAllocateOnceThePoolIsWarm` leaves
     out, rather than an upload's.
   - **The version lives on the chunk.** It is `TerrainChunk.ColliderVersion`, static, which moves
     in `OnEnable` and `OnDisable` of a colliding chunk and on every attach and detach of a shown
     one. It counts across every terrain, which costs a builder at most a spare collection.
   - **Bakes land first.** `CollectResults` hands over finished bakes before it uploads anything,
     under the same budget: their chunks are a frame older and are what the tree waits on. A node
     whose bake is in flight is neither queued nor scheduled again.
   - **The NavMesh component.** `TerrainNavMesh` is `[ExecuteAlways]` only so that its `OnEnable`
     and `OnDisable` run in edit mode, where the test drives it through `Tick(now, synchronous)`. It
     builds by itself only in play. It sits in `Sonoma.Core.Navigation`, a runtime component a game
     adds, rather than in `Tools`.

3. **The tests: five new, 317 in all, green in the Editor.** All are Editor-only; the pure count
   stays 224.
   - `ColliderTests.ColliderIsTheDrawnGrid`, on a cube sphere, a plane and a cylinder. The collider's
     vertices are the drawn grid's to the bit, and its indices are the grid's prefix. Its bounds are
     the vertices' box. A Coast chunk and an Ocean chunk get the same collider as a Land chunk.
   - `ColliderTests.ColliderFacesTheSideItIsSeenFrom`. A job-baked collider is hit by a ray coming
     down the surface's up and missed by one going up through it, on all three topologies.
   - `LodSelectorTests.CollidersArriveWithTheChunkAtTheFinestDepths`, over the eight-tile flight
     with jumps. On every frame, every resident chunk at a collider depth collides with its own grid
     mesh, every one above collides with nothing, and no chunk has two owners. Some frames have bakes
     in flight, and some chunks go from a collider depth to one above it. Settled, a ray down hits a
     chunk within its drawn heights.
     - **Mutations.** Nulling the mesh on detach fails at frame 201, the bug above. Firing
       `ChunkReady` at upload rather than after the bake fails at frame 0.
   - `FramesDoNotAllocateOnceThePoolIsWarm`, a third case with colliders on: no allocation.
   - `TerrainRootTests.CollidersAndTheNavMeshCoverTheGroundUnderTheCamera`. The camera is 2 m above
     `SampleScene`'s ground, off every axis.
     - The overlay's collider count is the drawn chunks at the collider depths.
     - A ray down lands within 2 cm of the ground `HeightAt` gives.
     - A rebuild with bakes in flight leaves none.
     - A synchronous build from the hook's sources is turned to the surface's up and has a NavMesh
       within 0.5 m of the ground under the camera.
     - A rebase moves the NavMesh by the shift to 1 mm, and destroying the component removes it.

4. **A driven play check in `EarthStress`,** Editor play mode. A temporary script jumped the camera
   2 m above land at latitude 10, longitude −170, 1,760.6 m up, and dropped a ball. Two markers
   time the work: `ColliderBakeJob.Bake` on the workers and `GenerationScheduler.AttachCollider`
   on the main thread.
   - **The tree.** It settled in 14.6 s over 1,344 frames: 5,566 wanted, 4,176 drawn, and 536
     colliders. That is exactly the drawn chunks at depths 18 and 19, 216 and 320.
   - **The bakes.** 616 bakes took 0.857 ms each on workers. 616 attaches took 0.0028 ms each on the
     main thread; the worst frame's attaches summed to 0.611 ms. 5,079 uploads took 0.128 ms each.
   - **The frame.** `TerrainRoot.Update` took a median 2.15 ms while filling (p90 2.76, max 9.79)
     and 1.08 ms settled. These are Editor figures, not a build's, and nothing compares them to a
     run without colliders yet.
   - **The ball.** It fell 1 m onto mountain ground and rolled downhill on it. After 6 s it was
     moving at 5.7 m/s, with its centre 0.515 m above the ground `HeightAt` gives, against a radius
     of 0.5: on the collider, which is the drawn grid rather than the continuous function.

5. **Not yet done:**
   - the bakes' cost in a development build's frame log;
   - a look by eye;
   - an agent walking on the NavMesh through a rebase.

6. **From the review of PR #31: physics now follows a rebase at once, and the unmorphed collider's
   gap is measured and accepted.**
   - **The rebase.** Auto Sync Transforms is off in this project (`DynamicsManager.asset`), so after a
     rebase in `LateUpdate` PhysX held every collider where it was until the next fixed step, and
     above 50 fps many frames have none. A raycast or `CharacterController.Move` in the next `Update`
     found the ground a whole shift away, while `TerrainNavMesh` had already moved. The PR's raycast
     tests had hidden it by calling `Physics.SyncTransforms()` themselves. `WorldOriginSystem.MoveOrigin`
     now calls it after moving the chunks and tracked transforms, and
     `CollidersAndTheNavMeshCoverTheGroundUnderTheCamera` casts a ray straight after a rebase: within
     2 cm of the moved ground with the sync, 1.16 m off without it. The test registers the terrain's
     chunks with `TerrainChunk.AllChunks` by hand for the rebase, as `WorldOriginTests` does, since
     `Awake` does not run in edit mode; unregistered, the rebase moved none of them.
   - **The morph.** The collider is the fine grid and does not morph, while the drawn chunk at k is
     the fine grid moved k of the way to its parent's surface. `ColliderTests.ColliderGapUnderTheMorphIsBounded`
     measures the gap at k = 1, the fine height over the parent's surface at every vertex, on each
     stress scene's real eroded terrain over 150 random chunks per collider depth:

     | scene | `MaxDepth − 1`: median / p90 / worst | `MaxDepth`: worst | pinned |
     |---|---|---|---|
     | `EarthStress` | 0.251 / 0.325 / 0.432 m | 0.227 m | 0.65 m |
     | `SmallPlanetStress` | 0.259 / 0.331 / 0.511 m | 0.255 m | 0.77 m |
     | `RingworldStress` | 0.162 / 0.202 / 0.241 m | 0.136 m | 0.37 m |
     | `NarrowRingStress` | 0.088 / 0.114 / 0.139 m | 0.065 m | 0.21 m |
     | `TerrariumStress` | 0.236 / 0.282 / 0.328 m | 0.180 m | 0.50 m |

     A fifth to a third of a vertex spacing, halving with each depth. The review's estimate, 0.3–1 m,
     was high. The gap is largest where a chunk has fully morphed, at its parent's split distance:
     on Earth 318 m from the camera at depth 18 and 159 m at depth 19, about 1.3 pixels at 1080p
     with a 60° field of view. It is 0 where the morph has not started, which is where play happens.
     Accepted, and recorded in CLAUDE.md; a morphing collider would mean re-cooking on every morph
     step, and its cost is not worth it at these figures. A sample, not the population, so the pins
     are half again over each scene's worst.
   - **Tests.** Five new cases, 322 in all; the pure count stays 224.

## M6d — A cache for revisited nodes

§5 asks for "a heightmap cache for revisited nodes". The table above says to measure first, and this
section is built round that. It is its own branch, `m6-chunk-cache`, off main at ad7b3b5.

### What a revisit is in this tree

- **Ancestors are cached already.** A split node keeps its chunk, hidden, until its children are
  forgotten. So when the camera backs away, the parent is shown again with no generation.
- **What is regenerated is descendants.** A node the camera left behind is forgotten, and its chunk
  goes back to the pool. If the camera comes back, the node is built from scratch.
  - **Worker cost.** About 2.1 ms per chunk at R 33: the fine height sample 1.5 ms, the coarse
    0.4 ms, the mesh job 0.2 ms (`Docs/Ocean_A_Plan.md`, amendment 6).
  - **Main-thread cost.** An upload of 0.12 ms, and at a collider depth a bake of 0.86 ms on a
    worker.
  - **Latency.** At least a frame, during which the swap draws the parent.
- **Where it happens.**
  - Walking or driving back over ground just crossed.
  - Preloaded children dropped when the camera turns back before the split.
  - A respawn or jump back to a place just left.
  - Eviction under the budget.
- **Where it should not happen.** A descent or a fast flight forwards asks for new nodes almost
  only. So a cache is not expected to help the one target M6 has left unmet, the fast low flight
  (CLAUDE.md, Generation Time). That target is chunk throughput, which stays its own item.
- **The pool is half a cache already.** `ChunkPool` never shrinks, so after the working set peaks,
  every chunk released since sits in its free stack with its mesh, and at collider depths its
  collider mesh, intact. After Earth's descent that is about 1,200 chunks: the peak of 6,750
  against 5,566 settled.
  - **The order works against it.** The free stack is last in, first out, so the next chunk built
    overwrites the most recently released, which is the one most likely to be wanted again.

### Ground rules

- **Measure before building.** Step 0 decides whether there is anything to build. If revisits are
  rare in the flights that matter, M6d closes on the measurement, and that is a result.
- **A hit is the bits a fresh build makes.**
  - The height is a pure function of the node and the configuration, so a cached chunk is exact for
    as long as the configuration is.
  - The cache lives within one build of the terrain: `Rebuild` and `Shutdown` empty it.
  - Chunk vertices are local to their anchor, so a rebase changes nothing in them.
- **Selection is unchanged.** The cache changes when a chunk arrives, never what is wanted.
  `SelectionMatchesTheReferenceSelector` still passes, since the reference listens to the same
  scheduler.
- **A hit arrives as any chunk does.** It comes through `CollectResults` and `ChunkReady`, under
  the upload budget, after the "still wanted?" check. It arrives hidden, with its collider attached
  at a collider depth, and placed against the current origin.
- **A warm frame still allocates nothing,** hits included.
- **The resident budget is unchanged.** A cached chunk is not resident. Its memory is the pool's,
  and any extra capacity is a budget of its own.
- **Off is the old behaviour,** chunk for chunk.

### Steps

0. **Measure revisits.** A temporary Editor driver, nothing in `Sonoma.Core`.
   - **What it records.** Each node's release, from the wanted set frame to frame, and each upload.
     A revisit is an upload of a node released earlier in the session.
   - **Flights.** In `EarthStress` and `RingworldStress`, Editor play mode, scripted:
     - F1, a descent from orbit;
     - F2, the 200 m/s flight 50 m over the coast;
     - F3, a walk at 5 m/s, 2 m up, out and back along 300 m and round a figure of eight, two minutes;
     - F4, a drive at 30 m/s, 2 m up, twice round a 2 km loop;
     - F5, a hover turning the view, which should regenerate nothing;
     - F6, a jump 50 km away and back, as a respawn would.
   - **What it reports, per flight:**
     - uploads, and the share that are revisits;
     - the time from release to the next request, in buckets: under 1 s, 1–10 s, 10–60 s, longer;
     - the share of revisits whose chunk is still untouched in the pool's free stack, the free cache;
     - for revisits, the frames from request to shown, and the worker time spent on them.
   - **The decision, written as an amendment.**
     - **Build** if revisits are at least a tenth of the uploads in F3 or F4, or if they hold a coarse
       parent on screen for more frames than a fresh node does.
     - **Close M6d on the numbers** otherwise.
     - **Which design** follows from the buckets.

1. **The design, chosen from step 0.**
   - **A, a chunk cache (expected).** A released chunk keeps its GameObject, mesh and collider, and is
     remembered by node. A hit is no jobs, no upload and no bake.
     - **The cheap form.** The pool reuses its free chunks oldest first instead of newest first, and
       a node finds its own chunk among them, at no memory past what the pool holds anyway.
     - **The full form.** `TerrainSettings.CachedChunks` adds capacity past that, at about 130 KB a
       chunk at R 33 (98 KB of vertices, 14 KB of indices, the collider mesh), on top of what PhysX
       keeps cooked.
   - **B, a height cache.** It keeps the fine and coarse heights and splats, 12.7 KB a chunk at R 33,
     in one preallocated native slab.
     - **What a hit saves.** The height function, 1.9 of the 2.1 ms. It still costs a light sample
       job for the base points and normals, the mesh job, the upload, the bake and a frame.
     - **When it is the better choice.** It holds ten times the nodes for the memory, which pays
       only if revisits come minutes apart.
   - **Neither** is a disk cache: the terrain is reproducible from its seed, so it is rebuilt rather
     than stored.

2. **The cache (A).**
   - **`ChunkCache`.** Node to chunk, least recently released first, preallocated, with no
     allocation per hit or release.
   - **Releasing.** The selector's `Forget` hands the scheduler the node, the chunk and its height
     range, which a hit's `Result` needs, instead of handing the chunk to the pool.
   - **Taking.** `ChunkPool.Acquire` takes a free uncached chunk first, then the cache's oldest, then
     creates one.
   - **A hit.** `Enqueue` finds the node in the cache and moves it to a list that `CollectResults`
     delivers first, before bakes and uploads. A hit takes no in-flight slot.
   - **On delivery.** The hit is placed against the current origin. Its collider, disabled while
     cached and never emptied (M6c, amendment 2), is enabled again. A spike first checks that an
     unchanged baked mesh enables without cooking.
   - **Rebases.** Cached chunks stay in `TerrainChunk.AllChunks`, so a rebase moves them at 0.65 µs
     each. Placing them on delivery instead is the alternative if the cache is large.

3. **Stats.** Hits, misses and cached chunks in `TerrainStats`, the overlay and the frame log.

4. **Tests.**
   - A hit's mesh, bounds, kind and height range equal a fresh build's, byte for byte.
   - The cache evicts oldest first and keeps its capacity.
   - `Rebuild` empties it.
   - A hit for a node no longer wanted goes back to the cache.
   - A hit at a collider depth arrives colliding, and a cached chunk collides with nothing.
   - A cached chunk lands exactly after a thousand rebases.
   - `FramesDoNotAllocateOnceThePoolIsWarm` passes with hits.
   - `SelectionMatchesTheReferenceSelector` passes with the cache on.
   - Off, the scheduler uploads what it did before.

5. **Re-measure** step 0's flights with the cache on: hit rate, frames from request to shown, and
   worker time saved, against step 0's figures.

### Definition of done

- Step 0's measurement and decision written as an amendment.
- If it builds:
  - steps 1–4 in, every test green in the Editor;
  - step 5's figures beside step 0's;
  - the walk checked in play for a parent no longer showing where the camera turns back.
- If it does not build, CLAUDE.md says why, with the figures.

## Amendments from implementing M6d

1. **Step 0, measured 2026-12-28.** `EarthStress` and `RingworldStress` in Editor play mode at
   2579 × 1535, vsync off, on the 4-core i5-6600K. Two Editors on another project were open. A
   temporary driver, not committed, flew the routes and read the selector's nodes after every
   `Update`; reading them cost 0.9–1.7 ms a frame.
   - **Changes to the flights.** The descent is 45 s, the fast flight 30 s and the hover 5 s. The walk
     is two flights, 300 m out and back in two minutes and once round a figure of eight of 25 m
     circles.
   - **Revisits.** The last three columns are the share of uploads an LRU cache of released chunks
     would avoid, replayed over the same requests and releases. +0 is the cheap form, +N lets the pool
     hold N chunks more, and "all" is the most it would ever hold.

     | flight | uploads | revisits | +0 | +500 | +2,000 | all |
     |---|---|---|---|---|---|---|
     | Earth, descent | 4,332 | 0 | 0 | 0 | 0 | – |
     | Earth, 200 m/s over the coast | 9,360 | 0 | 0 | 0 | 0 | – |
     | Earth, walk out and back | 1,140 | 44.6% | 0.4% | 42.8% | 44.6% | 528 chunks |
     | Earth, walk, figure of eight | 364 | 41.8% | 0 | 41.8% | 41.8% | 216 |
     | Earth, drive, two laps | 8,008 | 62.1% | 0 | 0 | 9.1% | 3,032 |
     | Earth, hover | 0 | – | – | – | – | – |
     | Earth, jump away and back | 5,672 | 49.2% | 0.3% | 2.3% | 24.9% | 3,684 |
     | Ring, descent | 3,008 | 0 | 0 | 0 | 0 | – |
     | Ring, 200 m/s over the coast | 9,646 | 0 | 0 | 0 | 0 | – |
     | Ring, walk out and back | 1,108 | 43.7% | 0.7% | 43.7% | 43.7% | 516 |
     | Ring, walk, figure of eight | 356 | 38.2% | 0 | 38.2% | 38.2% | 192 |
     | Ring, drive, two laps | 7,824 | 62.2% | 0 | 0 | 9.9% | 2,972 |
     | Ring, hover | 0 | – | – | – | – | – |
     | Ring, jump away and back | 5,552 | 49.6% | 1.9% | 6.0% | 30.6% | 3,132 |

   - **How long away.** Most revisits come 10 s or more after the release, and none under 1 s. On
     Earth the walk out and back has 16 under 10 s, 236 at 10–60 s and 256 later.
   - **How long a split waits on a chunk,** the parent drawn meanwhile, mean:

     | flight | Earth, fresh / revisit | ring, fresh / revisit |
     |---|---|---|
     | walk out and back | 16.3 / 17.9 ms | 16.1 / 16.2 ms |
     | figure of eight | 18.5 / 18.6 ms | 19.6 / 18.9 ms |
     | drive | 19.1 / 17.9 ms | 20.4 / 19.3 ms |
     | 200 m/s | 846 ms / – | 745 ms / – |
     | jump | 3.2 / 4.4 s | 3.8 / 4.1 s |

   - **Worker time.** About 5.0 ms a chunk near the ground: the fine sample 3.7, the coarse 1.1, the
     mesh 0.2. This section assumed 2.1, measured before the steered gullies. The markers count
     wall-clock time, so a worker losing its core counts too, and how much of the rise is the gullies
     has not been separated.

2. **What it says.**
   - **The bar is cleared, and it was the wrong bar.** It asked for a tenth of the uploads, and the walk
     and the drive have 38–62%. But a share says nothing about cost, and here the cost is small.
     - **Nothing to see.** A walking or driving camera waits two frames for a chunk, fresh or revisited.
       At the split distance a child is fully morphed, so it draws its parent's geometry. Two frames
       later the camera has moved about 0.5 m at 30 m/s.
     - **Little to save.** On Earth the walk builds 9.5 chunks a second, 5% of one core, and revisits
       are under half of that. The drive builds 60 a second, 30% of a core, of which revisits are
       about three fifths.
   - **The cheap form does nothing.** This section claimed some 1,200 chunks lie free after Earth's
     descent. They do not: the working set peaks at the bottom, so the pool had none free there and at
     most 32 at the start of any flight. With no slack, oldest first reuses a chunk before it is
     wanted again.
   - **Where a revisit hurts, the memory is large.** Of the flights with revisits, only the jump holds coarse ground on screen,
     10.9 s to settle on Earth and 8.6 s on the ring. Avoiding all of it takes 3,100–3,700 cached
     chunks, 400–480 MB at 130 KB each. 2,000 of them, 260 MB, avoid a quarter to a third of the
     uploads.
   - **The height cache would not shorten the jump by itself.** It would hold those nodes in 47 MB. But
     the jump and the fast flight land 3.6–3.9 chunks a frame in both scenes, which is what 8 jobs in
     flight, each taking two frames, allow. The workers look about half busy: 312 chunks a second at
     5.2 ms is 1.6 of 3 cores. So the limit looks like `MaxInFlightJobs`, not the height function. That
     is inferred from the rates; no run has changed the cap yet.

3. **Recommendation: do not build the cache, and take up chunk throughput instead.** It is the plan's
   other optional item. The same limit seems to hold back both the jump and the fast flight, which a
   cache cannot help at all. The first test is one setting: the fast flight and the jump at
   `MaxInFlightJobs` 8, 16 and 32. The decision is the user's, since the bar as written says build.

4. **The cap, tested 2026-12-28.** The user chose the cap over the cache. A temporary driver, not
   committed, set the running scheduler's cap and flew the 200 m/s flight and timed jumps, in Editor
   play mode on the same machine. The asset was not touched, and still says 8.
   - **The cap does limit throughput, and raising it costs frame rate.** Earth ran 8, 16, 32, 32, 16, 8
     and the figures are means of each pair; the ring ran each once. A jump's time is from the jump to a
     settled tree, the mean of three jumps.

     | | cap | flight, chunks/s | a frame | fps in the flight | missing chunks, mean | jump |
     |---|---|---|---|---|---|---|
     | Earth | 8 | 265 | 3.8 | 70 | 673 | 10.1 s |
     | | 16 | 323 | 7.2 | 45 | 462 | 7.9 s |
     | | 32 | 382 | 14.8 | 26 | 217 | 7.0 s |
     | Ring | 8 | 272 | 3.7 | 73 | 639 | 8.7 s |
     | | 16 | 323 | 7.3 | 45 | 466 | 6.4 s |
     | | 32 | 384 | 14.6 | 26 | 183 | 6.4 s |

   - **The ground under the camera was at `MaxDepth` through every one of those flights,** at 8 too. The
     missing chunks are further out.
   - **The lost frame rate is the physics step.** A recorder on every main-thread marker found
     `Physics.Simulate` at 0.9 ms a frame at a cap of 8 and 19.7 ms of a 41 ms frame at 32, while
     `TerrainRoot.Update` stays near 5. The project has no `Rigidbody`, so the step simulates nothing.
     With the automatic step off (`SimulationMode.Script`), Earth, one session:

     | cap | physics step | flight, chunks/s | flight frame, median / p99 | jumps, coast / land |
     |---|---|---|---|---|
     | 8 | off | 225 | 14.6 / 28.6 ms | 13.7 / 10.6 s |
     | 16 | off | 295 | 14.4 / 41.7 ms | 9.2 / 8.2 s |
     | 32 | off | 301 | 13.7 / 59.8 ms | 8.8 / 8.0 s |
     | 16 | on | 285 | 23.4 / 49.5 ms | 10.1 / 8.9 s |
     | 32 | on | 320 | 44.4 / 91.3 ms | 8.8 / 7.9 s |

     Rates here are 15% or so under the first session's, so compare within a table, not across.
     - **Why.** The likely cause is that PhysX runs its step as jobs on the same workers, behind the
       terrain's queue, and the main thread waits for them. A slow frame then owes more than one fixed
       step. Switching the step off shows it is the step; that it is the queue is inferred.
     - **What it means for a game.** Anything with a `Rigidbody` needs the step, and would meet this
       stall whenever the terrain is busy.
   - **With the step off, 16 is the useful cap.** It lands 31% more chunks in the flight and settles a
     jump about 29% sooner than 8, at the same median frame. Its p99 is worse, 42 ms against 29. 32 adds
     almost nothing: about 5.7 chunks land a frame at either, so something else limits by then. The
     1.5 ms upload budget is the first suspect, not tested.
   - **Recommendation.** Leave the cap at 8 while the step runs. Then:
     1. switch the automatic physics step off while nothing needs it, checking that raycasts and the
        NavMesh still see new and rebased colliders;
     2. raise the four planets' and rings' cap, and the terrarium's, to 16;
     3. measure both in an IL2CPP build before keeping them, since every figure here is the Editor's.

5. **In a build: the physics step stays off, the cap stays at 8.** Both changes were made, then measured
   in a release IL2CPP build of `EarthStress` at 1920 × 1080, vsync off. The user's condition was that a
   build agree. It agreed on the step and not on the cap.
   - **The cap.** The old setting and the new ran twice, at opposite ends, and are means; the others ran
     once.

     | cap | step | flight, chunks/s | fps | flight frame, median / p99 | jumps, coast / land |
     |---|---|---|---|---|---|
     | 8 | on | 297 | 91 | 9.5 / 25.9 ms | 9.5 / 7.7 s |
     | 16 | off | 335 | 79 | 10.8 / 37.1 ms | 8.1 / 6.9 s |
     | 8 | off | 280 | 97 | 8.9 / 24.8 ms | 9.8 / 7.9 s |
     | 16 | on | 348 | 53 | 17.5 / 45.4 ms | 9.6 / 6.8 s |

     With the step off at both caps, as the project now runs, 16 built 20% more chunks a second in the
     flight than 8 and settled the jumps 13–17% sooner, for 19% of the frame rate and slower worst
     frames. Cap 8 ran only once that way. Against the old setting, 8 with the step on, which ran
     twice, it is 13% more for 13%. Either way the Editor's 31% at the same median frame did not carry
     over: a build already runs more frames, and throughput follows them. The ground under the camera
     was at `MaxDepth` through every flight at 8 as at 16. So every asset is back at 8.
   - **The step.** At a cap of 8 it makes no difference to the flight or the jumps. It does to a NavMesh.
     Driving 20 m/s round a 200 m loop with a `TerrainNavMesh` on the camera, in the Editor. These runs
     were at a cap of 16, before the assets went back to 8; the build's drives, below, ran both caps
     and did not differ by it.

     | NavMesh | step | rebuilds | frames over 100 ms | time in them |
     |---|---|---|---|---|
     | off | on | – | 0 | – |
     | on | on | 24, 25 | 24, 24 | 12.9, 13.6 s |
     | on | off | 8, 8 | 0, 3 | 0, 0.3 s |

     - **What happens.** With the step on, nearly every rebuild froze one frame for about half a second,
       though it is built asynchronously. The build showed the same, 0.9 s at worst. The likely
       reason is amendment 4's: the step waits for workers the rebuild has. M6c's test builds the
       NavMesh synchronously in edit mode, so it could not see this.
     - **No scene has a `TerrainNavMesh` yet,** so nothing shipped was freezing.
     - **What it costs.** A rebuild takes longer without the main thread waiting on it, 1.1 s against
       0.67, so there are 8 in the drive instead of 24. At 20 m/s the NavMesh is then built round a
       point about 20 m behind, inside its default `Extent` of 64 m.
     - **What is left: the build's freezes are reduced, not gone.** On its drives, which also forced a
       rebase twice a second, switching the step off took the 99th-percentile frame from 763–790 ms to
       289–306, and the worst from 0.91 s to 0.49–0.55. So about nine frames a drive
       still take 0.3 s or so, at either cap.
       - **In the Editor,** 3 frames in one of the two runs passed 100 ms, 2 of them during a rebuild,
         0.12 s at worst. Forcing rebases there gave one such frame.
       - **The cause is not known.** Each of the build's drives had 14 rebases, and its rebuilds were not
         counted; at the Editor's rate there would be about 10. Either could be it. A build's drive
         with the NavMesh and no forced rebases would tell them apart, and is owed before a scene
         gets a `TerrainNavMesh`.
       - **Found in M7g, step 4:** it was the rebuilds. Their tiles were so large that they held every
         worker, and the frame waited for one. Smaller tiles cure it (`Docs/M7_Content_Plan.md`,
         M7g, amendment 24).
   - **What the change is.** `ProjectSettings/DynamicsManager.asset`, `m_AutoSimulation` 0, which Unity
     reads as `SimulationMode.Script`.
     - **Collision still works.** In the build, a ray cast down on each of about 850 frames of the
       drive hit the ground every time, within 6 cm of `HeightAt`, through 14 rebases, and a NavMesh
       was always under the camera. Ray time did not grow over the drive.
     - **`WorldOriginSystem.MoveOrigin`'s `Physics.SyncTransforms` is now the only sync there is.**
       A collider that game code moves by its transform has to be synced by hand, or every query finds
       it where it was. The step used to do that.
     - **The trap.** With no step a `Rigidbody` or `ArticulationBody` hangs in the air, and trigger and
       collision messages never arrive, all without an error.
       `StressSceneAssetTests.ThePhysicsStepIsOffWhileNothingNeedsIt` fails if a scene gains either
       body. It does not see one added by script or a prefab, nor a trigger.
   - **Tests.** That one is new, 358 in all. `CollidersAndTheNavMeshCoverTheGroundUnderTheCamera` casts
     its first ray with no sync before it, as the project now runs.

6. **M6d closes.** No cache, and the cap where it was. What would raise throughput is fewer
   milliseconds a chunk: the fine height sample is 3.7 of about 5.

## M6e — The macro build's startup cost

`MacroMaps.Build` runs once, on the main thread's time, before anything generates. §5 found it at
188–224 ms in M5a and listed two savings. Continents and erosion have come since, and it is now
2.5–5.5 s. Its own branch, `m6-macro-startup`, off main at 29f1fa1.

### What was measured first

**Where the time goes.** Editor, Burst on, 3 workers, 2026-12-28; each build ran three times and the
last is shown. The last row is an IL2CPP development build of 2026-11-28, from its `Player.log`.

| scene | build | continents | erosion | of it, the pass | the rest |
|---|---|---|---|---|---|
| `EarthStress` | 2,602 ms | 457 | 1,929 | 1,684 | 216 |
| `RingworldStress` | 3,555 ms | 511 | 2,779 | 2,456 | 265 |
| `NarrowRingStress` | 5,534 ms | 606 | 4,612 | 4,198 | 317 |
| `TerrariumStress` | 2,457 ms | – | 2,200 | 1,855 | 257 |
| Earth, IL2CPP | 2,135 ms | 276 | 1,653 | 1,506 | 206 |

- **The pass is two thirds to three quarters of it,** one sequential job, and most of that is the
  priority flood, run once an iteration and once more at the end: 31 times.
- **§5's two savings are both in "the rest",** the noise fill, 222 ms on Earth. Together they might
  halve it, 4–5% of the build. They were the right list in M5a and are not worth the code now.
- **It is part of a longer wait.** After the build, Earth's tree takes 10 s or more to fill at the
  ground. What only the build does is freeze: no frame is drawn until it is over.

**What a faster pass can give,** from a prototype that ran on the four scenes' real heights. Every
variant's heights, filled surface, drainage and receivers matched the shipped pass's to the bit, on
every node.

| scene | shipped pass | prototype | saved | of the build |
|---|---|---|---|---|
| Earth | 1,680 ms | 1,177 | 30% | 19% |
| Ring | 2,345 ms | 1,609 | 31% | 21% |
| Narrow ring | 4,211 ms | 3,319 | 21% | 16% |
| Terrarium | 1,854 ms | 1,247 | 33% | 25% |

The prototype's figures count one route twice, with the breaching, so they are slightly high.

- **Leaving out the sea's interior is what makes it possible.** 52–70% of the nodes are sea, and all
  but the coast do nothing but be walked over. Renumbered in the same order without them, Earth's
  graph falls from 393,218 nodes to 131,251.
- **The receivers and the diffusion run on every core.** Each node's are its own once the flood is
  done. Together with the renumbering this is the whole saving.
- **A four-way queue does not help.** It was 1–4% slower than the binary one.
- **What is left is the flood,** 80% of the prototype's time, sequential, and at the mercy of the
  cache. So optimising the pass alone does not bring any scene near a second.

### The choice: cache the maps (D4)

Only not building them removes the wait. D4 (`Docs/M5_MacroLayer_Plan.md`) deferred a disk cache twice,
the second time by the user's decision, at two to four seconds. Two things have changed:

- **The narrow ring takes 5.5 s,** past the range that was accepted.
- **The key is easier than D4 feared.** It worried about "a key covering every setting the maps depend
  on". `MacroMaps.Build` takes the surface, the roots and four resolved parameter structs, and reads
  nothing else. Its arguments are the key, whatever settings they came from.

What a cache buys is every start after the first with the same settings, which includes every entry
into play mode. What it does not buy:

- the first start, or the first after a change of settings or code;
- the same rivers on every machine. That needs maps built once and shipped, which the same file format
  would allow and which stays out of this.

**Recommendation: the cache first (steps 1–2), then the faster pass (step 3),** which is for the builds
the cache cannot skip: the first start, a retune, and the continent designer's up to four builds a
Regenerate. Either stands alone. If the user still accepts the wait, M6e can close here on the
measurements.

### Ground rules

- **The maps are the same bits,** from the cache, from the faster pass, or from the shipped one. Every
  pinned relief figure, envelope and working set rests on them.
- **`ErosionPass` stays as it is,** the managed reference. The faster pass is a second implementation
  held to it.
- **A stale map is worse than a slow start.** When in doubt, the cache misses.
- **A cache that fails costs a build, never a session.** A missing, short, corrupt or unwritable file
  is a miss and at most one warning.
- **Tests and tools build.** `MacroMaps.Build` never reads a cache; only `TerrainRoot` does, in play.

### Steps

1. **The file.** `MacroMapsFile`, no `UnityEngine`:
   - **What it holds.** A magic number and format version, the key, both arrays' lengths, the largest
     eroded |base height|, a checksum, then the texels and the drainage. 13–22 MB a scene. That height
     is the only thing besides the arrays that anything at runtime reads after the build:
     `MaxAbsHeight` takes it. The continent map and the stats are for the log and the tools, and a
     cached start logs that it was cached instead.
   - **The key.** A 128-bit hash of every field of `Build`'s arguments, field by field and not as raw
     memory, whose padding is not defined, plus `Sonoma.Core`'s module version id, so any change to
     the code misses. That id has to be checked under IL2CPP; if it does not hold there, a player
     uses `Application.buildGUID`.
   - **Writing.** To a temporary name, then renamed, so a crash leaves no half file.
2. **The cache.** `TerrainRoot.MacroCache`, on by default in play mode and in players.
   - **Where.** `persistentDataPath/MacroCache` in a player, `Library/SonomaMacroCache` in the Editor.
     It keeps the eight files used last, so tuning cannot fill a disk.
   - **When.** Read before the build; written after a miss, on a worker thread.
   - **Rebuild all** in the overlay ignores it and writes it afresh.
   - **Target.** Under 100 ms for a hit, which is an estimate: a read of 13–22 MB, a checksum and a
     copy.
3. **The faster pass.** `ErosionJob.Run` as a chain of jobs over a graph without the sea's interior:
   the flood, the receivers in parallel, drainage and incision, the diffusion in parallel.
   - **Why the sea can go.** With `MinOutletArea` 0, as every scene has it, every node at or below the
     base level is an outlet. Outlets are neither cut nor diffused, and land is held above the base
     level, so the sea is the same nodes in every iteration. One whose neighbours are all sea has no
     donors: its drainage is its own area and its height its own.
   - **Why the bits hold.** Renumbering keeps the nodes' order, so every tie goes the same way.
   - **Where it does not apply.** With `MinOutletArea` above 0 a hollow may be sea in one iteration
     and not the next, so those settings keep the shipped job.
   - **Then, only if a prototype earns it,** the flood itself. After breaching, few nodes should lie in
     a hollow, and the rest are their own filled height. So one could guess the filled surface, sort
     for the order, check every node in parallel, and fall back to the queue where the check fails.
     Nothing about its speed is known yet.
4. **Measure** in an IL2CPP build of `EarthStress` and `NarrowRingStress`: a first start, a second
   start, and the pass, against the table above.

### Tests

- **The key** changes with every field of every argument. A test walks the fields by reflection and
  changes each, so a field added later and left out of the hash fails.
- **The file** round-trips both arrays and the height bound to the byte. Cut short, with one byte
  flipped, or with another key or version, it is a miss and does not throw.
- **`TerrainRoot`** started from a cache draws the tree a fresh build draws, with the same envelope and
  the same `HeightAt`. Its settings changed, it misses.
- **The pass:** `ErosionJobMatchesTheManagedPass` now compares two implementations, over surfaces with
  a sea, with none, and with `MinOutletArea` above 0.
- **A whole scene's** heights, drainage and receivers match by Tools → Sonoma → Compare Erosion Builds,
  on all five scenes, before merging.

### Definition of done

- The steps the user chose are in, every test is green, and no pin has moved.
- Step 4's figures are beside this section's, and CLAUDE.md's Stage 0 says what a start costs.
- §5's two noise savings are recorded as not taken, with the reason.

## Amendments from implementing M6e

1. **The faster pass only, by the user's choice (2026-12-28).** Steps 1 and 2, the cache, are not built.
   D4 stays deferred, with this section's case for it if startup matters again.

2. **Step 3 is in, as `ErosionLand`.** `ErosionJob.Run` uses it whenever `MinOutletArea` is 0, which is
   every scene, and keeps the whole-graph job for the rest. Two things differ from the plan:
   - **It works with no sea too.** The lowest node then drains the surface, as in the reference, so only
     `MinOutletArea` decides which one runs.
   - **`ErosionPass.Condition` became public,** because the breaching runs before there is a sea to leave
     out, and `ErosionLand` calls the reference's own. Nothing else in `ErosionPass` changed but a
     comment.

3. **The same bits.** On all five scenes the heights, filled surface, drainage and receivers match the
   managed reference (Tools → Sonoma → Compare Erosion Builds) and the whole-graph job, the stack
   included. In the IL2CPP build every texel of `EarthStress` and `NarrowRingStress` matches. No pin
   moved.

4. **What it saves.** It beat the prototype, which counted the breaching's extra route.
   - **In the Editor.** The whole graph against the land, the last of three runs, and the build with the
     land:

     | scene | the pass, whole graph | land | less | the build now |
     |---|---|---|---|---|
     | `EarthStress` | 1,673 ms | 1,001 ms | 40% | 1,913 ms |
     | `SmallPlanetStress` | 1,643 ms | 1,023 ms | 38% | 1,911 ms |
     | `RingworldStress` | 2,345 ms | 1,433 ms | 39% | 2,437 ms |
     | `NarrowRingStress` | 4,188 ms | 2,826 ms | 33% | 4,201 ms |
     | `TerrariumStress` | 1,837 ms | 1,063 ms | 42% | 1,647 ms |

   - **In a release IL2CPP build,** both passes in one player, the median of three:

     | scene | build before | after | less | the pass, before / after |
     |---|---|---|---|---|
     | `EarthStress` | 2,395 ms | 1,693 ms | 29% | 1,742 / 1,055 ms |
     | `NarrowRingStress` | 5,308 ms | 3,952 ms | 26% | 4,262 / 2,956 ms |

     Each scene's own start took 1,736 and 4,130 ms. A first run, straight after a nine-minute compile,
     was up to a third slower for both passes, and is left out.

5. **Not taken.**
   - **§5's two noise savings:** 4–5% of the build at most, for code in every texel of the generator.
   - **The guessed flood** (step 3's last part). The flood is now most of what is left of the pass, but
     nothing has shown a guess would be faster.

6. **Tests: six more cases, 364 in all, green.** `ErosionJobMatchesTheManagedPass` compares two
   implementations now, over seven settings: a sea, none, all sea, hollows left as lakes, incision alone,
   diffusion alone, and an outlet area above 0, which takes the whole-graph job.
   `MacroMapsOutliveTheJobs` failed once, for an old reason: its first `Update` can take long enough
   compiling the jobs that all it scheduled finish and are collected in the same call. It now steps again
   while nothing is in flight.

7. **M6e closes, and M6 with it,** but for what its parts still list as owed. Startup is still a freeze of
   1.7 s on Earth and 4 s on the narrow ring; only the cache would remove it.
