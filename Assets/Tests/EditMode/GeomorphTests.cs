using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The geomorph invariant: a child driven to full morph *is* its parent.
    //
    // M2 wrote morph targets into TEXCOORD2/TEXCOORD3 on every vertex and had no way to
    // check them -- nothing read them until M3b. This is that check, and it is the reason
    // the `(i00, i11, i10), (i00, i01, i11)` triangulation is load-bearing and must not be
    // swapped for a flipping scheme: the correspondence below only works because every
    // child cell triangulates the same way round.
    //
    // Editor-only: it drives the real Burst jobs and a real Mesh.MeshData.
    public class GeomorphTests
    {
        // A plane tile rather than the Earth-radius sphere, so vertex magnitudes stay in the
        // hundreds and the tolerances below can be tight enough to mean something. The
        // correspondence itself is topology-independent -- it is arithmetic on vertex
        // indices, not geometry.
        const double TileSize   = 4096.0;
        const int    Resolution = 9;
        const int    Depth      = 2;

        // Positions are floats around two *different* double anchors, so they cannot be
        // bit-identical the way the (u, v) parameters in LodMathTests are. At this tile size
        // the float step is about 6e-5 m and each side contributes one, so 1e-3 m leaves
        // roughly four hundred times the expected error -- tight enough that landing on the
        // wrong vertex, which would be tens of metres out, cannot slip through.
        const double PositionTolerance = 1e-3;
        const double NormalTolerance   = 1e-3;

        SurfaceDef   _surface;
        RootQuad[]   _roots;
        HeightParams _params;

        [SetUp]
        public void SetUp()
        {
            _surface = SurfaceDef.PlaneGrid(TileSize, 1, 1);
            _roots   = SurfaceMath.BuildRoots(_surface);
            _params  = HeightParams.Create(_surface, Resolution, 0.0, 12, 200f, 0.5f, 2f, 42u);
        }

        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        // The shipped shaping over this test's small world: a slope wavelength and clearings among its
        // octaves, 4,096 m to 2 m, and ground at sea level or under wooded too.
        static CoverConfig Cover()
        {
            var c = MacroTests.CoverConfig;
            c.SlopeWavelength = 300.0; c.ClearingWavelength = 600.0; c.SeaLevel = -2000.0;
            c.ForestSlopeStart = 0.5f; c.ForestSlopeEnd = 3f;
            return c;
        }

        // The milestone's headline test.
        //
        // Two claims, and both matter. The first is that each child vertex's morph target is
        // the parent vertex it corresponds to -- position and normal, not just position, or
        // the shading pops at the swap even when the silhouette does not. The second is that
        // once every vertex has moved there, the child's triangles *are* the parent's: three
        // out of every four child cells collapse to zero area, and the fourth reproduces a
        // parent cell with the same winding.
        //
        // Run twice: with no macro layer, and over a real one with biomes. With a base height,
        // the invariant also needs the coarse job to read the *parent's* macro level -- the
        // child's own level carries one more macro octave, and every swap up to the top level
        // would pop by it. The child here is at depth 3, the top of a four-level pyramid, where
        // the two levels differ. With biomes, the band gains and the climate come from that
        // level too: the morph target's weights are the parent's, byte for byte (C6), and its
        // height carries the parent's band gains.
        [Test]
        public void ChildAtFullMorphEqualsParent()
        {
            using var none = MacroMaps.Disabled();
            CheckChildAtFullMorphEqualsParent(none, "no macro layer");

            // Four biomes around the climate this layer generates, temperature 15 +- 5 degrees and
            // moisture across 0..1, each scaling the bands differently, and ruggedness on top.
            _params = _params.WithBands(1000.0, 100.0);
            var config = new MacroConfig
            {
                LevelCount = 4, Wavelength0 = 0.0, Persistence = 0.5f, BaseHeightScale = 400f,
                EquatorTemperature = 15f, PoleTemperature = 15f, LapseRate = 6.5f, TemperatureNoise = 5f,
                MoistureNoise = 1.5f, RuggednessNoise = 1.5f, Seed = 7u,
                Biomes = new[]
                {
                    new BiomeConfig { Temperature = 10f, Moisture = 0.3f, Gain = new float3(-0.2f, -0.5f, 0.2f), Cover = new float3(0.3f, 0.2f, 0.5f) },
                    new BiomeConfig { Temperature = 20f, Moisture = 0.3f, Gain = new float3(0.3f, 0.0f, -0.4f), Cover = new float3(0.9f, 0.2f, 0.5f) },
                    new BiomeConfig { Temperature = 10f, Moisture = 0.7f, Gain = new float3(0.0f, 0.4f, 0.0f), Cover = new float3(0.6f, 0.2f, 0.5f) },
                    new BiomeConfig { Temperature = 20f, Moisture = 0.7f, Gain = new float3(-0.5f, 0.2f, 0.5f), Cover = new float3(0.7f, 0.2f, 0.5f) },
                },
                Cover = Cover(),
                BiomeSharpness = 2, TemperatureScale = 5f, MoistureScale = 0.25f,
                RuggednessGainMin = -0.5f, RuggednessGainMax = 0.5f,
            };
            using var macro = MacroMaps.Build(_surface, _roots, MacroParams.Create(_surface, _params, config));
            var layout = macro.Params.Layout;
            Assert.AreNotEqual(layout.MacroLevel(Depth), layout.MacroLevel(Depth + 1),
                "the parent and child read the same macro level, so the test cannot tell them apart");

            // The layer really moves the ground and mixes the biomes, or the second run proves
            // nothing new.
            var flat  = Build(new NodeId(0, Depth, 1, 2), none);
            var hilly = Build(new NodeId(0, Depth, 1, 2), macro);
            int moved = 0;
            var climates = new System.Collections.Generic.HashSet<uint>();
            for (int k = 0; k < Resolution * Resolution; k++)
            {
                if (math.abs(hilly.Verts[k].TopoElevation.w - flat.Verts[k].TopoElevation.w) > 1f) moved++;
                climates.Add(hilly.Verts[k].Climate);
            }
            Assert.Greater(moved, Resolution * Resolution / 2, "the macro layer barely changes the heights");
            Assert.Greater(climates.Count, Resolution, "the climate barely varies across the chunk");
            var covers = new System.Collections.Generic.HashSet<uint>();
            for (int k = 0; k < Resolution * Resolution; k++) covers.Add(hilly.Verts[k].Cover & 0xFFFFu);
            Assert.Greater(covers.Count, 10, "the cover barely varies across the chunk");
            Assert.IsTrue(System.Array.TrueForAll(flat.Verts, v => v.Cover == 0u && v.Climate == 0u && v.MorphClimate == 0u),
                "a world with no macro layer carries climate or cover");

            CheckChildAtFullMorphEqualsParent(macro, "a four-level macro layer with biomes");

            // And the water of Coast chunks (ocean-a, the parent plan's test 8): every water morph
            // target is the parent's water vertex, and the surviving water triangles are the
            // parent's. An overlap and waves far past the relief make every chunk Coast, so parent
            // and children all draw both grids.
            var everywhere = new OceanParams
            {
                Enabled = true, SeaLevel = 37.5, SeaLevelFloat = 37.5f, TerrainOverlap = 1e6f, WaveAmplitude = 1e6f,
            };
            CheckChildAtFullMorphEqualsParent(macro, "a four-level macro layer with biomes, and a sea", everywhere);

            // And with continents and their detail cutoff (Docs/Continents_Plan.md, Task 5): the
            // continent height is in every level both jobs read, and both drop the same octaves. The
            // cutoff, 1,024 m, drops octaves 0-2, which the parent's band limit, octave 4, includes,
            // so the coarse job's sum really is cut; micro cells of 512 m are eight texels across.
            var withBands = _params;
            _params = _params.WithContinentalCutoff(1024.0, 0f);
            Assert.AreEqual(3, _params.FirstOctave, "the cutoff");
            Assert.LessOrEqual(_params.FirstOctave, _params.MaxOctave(Depth), "the parent keeps no cut octave");
            config.Continents = new ContinentConfig
            {
                Seed = 5u, MacroCells = 6, MicroCells = 64, ContinentCount = 2,
                DecayMin = 0.5f, DecayMax = 0.75f, ElevationFloor = 0.1f, ScoreNoise = 0.25f, LandFraction = 0.4f,
                WarpAmplitude = 0.5f, WarpWavelength = 2f, CoastWidth = 1f,
                LandHeight = 300f, OceanDepth = 500f, InteriorRise = 0.8f,
            };
            var p = MacroParams.Create(_surface, _params, config);
            using var continents = MacroMaps.Build(_surface, _roots, p, ContinentParams.Create(_surface, p, config));

            var cut = Build(new NodeId(0, Depth, 1, 2), continents);
            int changed = 0;
            for (int k = 0; k < Resolution * Resolution; k++)
                if (math.abs(cut.Verts[k].TopoElevation.w - hilly.Verts[k].TopoElevation.w) > 1f) changed++;
            Assert.Greater(changed, Resolution * Resolution / 2, "the continents barely change the heights");

            CheckChildAtFullMorphEqualsParent(continents, "a macro layer with continents and a detail cutoff");

            // And with the gully term's slope damping (M5c, E6): octave k's damping depends only on
            // the octaves before it, so the parent's sum is still a prefix of the child's. Octave 2
            // and finer are damped, which the parent's band limit, octave 4, includes, and the
            // damping is strong enough here to move the ground.
            _params = withBands.WithGullies(50f, withBands.OctaveWavelength0 / 4.0, 0f);
            Assert.AreEqual(2, _params.GullyStartOctave, "the gully start");
            var gullied = Build(new NodeId(0, Depth, 1, 2), macro);
            int damped = 0;
            for (int k = 0; k < Resolution * Resolution; k++)
                if (math.abs(gullied.Verts[k].TopoElevation.w - hilly.Verts[k].TopoElevation.w) > 0.01f) damped++;
            Assert.Greater(damped, Resolution * Resolution / 2, "the slope damping barely changes the heights");

            CheckChildAtFullMorphEqualsParent(macro, "a macro layer with biomes and slope damping");

            // And with the steered stripes (G2) on top: octave k's stripes depend only on the terms
            // before k, so the parent's sum is still a prefix. Octaves 2 to 4 carry stripes, inside the
            // parent's band limit, and they really move the ground.
            var damping = _params;
            _params = damping.WithSteeredGullies(0.8f, withBands.OctaveWavelength0 / 4.0, 3, 0.05f, 0f);
            Assert.AreEqual(2, _params.StripeStartOctave, "the stripe start");
            var striped = Build(new NodeId(0, Depth, 1, 2), macro);
            int stripedMoved = 0;
            for (int k = 0; k < Resolution * Resolution; k++)
                if (math.abs(striped.Verts[k].TopoElevation.w - gullied.Verts[k].TopoElevation.w) > 0.01f) stripedMoved++;
            TestContext.WriteLine($"the stripes move {stripedMoved} of {Resolution * Resolution} vertices");
            Assert.Greater(stripedMoved, Resolution * Resolution / 2, "the stripes barely change the heights");

            CheckChildAtFullMorphEqualsParent(macro, "a macro layer with biomes, slope damping and steered stripes");

            // And with the shore rule (Docs/Shore_Stability_Plan.md): the coarse job applies the
            // parent's rule, so the morph target is still the parent's vertex. The sea at the chunk's
            // median height puts half its vertices on either side, and the rule really moves some.
            var heights = new float[Resolution * Resolution];
            for (int k = 0; k < heights.Length; k++) heights[k] = hilly.Verts[k].TopoElevation.w;
            System.Array.Sort(heights);
            _params = withBands.WithShore(heights[heights.Length / 2], 2, 0.0);
            var shored = Build(new NodeId(0, Depth, 1, 2), macro);
            int flipped = 0;
            for (int k = 0; k < Resolution * Resolution; k++)
                if (shored.Verts[k].TopoElevation.w != hilly.Verts[k].TopoElevation.w) flipped++;
            TestContext.WriteLine($"the shore rule moves {flipped} of {Resolution * Resolution} vertices");
            Assert.Greater(flipped, 0, "the shore rule moves nothing");

            CheckChildAtFullMorphEqualsParent(macro, "a macro layer with biomes and the shore rule");

            // And over eroded maps with the wet-floor damping, so the coarse job's morph target
            // carries the parent's wetness. Erosion carries octaves 0 .. 3 at three levels, so the
            // gully term starts at octave 4, the parent's band limit, which it damps.
            config.LevelCount = 3;
            config.Continents = null;
            config.Erosion    = ErosionBuildTests.Incising(2000f);
            var wetParams = withBands.WithGullies(50f, withBands.OctaveWavelength0 / 16.0, 4f);
            Assert.AreEqual(4, wetParams.GullyStartOctave, "the wet gully start");
            var ep = MacroParams.Create(_surface, wetParams, config);
            using var eroded = MacroMaps.Build(_surface, _roots, ep, ContinentParams.Create(_surface, ep, config),
                                               wetParams, ErosionParams.Create(_surface, wetParams, ep, config));
            float wettest = 0f;
            for (int k = 0; k < eroded.Drainage.Length; k++) wettest = math.max(wettest, eroded.Drainage[k].x);
            Assert.Greater(wettest, 0.3f, "the eroded maps are too dry for the coupling to show");

            _params = withBands.WithGullies(50f, withBands.OctaveWavelength0 / 16.0, 0f);
            var dryChunk = Build(new NodeId(0, Depth, 1, 2), eroded);
            _params = wetParams;
            var wetChunk = Build(new NodeId(0, Depth, 1, 2), eroded);
            int wetMoved = 0;
            for (int k = 0; k < Resolution * Resolution; k++)
                if (wetChunk.Verts[k].TopoElevation.w != dryChunk.Verts[k].TopoElevation.w) wetMoved++;
            TestContext.WriteLine($"wettest texel {wettest:F2}; the wet-floor damping moves {wetMoved} of {Resolution * Resolution} vertices");
            Assert.Greater(wetMoved, 0, "the wet-floor damping moves nothing");

            CheckChildAtFullMorphEqualsParent(eroded, "eroded maps with slope damping and wet-floor damping");

            // And the stripes' wet fade over the same maps: the coarse job's target carries the
            // parent's wetness for it too.
            _params = wetParams.WithSteeredGullies(0.8f, withBands.OctaveWavelength0 / 16.0, 2, 0.05f, 3f);
            CheckChildAtFullMorphEqualsParent(eroded, "eroded maps with steered stripes and their wet fade");
            _params = withBands;
        }

        void CheckChildAtFullMorphEqualsParent(MacroMaps macro, string label, OceanParams ocean = default)
        {
            int R    = Resolution;
            int half = (R - 1) / 2;

            // Off-centre on purpose, so a bug that only works for quadrant 0 or for a node at
            // the origin has somewhere to show.
            var parentNode = new NodeId(0, Depth, 1, 2);
            var parent     = Build(parentNode, macro, ocean: ocean);
            if (ocean.Enabled) Assert.AreEqual(ChunkKind.Coast, parent.Kind, $"{label}: the parent");

            for (int q = 0; q < 4; q++)
            {
                var childNode = parentNode.Child(q);
                var child     = Build(childNode, macro, ocean: ocean);
                int qu = q & 1, qv = (q >> 1) & 1;
                if (ocean.Enabled)
                {
                    Assert.AreEqual(ChunkKind.Coast, child.Kind, $"{label}: quadrant {q}");
                    CheckWaterMorphsToTheParent(parent, child, qu, qv, ocean.SeaLevelFloat, $"{label}, quadrant {q}");
                }

                double worstPosition = 0.0, worstNormal = 0.0;

                // Claim 1: every child vertex's morph target is a real parent vertex.
                for (int j = 0; j < R; j++)
                for (int i = 0; i < R; i++)
                {
                    var cv = child.Verts[j * R + i];
                    var pv = parent.Verts[ParentIndex(qv, j, R) * R + ParentIndex(qu, i, R)];

                    // Compared in absolute world space: the two chunks store their vertices
                    // relative to different double anchors, so the local floats are not
                    // comparable directly.
                    double3 morphed = child.Anchor  + (double3)(float3)cv.MorphPosition.xyz;
                    double3 target  = parent.Anchor + (double3)pv.Position;

                    double dp = math.distance(morphed, target);
                    double dn = math.distance((double3)(float3)cv.MorphNormalElevation.xyz,
                                              (double3)pv.Normal);
                    worstPosition = math.max(worstPosition, dp);
                    worstNormal   = math.max(worstNormal,   dn);

                    Assert.Less(dp, PositionTolerance,
                        $"{label}, quadrant {q} vertex ({i},{j}): morph target is {dp:E3} m from the " +
                        "parent vertex it should coincide with");
                    Assert.Less(dn, NormalTolerance,
                        $"{label}, quadrant {q} vertex ({i},{j}): morph normal differs from the parent " +
                        $"normal by {dn:E3}");

                    // The depth packed into TEXCOORD2.w is what indexes the shader's range
                    // array; a wrong value there morphs the chunk against another depth's
                    // distances and cracks at the boundary.
                    Assert.AreEqual((float)childNode.Depth, cv.MorphPosition.w, 0f,
                        $"{label}, quadrant {q} vertex ({i},{j}): wrong depth packed into TEXCOORD2.w");

                    // And the elevation the shader blends its bands towards is the parent's
                    // own elevation -- bit-identical, not merely close, because both come
                    // from the same pure height function at the same band limit on a
                    // bit-identical surface position.
                    Assert.AreEqual(pv.TopoElevation.w, cv.MorphNormalElevation.w, 0f,
                        $"{label}, quadrant {q} vertex ({i},{j}): morph elevation is not the parent's");

                    // And the biome weights the shader blends towards are the parent's own, byte
                    // for byte, for the same reason: without them the colour pops at the swap
                    // where the geometry does not.
                    Assert.AreEqual(pv.Climate, cv.MorphClimate,
                        $"{label}, quadrant {q} vertex ({i},{j}): morph climate {cv.MorphClimate:X8} is not " +
                        $"the parent's {pv.Climate:X8}");
                    // The cover's morph half too (M7, C3).
                    Assert.AreEqual(pv.Cover & 0xFFFFu, cv.Cover >> 16,
                        $"{label}, quadrant {q} vertex ({i},{j}): morph cover {cv.Cover >> 16:X4} is not " +
                        $"the parent's {pv.Cover & 0xFFFFu:X4}");
                }

                // Claim 2: the fully morphed child triangulates exactly as the parent does.
                int surviving = 0;
                for (int cj = 0; cj < R - 1; cj++)
                for (int ci = 0; ci < R - 1; ci++)
                {
                    int a00 = ParentIndex(qv, cj,     R) * R + ParentIndex(qu, ci,     R);
                    int a10 = ParentIndex(qv, cj,     R) * R + ParentIndex(qu, ci + 1, R);
                    int a01 = ParentIndex(qv, cj + 1, R) * R + ParentIndex(qu, ci,     R);
                    int a11 = ParentIndex(qv, cj + 1, R) * R + ParentIndex(qu, ci + 1, R);

                    bool oddCell = (ci & 1) == 1 && (cj & 1) == 1;
                    if (!oddCell)
                    {
                        // Three cells in four collapse: at least two corners of each
                        // triangle land on the same parent vertex.
                        Assert.IsTrue(Degenerate(a00, a11, a10) && Degenerate(a00, a01, a11),
                            $"{label}, quadrant {q} cell ({ci},{cj}) should collapse at full morph but " +
                            "still spans distinct parent vertices");
                        continue;
                    }

                    // The fourth reproduces a parent cell -- the same three indices in the
                    // same order, so the winding survives and the mesh does not turn itself
                    // inside out halfway through the morph.
                    int pi = qu * half + ci / 2;
                    int pj = qv * half + cj / 2;
                    int p00 = pj * R + pi,       p10 = pj * R + pi + 1;
                    int p01 = (pj + 1) * R + pi, p11 = (pj + 1) * R + pi + 1;

                    Assert.IsFalse(Degenerate(a00, a11, a10) || Degenerate(a00, a01, a11),
                        $"{label}, quadrant {q} cell ({ci},{cj}) should survive at full morph but is degenerate");
                    Assert.AreEqual(new[] { p00, p11, p10 }, new[] { a00, a11, a10 },
                        $"{label}, quadrant {q} cell ({ci},{cj}): first triangle is not the parent's");
                    Assert.AreEqual(new[] { p00, p01, p11 }, new[] { a00, a01, a11 },
                        $"{label}, quadrant {q} cell ({ci},{cj}): second triangle is not the parent's");
                    surviving++;
                }

                Assert.AreEqual(half * half, surviving,
                    $"{label}, quadrant {q}: the surviving cells do not tile the parent quadrant");

                TestContext.WriteLine(
                    $"{label}, quadrant {q}: worst position error {worstPosition:E3} m, " +
                    $"worst normal error {worstNormal:E3}, {surviving} surviving cells");
            }
        }

        // The water half of two Coast chunks, parent and child, at [n, 2n): each child water vertex's
        // morph target is the parent water vertex it corresponds to, its morph normal is that
        // vertex's normal to the bit (both are the base normal at the same surface parameter), and
        // every child water triangle that survives full morph is one of the parent's water
        // triangles, read from the parent's own index buffer.
        void CheckWaterMorphsToTheParent(ChunkJobRunner.Built parent, ChunkJobRunner.Built child,
                                         int qu, int qv, float sea, string label)
        {
            int R = Resolution, n = ChunkMeshLayout.VertexCount(R), I = ChunkMeshLayout.IndexCount(R);
            int ToParent(int v) { int g = v - n; return n + ParentIndex(qv, g / R, R) * R + ParentIndex(qu, g % R, R); }
            int floors = 0;

            for (int j = 0; j < R; j++)
            for (int i = 0; i < R; i++)
            {
                var cv = child.Verts[n + j * R + i];
                var pv = parent.Verts[ToParent(n + j * R + i)];
                double dp = math.distance(child.Anchor + (double3)cv.MorphPosition.xyz, parent.Anchor + (double3)pv.Position);
                Assert.Less(dp, PositionTolerance,
                    $"{label}, water vertex ({i},{j}): morph target is {dp:E3} m from the parent's water vertex");
                Assert.AreEqual(pv.Normal, cv.MorphNormalElevation.xyz,
                    $"{label}, water vertex ({i},{j}): morph normal is not the parent water vertex's");
                Assert.AreEqual(sea, cv.TopoElevation.w, $"{label}, water vertex ({i},{j}): elevation");
                // ocean-b, B5: the floor morphs too, so the child's morph-target floor is the parent's
                // own floor at that vertex, byte for byte.
                Assert.AreEqual(pv.Climate, cv.MorphClimate,
                    $"{label}, water vertex ({i},{j}): the morph target's floor is not the parent's floor");
                if (cv.Climate != 0u) floors++;
            }
            Assert.Greater(floors, R, $"{label}: almost every water vertex is on dry ground, so the floor is barely tested");

            var parentTriangles = new System.Collections.Generic.HashSet<(int, int, int)>();
            for (int t = I; t < 2 * I; t += 3)
                parentTriangles.Add((parent.Indices[t], parent.Indices[t + 1], parent.Indices[t + 2]));

            int surviving = 0, gridIndices = (R - 1) * (R - 1) * 6;
            for (int t = I; t < I + gridIndices; t += 3)
            {
                int a = ToParent(child.Indices[t]), b = ToParent(child.Indices[t + 1]), c = ToParent(child.Indices[t + 2]);
                if (Degenerate(a, b, c)) continue;
                Assert.IsTrue(parentTriangles.Contains((a, b, c)),
                    $"{label}: child water triangle {(t - I) / 3} survives as ({a},{b},{c}), which the parent does not draw");
                surviving++;
            }
            int half = (R - 1) / 2;
            Assert.AreEqual(2 * half * half, surviving, $"{label}: the surviving water triangles do not tile the parent quadrant");
        }

        // Child vertex index -> parent vertex index along one axis, for the even sub-grid.
        // Odd child vertices share their even neighbour's target, which is what collapses
        // three cells in four.
        static int ParentIndex(int quadrant, int i, int R) => (quadrant * (R - 1) + (i & ~1)) / 2;

        static bool Degenerate(int a, int b, int c) => a == b || b == c || a == c;

        // The morph has to run in every pass. Morphing only ForwardLit leaves shadows and
        // the depth prepass on the unmorphed geometry, and the result -- shadow acne and
        // depth-test dropouts along LOD boundaries -- looks nothing like the cause, so it
        // is worth a cheap guard rather than an afternoon.
        [Test]
        public void ShaderMorphsInEveryPass()
        {
            string source = ShaderSource.Load("SonomaTerrainTriplanar.shader");
            Assert.IsTrue(source.Contains("_SonomaMorphRanges"),
                "the shader declares no morph range array");

            // All four passes agreeing on k needs more than all four calling SonomaMorph:
            // they have to measure the distance from the same point. _WorldSpaceCameraPos is
            // not that point. URP restores it for the main-light shadow pass explicitly
            // (MainLightShadowCasterPass calls ShadowUtils.SetCameraPosition, commented "not
            // set for passes executed before normal rendering") and AdditionalLightsShadow-
            // CasterPass does not, so a scene with a shadow-casting point or spot light and no
            // shadowed directional light renders the ShadowCaster pass against whatever was
            // last bound -- a stale frame, or another camera -- and casts shadows from
            // geometry at a morph state ForwardLit never drew. Same shadow-acne-along-LOD-
            // boundaries failure this test exists to prevent, reached from the other side.
            //
            // Scoped to the function body, because the comment above it names the builtin it
            // is deliberately not using. The body ends at its matching brace, whatever the
            // indentation of the file it lives in (SonomaCommon.hlsl, since ocean-a).
            int fnStart = source.IndexOf("float SonomaMorphFactorAt(", System.StringComparison.Ordinal);
            Assert.Greater(fnStart, 0, "SonomaMorphFactorAt is missing from the shader");
            int fnEnd = -1;
            for (int i = source.IndexOf('{', fnStart), open = 0; i >= 0 && i < source.Length; i++)
            {
                if (source[i] == '{') open++;
                else if (source[i] == '}' && --open == 0) { fnEnd = i; break; }
            }
            Assert.Greater(fnEnd, fnStart, "SonomaMorphFactorAt has no body");

            string factor = source.Substring(fnStart, fnEnd - fnStart);
            Assert.IsTrue(factor.Contains("_SonomaViewPosition"),
                "the morph distance is not measured from the view position TerrainRoot pushes");
            Assert.IsFalse(factor.Contains("_WorldSpaceCameraPos"),
                "the morph distance is measured from _WorldSpaceCameraPos, which URP does not " +
                "set for the additional-lights shadow pass; see TerrainRoot.PushShaderGlobals");
            // And measured in the flattened world the selector selected in (LodVertical): the
            // vertex moved by _SonomaLodVertical along its topology up before the distance is
            // taken. A pass that measured the true vertex against the flattened camera would
            // pick a k that is neither world's, and nothing else here would notice.
            Assert.IsTrue(factor.Contains("_SonomaLodVertical"),
                "the morph distance is not taken in the flattened world LodSelector selects in; " +
                "see LodVertical");
            // Read as LodVertical.ShaderParams packs it, x the flatten and y the anchor, which
            // LodVerticalTests holds to MapPoint. Swapping the components on either side would
            // flatten the vertices by a map the selector never used, and only one of the two
            // tests would see it.
            Assert.IsTrue(factor.Contains("_SonomaLodVertical.x * (elevation - _SonomaLodVertical.y)"),
                "SonomaMorphFactorAt no longer reads _SonomaLodVertical as (Flatten, Anchor); see " +
                "LodVertical.ShaderParams");

            // Every pass of every shader drawn on the terrain's nodes morphs, from the one
            // SonomaMorphFactor in SonomaCommon.hlsl (ocean-a): the sea morphing by any other k than
            // the ground beside it opens a gap along the coast at every LOD boundary. So neither
            // shader defines the function itself; each includes it.
            foreach (var (shader, passes) in ShaderSource.NodeShaders)
            {
                string raw = ShaderSource.Raw(shader);
                StringAssert.DoesNotMatch(@"float\s+SonomaMorphFactor(At)?\s*\(", raw,
                    $"{shader} defines its own SonomaMorphFactor instead of SonomaCommon.hlsl's");
                StringAssert.Contains("#include \"SonomaCommon.hlsl\"", raw, $"{shader} does not include the morph");

                string spliced = ShaderSource.Load(shader);
                foreach (string pass in passes)
                {
                    int start = spliced.IndexOf("Name \"" + pass + "\"", System.StringComparison.Ordinal);
                    Assert.Greater(start, 0, $"{shader}: pass {pass} is missing");

                    int end = spliced.IndexOf("ENDHLSL", start, System.StringComparison.Ordinal);
                    Assert.Greater(end, start, $"{shader}: pass {pass} has no HLSL block");

                    string body = spliced.Substring(start, end - start);
                    Assert.IsTrue(body.Contains("SonomaMorph"),
                        $"{shader}: pass {pass} does not apply the geomorph");
                    Assert.IsTrue(body.Contains("TEXCOORD2"),
                        $"{shader}: pass {pass} does not read the morph attribute");
                    Assert.IsTrue(body.Contains("TEXCOORD1"),
                        $"{shader}: pass {pass} does not read the topology up and elevation the morph flattens by");

                    // The waves (ocean-b): every ocean pass displaces after the morph, the morphed
                    // position and normal, faded by the effective depth depth - k (B2). A pass that
                    // displaced before the morph, by depth alone or not at all would draw a surface
                    // the other passes do not: depth-test dropouts on the sea. The terrain displaces
                    // nothing.
                    if (shader == "SonomaOcean.shader")
                    {
                        int morph    = body.IndexOf("float k = SonomaMorph(positionOS, normalOS,", System.StringComparison.Ordinal);
                        int displace = body.IndexOf("SonomaWaveDisplace(", System.StringComparison.Ordinal);
                        Assert.Greater(morph, 0, $"{shader}: pass {pass} does not morph the position and normal and keep k");
                        Assert.Greater(displace, morph, $"{shader}: pass {pass} does not displace the waves after the morph");
                        StringAssert.IsMatch(@"SonomaWaveDisplace\(positionOS,\s*normalOS,\s*\w+\.morphPos\.w - k,", body,
                            $"{shader}: pass {pass} does not displace the morphed vertex by the effective depth, depth - k");
                    }
                    else
                        StringAssert.DoesNotContain("SonomaWaveDisplace", body, $"{shader}: pass {pass} displaces waves");
                }
            }
            StringAssert.DoesNotContain("SonomaWaves.hlsl", ShaderSource.Raw("SonomaTerrainTriplanar.shader"),
                "the terrain includes the waves");
            StringAssert.Contains("#include \"SonomaWaves.hlsl\"", ShaderSource.Raw("SonomaOcean.shader"),
                "the ocean does not include the waves");
        }

        // C6 and C9, and M7's C1, from the shader source: ForwardLit reads the climate and its morph
        // target only under _SONOMA_BIOMES, a local shader_feature, and blends them on the same
        // k as the geometry, unpacked first, since the bytes of a 16-bit value do not blend. Colour is
        // read only there, so the other passes stay as they were. A source check, like the one
        // above, because every way this goes wrong is silent: an unmorphed climate pops colour at
        // the swap, a global keyword leaks between scenes in the Editor, and a multi_compile builds
        // the variant for SampleScene's material too.
        [Test]
        public void ShaderMorphsTheClimate()
        {
            string source = ShaderSource.Load("SonomaTerrainTriplanar.shader");

            int start = source.IndexOf("Name \"ForwardLit\"", System.StringComparison.Ordinal);
            int end   = source.IndexOf("ENDHLSL", start, System.StringComparison.Ordinal);
            Assert.Greater(start, 0, "ForwardLit is missing");
            string lit = source.Substring(start, end - start);

            StringAssert.Contains("#pragma shader_feature_local _SONOMA_BIOMES", lit,
                "the biome path must be a local shader_feature, not a global or a multi_compile");
            // Both declarations inside one #if block -- [^#] keeps the match from running past its
            // #endif, and lets the declarations carry trailing comments.
            StringAssert.IsMatch(@"#if defined\(_SONOMA_BIOMES\)[^#]*float4 climate\s*:\s*COLOR;[^#]*float4 morphClimate\s*:\s*TEXCOORD0;[^#]*#endif",
                lit, "ForwardLit does not read COLOR and TEXCOORD0 under the keyword");
            StringAssert.IsMatch(@"o\.climate\s*=\s*lerp\(SonomaUnpackClimate\(input\.climate\),\s*SonomaUnpackClimate\(input\.morphClimate\),\s*k\)", lit,
                "the climate is not blended towards its morph target on the morph's k");
            StringAssert.Contains("SonomaBiomeColor(input.climate)", lit, "the ground colour does not read the biome colours");

            // The colours are a global, outside the per-material constant buffer.
            int cbStart = source.IndexOf("CBUFFER_START(UnityPerMaterial)", System.StringComparison.Ordinal);
            int cbEnd   = source.IndexOf("CBUFFER_END", cbStart, System.StringComparison.Ordinal);
            StringAssert.DoesNotContain("_SonomaBiomeColors", source.Substring(cbStart, cbEnd - cbStart),
                "_SonomaBiomeColors is in UnityPerMaterial; it is a global TerrainRoot pushes");
            StringAssert.Contains($"#define SONOMA_MAX_BIOMES {Biomes.MaxBiomes} ", source, "the shader's table is another size");
            StringAssert.Contains("float4 _SonomaBiomeColors[SONOMA_MAX_BIOMES];", source);

            foreach (string pass in new[] { "ShadowCaster", "DepthOnly", "DepthNormals" })
            {
                int s = source.IndexOf("Name \"" + pass + "\"", System.StringComparison.Ordinal);
                int e = source.IndexOf("ENDHLSL", s, System.StringComparison.Ordinal);
                StringAssert.DoesNotContain("_SONOMA_BIOMES", source.Substring(s, e - s),
                    $"{pass} has no colour to blend, and a keyword there only multiplies variants");
                StringAssert.DoesNotContain("_SONOMA_SKY", source.Substring(s, e - s),
                    $"{pass} has no colour to light or haze, and a keyword there only multiplies variants");
            }
        }

        // The sky (M5b), from the shader source, for the biome path's reasons: a local
        // shader_feature in ForwardLit, so SampleScene's material never builds it; its per-scene
        // values globals, outside the per-material constant buffer, since four scenes with four
        // skies share one material; and the plain path's world-space SH ambient left as it was,
        // so SampleScene draws as it did.
        [Test]
        public void ShaderSkyIsAForwardLitFeature()
        {
            string source = ShaderSource.Load("SonomaTerrainTriplanar.shader");

            int start = source.IndexOf("Name \"ForwardLit\"", System.StringComparison.Ordinal);
            int end   = source.IndexOf("ENDHLSL", start, System.StringComparison.Ordinal);
            string lit = source.Substring(start, end - start);

            StringAssert.Contains("#pragma shader_feature_local _SONOMA_SKY", lit,
                "the sky path must be a local shader_feature, not a global or a multi_compile");
            StringAssert.IsMatch(@"#else\s*//[^\n]*\n\s*half3 direct  = [^\n]*\n\s*half3 ambient = albedo \* SampleSH\(N\) \* 0\.5;", lit,
                "the plain path's ambient has changed, and SampleScene draws with it");

            int cbStart = source.IndexOf("CBUFFER_START(UnityPerMaterial)", System.StringComparison.Ordinal);
            int cbEnd   = source.IndexOf("CBUFFER_END", cbStart, System.StringComparison.Ordinal);
            string cb   = source.Substring(cbStart, cbEnd - cbStart);
            foreach (string global in new[] { "_SonomaSurface", "_SonomaAirRayleigh", "_SonomaAirMie", "_SonomaSunAbove" })
            {
                StringAssert.Contains("float4 " + global + ";", lit, $"ForwardLit does not declare {global}");
                StringAssert.DoesNotContain(global, cb, $"{global} is in UnityPerMaterial; it is a global TerrainRoot pushes");
            }

            // The atmosphere's model lights the ground (Docs/Atmosphere_Plan.md, A6): the sun through
            // the air, the model's ambient and its aerial perspective, all from the shared include.
            int frag = lit.IndexOf("half4 Frag(", System.StringComparison.Ordinal);
            int sky  = lit.IndexOf("#if defined(_SONOMA_SKY)", frag, System.StringComparison.Ordinal);
            string skyPath = lit.Substring(sky, lit.IndexOf("#else", sky, System.StringComparison.Ordinal) - sky);
            StringAssert.Contains("SonomaSunLight(positionAbs, topoUp, ml.direction)", skyPath, "the ground is not lit by the sun through the air");
            StringAssert.Contains("SonomaAmbient(N, topoUp, positionAbs, ml.direction)", skyPath, "the ground's ambient is not the model's");
            StringAssert.Contains("lands   = direct + ambient;", skyPath, "the ground's light is not the sum of the two");
            StringAssert.Contains("SonomaAerialPerspective(lands, input.positionWS, ml.direction, ml.color)", skyPath,
                "the ground is not hazed by the model's aerial perspective");
            StringAssert.IsMatch(@"#else\s*//[^\n]*\n\s*half3 direct  = albedo \* ml\.color \* \(ml\.distanceAttenuation \* ml\.shadowAttenuation\) \* NdotL;", lit,
                "the plain path's direct light has changed, and SampleScene draws with it");
            StringAssert.DoesNotContain("_SonomaSkyAmbient", source, "the ground still reads the old constant ambient");
        }

        // The skirt the real ChunkMeshJob hangs, with a nonzero fraction and chord sag: the drop
        // it reports is ChunkMeshLayout.SkirtDrop of the relief it measured, every skirt bottom
        // sits exactly that far below its top along the top's topology up, its morph target
        // likewise, and the vertex bounds it reports are the box round every vertex and morph
        // target, skirts included -- the culling bounds GenerationScheduler sets. The skirt tests
        // in StressSceneTests price the drop through the same ChunkMeshLayout calls; this is what
        // ties those calls to the job.
        [Test]
        public void JobHangsTheSkirtItReports()
        {
            using var none = MacroMaps.Disabled();
            const float SkirtDepth = 1.5f, Fraction = 0.8f, Sag = 7.25f;
            var built = Build(new NodeId(0, Depth, 1, 2), none, SkirtDepth, Fraction, Sag);
            int R = Resolution;

            float minH = built.HeightBounds[0], maxH = built.HeightBounds[1], drop = built.HeightBounds[2];
            Assert.Greater(maxH - minH, 1f, "the chunk is flat, so the relief term is not exercised");
            Assert.AreEqual(ChunkMeshLayout.SkirtDrop(SkirtDepth, Fraction, maxH - minH, Sag), drop, drop * 1e-6,
                "the job's drop is not SkirtDrop of the relief it measured");

            for (int edge = 0; edge < 4; edge++)
            for (int k = 0; k < R; k++)
            {
                var top    = built.Verts[ChunkMeshLayout.SkirtTopIndex(R, edge, k)];
                var bottom = built.Verts[ChunkMeshLayout.SkirtBottomIndex(R, edge, k)];
                float3 up  = top.TopoElevation.xyz;
                Assert.Less(math.length(top.Position - up * drop - bottom.Position), 1e-4f,
                    $"edge {edge}, post {k}: the skirt bottom is not {drop} m below its top");
                Assert.Less(math.length(top.MorphPosition.xyz - up * drop - bottom.MorphPosition.xyz), 1e-4f,
                    $"edge {edge}, post {k}: the skirt bottom's morph target is not {drop} m below its top's");
            }

            float3 lo = float.MaxValue, hi = float.MinValue;
            foreach (var v in built.Verts)
            {
                lo = math.min(lo, math.min(v.Position, v.MorphPosition.xyz));
                hi = math.max(hi, math.max(v.Position, v.MorphPosition.xyz));
            }
            Assert.AreEqual(lo, built.VertexBounds[0], "the reported bounds' minimum is not the vertices'");
            Assert.AreEqual(hi, built.VertexBounds[1], "the reported bounds' maximum is not the vertices'");
        }

        // -- Building a chunk through the real job path ------------------------

        ChunkJobRunner.Built Build(NodeId node, MacroMaps macro, float skirtDepth = 0f, float skirtFraction = 0f,
                                   float chordSag = 0f, OceanParams ocean = default, float waterSkirtDrop = 0f)
            => ChunkJobRunner.Build(_surface, _roots, _params, node, macro, skirtDepth, skirtFraction, chordSag,
                                    ocean, waterSkirtDrop);
    }
}
