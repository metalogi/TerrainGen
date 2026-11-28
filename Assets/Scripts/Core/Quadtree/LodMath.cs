using System;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Quadtree
{
    // The LOD thresholds, resolved once at setup and then copied by value -- the same shape
    // as HeightParams, and for the same reason: the arithmetic that decides where a chunk
    // splits and where it morphs must be reproducible, cheap, and testable on its own.
    //
    // No UnityEngine here on purpose (the TerrainSettings overload of Create lives in
    // LodMathSettings.cs), so this file compiles and runs in the out-of-Editor test harness.
    // That is the ChunkMeshLayout / ChunkMeshBuffers split again, and it is what turns a
    // threshold bug into a test failure instead of a crack somebody has to spot by eye.
    public partial struct LodMath
    {
        public double S0;                  // nominal size of a depth-0 node, in world metres
        public double SizeSpread;          // SurfaceMath.MaxNodeSizeSpread for this surface
        public float  SplitFactor;         // split when distance < SplitFactor * S_d
        public float  MorphStartFraction;  // morph begins this fraction back from the morph end
        public float  Hysteresis;          // collapse at SplitDistance * this; >= 1
        public float  PreloadFactor;       // request children this much further out than the split
        public int    MaxDepth;

        // The flattened world distances are measured in (LodVertical). The identity by default,
        // and Create leaves it so: it needs the terrain's height envelope, which is known only
        // once the macro layer is, so TerrainRoot sets it with WithVertical. Every threshold here
        // is unchanged by it -- it moves the camera, the vertices and the spheres, not the ranges.
        public LodVertical Vertical;

        public LodMath WithVertical(in LodVertical vertical)
        {
            var lod = this;
            lod.Vertical = vertical;
            return lod;
        }

        // The ceiling that follows from the ranges having to nest: see Create. It is the
        // weaker of the two bounds; MaxMorphStartFraction is the one that actually binds.
        public const float NestingMorphStartFraction = 0.5f;

        // The largest MorphStartFraction that keeps every LOD boundary closed.
        //
        // A depth-d chunk reaches k = 1 at end_d = SplitDistance(d-1). At a boundary the
        // coarse side must still be at k = 0 there, i.e. every point of a coarse leaf must
        // be nearer than its own start. A coarse leaf's finer neighbour exists because their
        // shared parent-level node split, so that node's bounding-sphere distance is under
        // SplitDistance(d) * Hysteresis -- and a point of it can be a whole sphere diameter
        // further again, which is SizeSpread nominal node sizes.
        //
        // Terrain reaches past that patch as well, and it is NOT in this expression -- see
        // MaxHalfRelief, which inverts the same bound for the terrain term and is checked
        // against the terrain that actually gets generated rather than against a guess.
        //
        //     max(distance / SplitDistance(d)) <= Hysteresis + SizeSpread / SplitFactor
        //     start_d >= that, and start_d = 2 * SplitDistance(d) * (1 - frac), so
        //     frac <= 1 - (Hysteresis + SizeSpread / SplitFactor) / 2
        //
        // Measured against a simulated selection this is correct and slightly conservative
        // (predicted 0.204 against 0.224 measured at SplitFactor 4 on a cube sphere).
        //
        // The practical consequence is that SplitFactor 2 is not usable with a per-vertex
        // morph: on a cube sphere with any hysteresis at all it allows a morph window under
        // 1% wide, which is a pop by another name. LodBoundaryTests pins all of this.
        public static float MaxMorphStartFraction(float splitFactor, float hysteresis, double sizeSpread)
            => (float)math.min(NestingMorphStartFraction,
                               1.0 - (hysteresis + sizeSpread / splitFactor) / 2.0);

        // The largest terrain relief a depth-`depth` node can carry and still meet a
        // differently-sized neighbour cleanly, as a half-range in metres.
        //
        // The same bound as MaxMorphStartFraction, solved for the other unknown.
        // NodeDistance centres a node's bounding sphere on its own mid-elevation and pads the
        // radius by half its relief, so that pad enters the boundary condition in exactly the
        // place SizeSpread does:
        //
        //     Hysteresis + (SizeSpread + 2*pad/S_d) / SplitFactor <= 2 * (1 - frac)
        //
        // A negative result means the configuration has no room for terrain at all at this
        // depth. That is a real answer, not an error.
        //
        // The relief is the FLATTENED one when Vertical is not the identity: the pad is
        // Vertical.MapRelief of the node's half-relief, so a terrain carries 1 / LodVerticalScale
        // times the relief this allows. That is the whole point of LodVertical.
        //
        // Deliberately NOT enforced by Create. The relief of an fbm at a given scale is a
        // property of the noise rather than of the configuration. Measured over every node on
        // all six faces, halfRelief / (nodeSize * HeightScale / S0) is independent of radius
        // but not of depth or persistence: flat across depth at persistence 0.4, growing
        // slowly at 0.5, and growing roughly as (2 * persistence)^depth above it. A bound fixed
        // in advance either refuses worlds that are fine or passes ones that are not. So the
        // check happens against the terrain that actually turns up, in
        // LodSelector.OnChunkReady, and TerrainReliefTests pins the persistence-0.5 figures.
        public double MaxHalfRelief(int depth)
            => NominalSize(depth) * (SplitFactor * (2.0 * (1.0 - MorphStartFraction) - Hysteresis)
                                     - SizeSpread) / 2.0;

        // Nominal node size at a depth: S0 / 2^depth.
        //
        // Nominal, never SurfaceMath.NodeWorldSize. The measured size of a node varies across
        // a cube face at a fixed depth (1.18:1 at depth 3, 1.33:1 at depth 8), so thresholds
        // derived from it do not nest by exactly 2 -- measured, end_{d-1} / end_d lands
        // anywhere in 1.28..1.69. Nesting must be exactly 2 or the morph ranges of adjacent
        // depths stop meeting, and two same-depth neighbours at a shared edge compute
        // different morph factors: measured at depth 8, k = 1.000 on one side and k = 0.383
        // on the other, which is a gaping crack.
        //
        // This is the same rule as HeightParams.MaxOctave taking a depth rather than a size.
        // The *distance* still uses the node's real bounding sphere; only the threshold is
        // depth-only. LodMathTests.MorphRangesNestExactly guards it.
        // The divisor is built by shifting rather than by math.pow, so it is an exact power
        // of two and the division is exact in IEEE. That is what makes end_{d-1} / end_d
        // come out as literally 2.0 rather than 1.9999999999999998, which the nesting test
        // asserts without a delta.
        public double NominalSize(int depth) => NominalSize(S0, depth);

        // The same, for code that has S0 but no LodMath -- GenerationScheduler sizes
        // skirts' chord sag with it. One expression, so the two cannot disagree on a node's size.
        public static double NominalSize(double s0, int depth) => s0 / (double)(1L << math.clamp(depth, 0, 62));

        public double SplitDistance(int depth)   => SplitFactor * NominalSize(depth);

        // The distance at which a depth-`depth` node starts asking for its children, so they
        // are usually resident before it reaches SplitDistance(depth) and the swap has
        // nothing to wait for.
        //
        // Compared against the *node's own* distance, at the node's own depth -- not against
        // a child's distance at depth + 1. A child is never nearer than its parent, and a
        // node reaching Preload has already passed SplitDistance(depth), so any threshold
        // below that is dead. PreloadFactor >= 1 is exactly the statement that this one is
        // not: at 1 the children are requested the instant the split is decided, and the
        // margin is whatever is above it. See LodSelector.Preload.
        public double PreloadDistance(int depth) => PreloadFactor * SplitDistance(depth);

        // Distances over which a depth-`depth` chunk morphs towards its parent.
        //
        // `end` is the distance at which this node is REPLACED BY ITS PARENT, which is the
        // parent's split distance -- not the node's own. That distinction is the whole
        // mechanism. A node's own split distance is where it hands over to its *children*,
        // and a chunk fully morphed there would be drawing its parent's geometry while its
        // coarser neighbour, also fully morphed, draws its grandparent's: every boundary in
        // the world one LOD level apart, and every swap a full level of pop.
        //
        // SonomaRevisedPlan.md section 4.4 and the M3 plan both say "end_d is the split
        // distance of depth d"; measured, that puts 100% of cross-depth boundary samples
        // exactly 1.0 effective LOD apart. Corrected during M3b, and pinned by
        // LodMathTests.MorphCompletesWhereTheParentTakesOver.
        //
        // Written as 2 * SplitDistance(depth) rather than SplitDistance(depth - 1) so depth 0
        // needs no special case: a root has no parent, and morphing it is harmless because
        // nothing ever replaces it.
        public void MorphRange(int depth, out double start, out double end)
        {
            end   = 2.0 * SplitDistance(depth);
            start = end * (1.0 - MorphStartFraction);
        }

        // saturate((distance - start_d) / (end_d - start_d)).
        //
        // Per vertex in the shader, not per chunk: two chunks sharing a vertex compute the
        // same world position, hence the same distance, hence the same k. That is what makes
        // the shared vertex land in the same place from both sides.
        public float MorphFactor(double distance, int depth)
        {
            MorphRange(depth, out double start, out double end);
            double span = end - start;
            if (!(span > 0.0)) return distance >= end ? 1f : 0f;
            return (float)math.saturate((distance - start) / span);
        }

        // Hysteresis applies to the *decision* only, never to the morph range -- widening the
        // range with it would stop the ranges nesting, which is the one thing C1 is about.
        public bool ShouldSplit(double distance, int depth, bool currentlySplit)
        {
            if (depth >= MaxDepth) return false;
            double split = SplitDistance(depth);
            return currentlySplit ? distance <= split * Hysteresis : distance < split;
        }

        public double CollapseDistance(int depth) => SplitDistance(depth) * Hysteresis;

        // The distance selection compares against SplitDistance: from the camera to the node's
        // bounding sphere (Sphere, below), clamped at zero inside it. minHeight and maxHeight are the node's
        // generated height range, or both zero for a node not yet built.
        //
        // Static and pure so LodSelector and the tests that model it run the same arithmetic;
        // a replica of this is how WorkingSetTests would drift from the selector it measures.
        //
        // Measured NodeWorldSize here, not nominal: this is the distance, and it should
        // follow the node's real geometry. Only the *threshold* it is compared against has
        // to be depth-only (NominalSize).
        public static double NodeDistance(in SurfaceDef surface, in RootQuad root, NodeId node,
                                          double3 camera, float minHeight, float maxHeight)
            => NodeDistance(surface, root, node, camera, minHeight, maxHeight, default);

        // The same, in the flattened world (LodVertical): the sphere centred on the node's
        // mid-elevation as flattened and widened by its flattened half-relief. `camera` must
        // already be flattened -- LodVertical.MapPoint, as TerrainRoot hands it to the selector.
        // With the identity it is the distance above to the bit.
        public static double NodeDistance(in SurfaceDef surface, in RootQuad root, NodeId node,
                                          double3 camera, float minHeight, float maxHeight,
                                          in LodVertical vertical)
            => SphereDistance(Sphere(surface, root, node, minHeight, maxHeight, vertical), camera);

        // A node's bounding sphere, in absolute world space: centre and radius (M6a, step 2).
        // NodeDistance is the distance to it, split in two because the sphere depends on the node
        // and its height range, never on the camera. LodSelector computes it when a node is
        // created and again when its heights arrive, and per frame takes only SphereDistance;
        // NodeDistance composes the same two calls, so the selector and the tests still run one
        // piece of arithmetic, and the distance is the bits it was (LodVerticalTests holds
        // NodeDistance to a frozen copy). Absolute, so a rebase leaves it alone.
        public readonly struct NodeSphere
        {
            public readonly double3 Centre;
            public readonly double  Radius;
            public NodeSphere(double3 centre, double radius) { Centre = centre; Radius = radius; }
        }

        public static double SphereDistance(in NodeSphere sphere, double3 camera)
            => math.max(0.0, math.distance(camera, sphere.Centre) - sphere.Radius);

        public static NodeSphere Sphere(in SurfaceDef surface, in RootQuad root, NodeId node,
                                        float minHeight, float maxHeight, in LodVertical vertical)
        {
            SurfaceMath.SurfaceFrame(surface, root,
                0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax),
                out double3 centre, out float3 normal);

            // Half the longer diagonal is the circumradius of the node's surface patch.
            double radius = 0.5 * SurfaceMath.NodeWorldSize(surface, root, node);

            // Terrain MOVES the sphere and widens it by its relief; it does not inflate the
            // radius by the elevation.
            //
            // Padding with max(|MinHeight|, |MaxHeight|) -- the absolute elevation -- is what
            // the selector did until it was measured. It bounds the geometry correctly but
            // grows without limit relative to the node, because the elevation is fixed while
            // the node halves every level: on the sample scene, a 300 m sphere with a 50 m
            // height scale, the pad reached 10.5x the node size at depth 7 and 21x at depth 8.
            // Every node within about forty metres of the camera then returned distance 0, so
            // the whole hierarchy split to MaxDepth regardless of where the camera actually was.
            //
            // Centring on the node's own mid-elevation and padding by half its relief keeps
            // the sphere in proportion to the node. It still grows with depth, but slowly, not
            // by 2x a level, and it is still a containing sphere, up to the normal's divergence
            // across the patch. The pad is also a real share of the working set: rough ground
            // splits further out, so MaxResidentChunks has to clear the working set measured
            // with it (WorkingSetTests), not the geometry alone.
            //
            // The float sum and difference are deliberate: they are what the selector computed
            // from its stored float heights before this was shared, bit for bit.
            //
            // Flattened, the sphere is the flattened node's: the vertices move by the same map
            // (LodVertical.MapPoint, and the shader's copy of it), so a vertex inside the true
            // sphere's height range is inside this one, which is all the boundary proof uses.
            centre += (double3)normal * vertical.MapHeight(0.5 * (minHeight + maxHeight));
            radius += vertical.MapRelief(0.5 * (maxHeight - minHeight));

            return new NodeSphere(centre, radius);
        }

        public static LodMath Create(in SurfaceDef surface, in HeightParams p, float splitFactor,
                                     float morphStartFraction, float hysteresis,
                                     float preloadFactor, int maxDepth)
            => Create(p.S0, SurfaceMath.MaxNodeSizeSpread(surface), splitFactor, morphStartFraction,
                      hysteresis, preloadFactor, maxDepth);

        public static LodMath Create(double s0, double sizeSpread, float splitFactor,
                                     float morphStartFraction, float hysteresis,
                                     float preloadFactor, int maxDepth)
        {
            if (!(s0 > 0.0) || double.IsInfinity(s0))
                throw new ArgumentOutOfRangeException(nameof(s0),
                    "LodMath: the depth-0 node size must be finite and positive.");
            if (!(splitFactor > 0f))
                throw new ArgumentOutOfRangeException(nameof(splitFactor),
                    "LodMath: split factor must be positive.");
            if (maxDepth < 0)
                throw new ArgumentOutOfRangeException(nameof(maxDepth),
                    "LodMath: maximum depth cannot be negative.");
            // The upper bound matters as much as the lower one, and neither failure is loud.
            // Past NodeId.MaxAddressableDepth, Span evaluates 1 << 31 == int.MinValue and the
            // UV accessors return small negative numbers, so a node lands somewhere plausible
            // but wrong; past 31 the shader's _SonomaMorphRanges runs out and its clamp pins
            // the chunk at k = 1, drawing it permanently morphed onto its parent. Refused here
            // for the same reason HeightParams.Create refuses an oversized resolution: at
            // setup, where it can still be read as a configuration error.
            if (maxDepth > NodeId.MaxAddressableDepth)
                throw new ArgumentOutOfRangeException(nameof(maxDepth),
                    "LodMath: maximum depth is beyond what NodeId can address; see " +
                    "NodeId.MaxAddressableDepth. Depth 19 already reaches metre-scale vertex " +
                    "spacing on an Earth-sized cube sphere at resolution 33.");
            if (!(hysteresis >= 1f))
                throw new ArgumentOutOfRangeException(nameof(hysteresis),
                    "LodMath: hysteresis must be at least 1; below 1 a node collapses closer " +
                    "than it splits and oscillates every frame.");
            if (!(preloadFactor >= 1f))
                throw new ArgumentOutOfRangeException(nameof(preloadFactor),
                    "LodMath: preload factor must be at least 1, or children are requested " +
                    "only after the split has already been decided.");
            if (!(sizeSpread >= 1.0) || double.IsInfinity(sizeSpread))
                throw new ArgumentOutOfRangeException(nameof(sizeSpread),
                    "LodMath: node size spread must be at least 1; see SurfaceMath.MaxNodeSizeSpread.");
            // Two bounds, and the tighter one wins. Nesting alone requires frac <= 0.5: the
            // fine side reaches k = 1 at end_d while the coarse side stays at 0 until
            // start_{d-1} = 2*end_d*(1 - frac). Node extent then tightens it further, because
            // a coarse leaf's own patch reaches past its bounding-sphere distance -- see
            // MaxMorphStartFraction. Refused here rather than shipped, because the symptom is
            // a hairline seam along every LOD boundary that is very easy to blame on
            // something else.
            //
            // Only the geometry is refused here. The terrain's share of the same budget is
            // MaxHalfRelief, and it is checked where the terrain is known rather than guessed
            // -- LodSelector.OnChunkReady -- because a Create-time bound on fbm relief has to
            // be several times the truth to be safe, and would refuse usable worlds.
            float ceiling = MaxMorphStartFraction(splitFactor, hysteresis, sizeSpread);
            if (!(morphStartFraction > 0f) || morphStartFraction > ceiling)
                throw new ArgumentOutOfRangeException(nameof(morphStartFraction),
                    "LodMath: morph start fraction is above what this split factor, hysteresis " +
                    "and surface allow, so the coarse side of a LOD boundary would start " +
                    "morphing before the fine side has finished. Raise SplitFactor, lower " +
                    "HysteresisFactor, or lower MorphStartFraction; see " +
                    "LodMath.MaxMorphStartFraction for the ceiling.");

            return new LodMath
            {
                S0                 = s0,
                SizeSpread         = sizeSpread,
                SplitFactor        = splitFactor,
                MorphStartFraction = morphStartFraction,
                Hysteresis         = hysteresis,
                PreloadFactor      = preloadFactor,
                MaxDepth           = maxDepth,
            };
        }
    }
}
