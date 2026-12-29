using System;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The ocean through the real mesh job (Docs/Ocean_A_Plan.md, Step 4): the kind it decides, the
    // water it writes, the water's skirt, and the mesh it writes with no ocean.
    //
    // Editor-only: it drives the real Burst jobs and a real Mesh.MeshData, through ChunkJobRunner.
    public class OceanChunkTests
    {
        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        // An overlap and waves far past any relief here, so every chunk is Coast and draws both grids;
        // a sea far above it, with no overlap, so every chunk is Ocean.
        static OceanParams Coast(float sea) => new OceanParams
            { Enabled = true, SeaLevel = sea, SeaLevelFloat = sea, TerrainOverlap = 1e6f, WaveAmplitude = 1e6f };
        static OceanParams Ocean(float sea) => new OceanParams
            { Enabled = true, SeaLevel = sea, SeaLevelFloat = sea };

        // A1, on EarthStress's real terrain: its eroded maps from the Burst build, its height
        // parameters and its sea, over a sweep of depth-7 nodes on every face (80 km chunks). For each,
        // the test takes the drawn range from the sample jobs' own heights -- the fine grid and the
        // morph targets -- classifies it, and holds the mesh job to that: the range it reports, the
        // kind, the vertex and index counts, the submeshes, and which grid is where. The sweep must
        // find all three kinds, so it finds its nodes from the terrain as built rather than from
        // hand-picked addresses a retune of the continents could move.
        [Test]
        public void JobDecidesTheKindFromWhatItDraws()
        {
            var m     = MacroTests.For("EarthStress");
            var hp    = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
            var c     = m.ErodedConfig;
            var p     = MacroParams.Create(m.Surface, hp, c);
            var roots = SurfaceMath.BuildRoots(m.Surface);
            using var maps = MacroMaps.Build(m.Surface, roots, p, ContinentParams.Create(m.Surface, p, c),
                                             hp, ErosionParams.Create(m.Surface, hp, p, c));
            float sea   = m.Erosion.Value.BaseLevel;
            var   ocean = OceanParams.Create(true, sea, 0f, hp.Resolution, maps.MaxAbsHeight(hp), true, sea);

            int R = hp.Resolution, n = ChunkMeshLayout.VertexCount(R), I = ChunkMeshLayout.IndexCount(R);
            const int Depth = 7, Across = 6;
            var counts = new int[3];
            for (int q = 0; q < roots.Length; q++)
            for (int y = 0; y < Across; y++)
            for (int x = 0; x < Across; x++)
            {
                int span = 1 << Depth;
                var node = new NodeId(q, Depth, (2 * x + 1) * span / (2 * Across), (2 * y + 1) * span / (2 * Across));
                var b    = ChunkJobRunner.Build(m.Surface, roots, hp, node, maps, ocean: ocean);
                string at = $"node q{node.Quad} d{node.Depth} ({node.X},{node.Y})";

                float lo = float.MaxValue, hi = float.MinValue;
                for (int j = 0; j < R; j++)
                for (int i = 0; i < R; i++)
                {
                    float h = b.Heights[ChunkJobRunner.Sample(i, j, R)], hc = b.CoarseHeights[ChunkJobRunner.CoarseSample(i, j, R)];
                    lo = math.min(lo, math.min(h, hc));
                    hi = math.max(hi, math.max(h, hc));
                }
                var kind = ChunkKinds.Classify(lo, hi, ocean.SeaLevelFloat, ocean.TerrainOverlap, ocean.WaveAmplitude);
                Assert.AreEqual(lo, b.HeightBounds[ChunkMeshJob.DrawnLoSlot], $"{at}: the drawn range's low end");
                Assert.AreEqual(hi, b.HeightBounds[ChunkMeshJob.DrawnHiSlot], $"{at}: the drawn range's high end");
                Assert.AreEqual(kind, b.Kind, $"{at}: drawn range {lo:F0} .. {hi:F0} m against a sea at {sea} m");
                counts[(int)kind]++;

                Assert.AreEqual(ChunkMeshLayout.VertexCount(R, kind), b.Verts.Length,  $"{at}: {kind} vertices");
                Assert.AreEqual(ChunkMeshLayout.IndexCount(R, kind),  b.Indices.Length, $"{at}: {kind} indices");
                Assert.AreEqual(kind == ChunkKind.Coast ? 2 : 1, b.SubMeshes.Length,     $"{at}: {kind} submeshes");
                for (int s = 0; s < b.SubMeshes.Length; s++)
                {
                    Assert.AreEqual(s * I, b.SubMeshes[s].indexStart, $"{at}: submesh {s} start");
                    Assert.AreEqual(I,     b.SubMeshes[s].indexCount, $"{at}: submesh {s} count");
                    Assert.AreEqual(0,     b.SubMeshes[s].baseVertex, $"{at}: submesh {s} base vertex");
                }

                // Which grid is where: the terrain's elevation is the height, the water's the sea.
                int k0 = ChunkJobRunner.Sample(R / 2, R / 2, R), v0 = (R / 2) * R + R / 2;
                if (kind != ChunkKind.Ocean)
                    Assert.AreEqual(b.Heights[k0], b.Verts[v0].TopoElevation.w, $"{at}: terrain at [0, n)");
                if (kind != ChunkKind.Land)
                    Assert.AreEqual(ocean.SeaLevelFloat,
                        b.Verts[ChunkMeshLayout.WaterBase(R, kind) + v0].TopoElevation.w, $"{at}: water at its base");
                if (kind == ChunkKind.Coast)
                    Assert.AreEqual(n, ChunkMeshLayout.WaterBase(R, kind));
            }
            TestContext.WriteLine($"Earth, {6 * Across * Across} depth-{Depth} nodes: " +
                                  $"{counts[0]} Land, {counts[1]} Coast, {counts[2]} Ocean");
            Assert.Greater(counts[(int)ChunkKind.Land],  0, "the sweep found no Land chunk");
            Assert.Greater(counts[(int)ChunkKind.Coast], 0, "the sweep found no Coast chunk");
            Assert.Greater(counts[(int)ChunkKind.Ocean], 0, "the sweep found no Ocean chunk");
        }

        // C1 and A8: every water vertex is the base surface point offset along its normal by the sea
        // level, SurfaceMath's analytic surface and not an interpolation, to within the float
        // rounding of an anchor-relative position. On all three topologies, at a Coast chunk's water
        // base and an Ocean chunk's. Inside a cylinder the normal points at the axis, so the sea there
        // lies at the radius less the sea level.
        [Test]
        public void SeaSurfaceIsTheBaseSurfaceOffset()
        {
            var surfaces = new[]
            {
                (name: "CubeSphere", s: SurfaceDef.CubeSphere(1000.0)),
                (name: "PlaneGrid",  s: SurfaceDef.PlaneGrid(4096.0, 1, 1)),
                (name: "Cylinder",   s: SurfaceDef.Cylinder(1000.0, 4000.0, 8)),
            };
            using var none = MacroMaps.Disabled();
            foreach (var (name, s) in surfaces)
            {
                var roots = SurfaceMath.BuildRoots(s);
                var hp    = HeightParams.Create(s, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
                var node  = new NodeId(0, 3, 2, 5);
                int R     = hp.Resolution;

                foreach (var (ocean, kind) in new[] { (Coast(15f), ChunkKind.Coast), (Ocean(500f), ChunkKind.Ocean) })
                {
                    var b = ChunkJobRunner.Build(s, roots, hp, node, none, ocean: ocean);
                    Assert.AreEqual(kind, b.Kind, $"{name}: the sea at {ocean.SeaLevel} m");
                    int wb = ChunkMeshLayout.WaterBase(R, kind);
                    double worst = 0.0;
                    for (int j = 0; j < R; j++)
                    for (int i = 0; i < R; i++)
                    {
                        ChunkGrid.VertexUV(node, i, j, R, out double u, out double v);
                        SurfaceMath.SurfaceFrame(s, roots[0], u, v, out double3 point, out float3 normal);
                        double3 sea   = point + (double3)normal * ocean.SeaLevel;
                        var     vert  = b.Verts[wb + j * R + i];
                        double3 drawn = b.Anchor + (double3)vert.Position;
                        double  tol   = 4e-7 * (math.length((double3)vert.Position) + 1.0);
                        double  d     = math.distance(drawn, sea);
                        worst = math.max(worst, d / tol);
                        Assert.Less(d, tol, $"{name} {kind}, water vertex ({i},{j}) is {d:E3} m off the sea surface");
                        // Burst's trigonometry is not managed code's to the last bit (CLAUDE.md), so
                        // the base normal is compared to a float's rounding, not to the bit.
                        Assert.Less(math.distance(normal, vert.Normal), 1e-6f,
                            $"{name} {kind}, water vertex ({i},{j}): the normal is not the base surface's");
                    }
                    TestContext.WriteLine($"{name} {kind}: worst {worst:F3} of the tolerance");
                }
            }
        }

        // The water's skirt, as JobHangsTheSkirtItReports checks the terrain's: every water skirt
        // bottom, and its morph target, hangs ChunkMeshLayout.WaterSkirtDrop below its top along the
        // top's up, the terrain's skirts in the same chunk keep the terrain's drop, and the reported
        // bounds are the box round every vertex of both grids and their morph targets.
        [Test]
        public void WaterSkirtHangsItsDrop()
        {
            var s     = SurfaceDef.CubeSphere(1000.0);
            var roots = SurfaceMath.BuildRoots(s);
            var hp    = HeightParams.Create(s, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
            using var none = MacroMaps.Disabled();
            const float SkirtDepth = 1.5f, Fraction = 0.8f, Sag = 7.25f;
            float waterDrop = ChunkMeshLayout.WaterSkirtDrop(SkirtDepth, Fraction, Sag);
            Assert.AreEqual(SkirtDepth + Sag, waterDrop, 1e-5f, "the water's drop has no relief term");

            var b = ChunkJobRunner.Build(s, roots, hp, new NodeId(1, 3, 2, 5), none, SkirtDepth, Fraction, Sag,
                                         Coast(10f), waterDrop);
            Assert.AreEqual(ChunkKind.Coast, b.Kind);
            int R = hp.Resolution, n = ChunkMeshLayout.VertexCount(R);
            float drop = b.HeightBounds[2];
            Assert.AreEqual(ChunkMeshLayout.SkirtDrop(SkirtDepth, Fraction, b.HeightBounds[1] - b.HeightBounds[0], Sag),
                            drop, drop * 1e-6, "the terrain's drop");

            foreach (var (wb, d, what) in new[] { (0, drop, "terrain"), (n, waterDrop, "water") })
            for (int edge = 0; edge < 4; edge++)
            for (int k = 0; k < R; k++)
            {
                var top    = b.Verts[wb + ChunkMeshLayout.SkirtTopIndex(R, edge, k)];
                var bottom = b.Verts[wb + ChunkMeshLayout.SkirtBottomIndex(R, edge, k)];
                float3 up  = top.TopoElevation.xyz;
                Assert.Less(math.length(top.Position - up * d - bottom.Position), 1e-4f,
                    $"{what} edge {edge}, post {k}: the skirt bottom is not {d} m below its top");
                Assert.Less(math.length(top.MorphPosition.xyz - up * d - bottom.MorphPosition.xyz), 1e-4f,
                    $"{what} edge {edge}, post {k}: the skirt bottom's morph target is not {d} m below its top's");

                // ocean-b: the water's skirt bottoms carry the flag the shader leaves undisplaced, over
                // the top's floor; the terrain's carry their top's climate untouched.
                uint expected = wb == 0 ? top.Climate : top.Climate | ChunkMeshLayout.WaterSkirtFlag;
                Assert.AreEqual(expected, bottom.Climate, $"{what} edge {edge}, post {k}: the skirt bottom's COLOR");
                Assert.AreEqual(top.MorphClimate, bottom.MorphClimate, $"{what} edge {edge}, post {k}: the skirt bottom's TEXCOORD0");
                Assert.AreEqual(top.Cover, bottom.Cover, $"{what} edge {edge}, post {k}: the skirt bottom's TEXCOORD4");
                if (wb != 0) Assert.AreEqual(0u, top.Cover, $"{what} edge {edge}, post {k}: water with cover");
                if (wb != 0)
                    Assert.AreEqual(0u, top.Climate & ChunkMeshLayout.WaterSkirtFlag,
                        $"water edge {edge}, post {k}: a grid vertex carries the skirt flag");
            }

            float3 lo = float.MaxValue, hi = float.MinValue;
            foreach (var v in b.Verts)
            {
                lo = math.min(lo, math.min(v.Position, v.MorphPosition.xyz));
                hi = math.max(hi, math.max(v.Position, v.MorphPosition.xyz));
            }
            Assert.AreEqual(lo, b.VertexBounds[0], "the reported bounds' minimum is not the vertices'");
            Assert.AreEqual(hi, b.VertexBounds[1], "the reported bounds' maximum is not the vertices'");
        }

        // B6: the culling box is the terrain's vertices boxed as before, together with the water's
        // padded by WaveDisplacement along every axis, so a wave moved as far as it can go is still
        // inside it. A Coast chunk and an Ocean chunk, a flat sea's box unpadded, and a Land chunk's
        // box the same with or without waves.
        [Test]
        public void JobPadsTheWaterBoundsByTheWaves()
        {
            var s     = SurfaceDef.CubeSphere(1000.0);
            var roots = SurfaceMath.BuildRoots(s);
            var hp    = HeightParams.Create(s, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
            using var none = MacroMaps.Disabled();
            var node = new NodeId(1, 3, 2, 5);
            const float Displacement = 3.25f;

            foreach (var (ocean, kind) in new[] { (Coast(10f), ChunkKind.Coast), (Ocean(1e5f), ChunkKind.Ocean) })
            {
                var flat  = ocean;
                var waves = ocean; waves.WaveDisplacement = Displacement;
                var bf = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0f, 0f, flat,  1f);
                var bw = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0f, 0f, waves, 1f);
                Assert.AreEqual(kind, bf.Kind);
                Assert.AreEqual(kind, bw.Kind);

                int R = hp.Resolution, wb = ChunkMeshLayout.WaterBase(R, kind);
                float3 tlo = float.MaxValue, thi = float.MinValue, wlo = float.MaxValue, whi = float.MinValue;
                for (int v = 0; v < bw.Verts.Length; v++)
                {
                    var x = bw.Verts[v];
                    if (v < wb) { tlo = math.min(tlo, math.min(x.Position, x.MorphPosition.xyz)); thi = math.max(thi, math.max(x.Position, x.MorphPosition.xyz)); }
                    else        { wlo = math.min(wlo, math.min(x.Position, x.MorphPosition.xyz)); whi = math.max(whi, math.max(x.Position, x.MorphPosition.xyz)); }
                }
                Assert.AreEqual(math.min(tlo, wlo), bf.VertexBounds[0], $"{kind}: a flat sea's box is the vertices'");
                Assert.AreEqual(math.max(thi, whi), bf.VertexBounds[1], $"{kind}: a flat sea's box is the vertices'");
                Assert.AreEqual(math.min(tlo, wlo - Displacement), bw.VertexBounds[0], $"{kind}: the waves' box minimum");
                Assert.AreEqual(math.max(thi, whi + Displacement), bw.VertexBounds[1], $"{kind}: the waves' box maximum");

                // Every water vertex moved by the displacement along any axis, either way, is inside.
                for (int v = wb; v < bw.Verts.Length; v++)
                for (int axis = 0; axis < 3; axis++)
                foreach (float sign in new[] { -1f, 1f })
                {
                    float3 p = bw.Verts[v].Position;
                    p[axis] += sign * Displacement;
                    Assert.IsTrue(math.all(p >= bw.VertexBounds[0]) && math.all(p <= bw.VertexBounds[1]),
                        $"{kind}: water vertex {v} moved {sign * Displacement} m along axis {axis} leaves the box");
                }
            }

            // A Land chunk draws no water, so the waves leave its box alone.
            var land  = Ocean(-1e5f);
            var landW = land; landW.WaveDisplacement = Displacement;
            var a = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0f, 0f, land,  1f);
            var c = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0f, 0f, landW, 1f);
            Assert.AreEqual(ChunkKind.Land, a.Kind);
            Assert.AreEqual(a.VertexBounds[0], c.VertexBounds[0]);
            Assert.AreEqual(a.VertexBounds[1], c.VertexBounds[1]);
        }

        // Ground rule 1: with no ocean the job writes the mesh it always did. Held to
        // FrozenChunkMeshJob, main's job before ocean-a, with the buffers set as main's scheduler
        // set them: vertices, indices, the one submesh and both bounds, byte for byte, on all three
        // topologies (the cube sphere's winding flips), with a skirt fraction and a chord sag, and
        // over a macro layer with biomes, so the climates and the morph targets' climates are compared
        // too. A first version compared the new code with itself, which a change to code both paths
        // share passes (PR #20's review, finding 6).
        //
        // Then the terrain half of a Coast chunk of the same node is that same mesh.
        [Test]
        public void OceanOffBuildsTodaysMesh()
        {
            using var none = MacroMaps.Disabled();
            var cube  = SurfaceDef.CubeSphere(1000.0);
            var plane = SurfaceDef.PlaneGrid(100.0, 2, 2);
            var ring  = SurfaceDef.Cylinder(1000.0, 4000.0, 8);
            var hp    = HeightParams.Create(cube, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
            MatchesTheMeshBeforeTheOcean(cube,  hp, new NodeId(4, 3, 6, 1), none, "cube sphere");
            MatchesTheMeshBeforeTheOcean(plane, HeightParams.Create(plane, 9, 0.0, 12, 20f, 0.5f, 2f, 42u),
                                         new NodeId(3, 2, 1, 3), none, "plane grid");
            MatchesTheMeshBeforeTheOcean(ring,  HeightParams.Create(ring, 9, 0.0, 12, 20f, 0.5f, 2f, 42u),
                                         new NodeId(5, 2, 3, 0), none, "cylinder");

            var banded = hp.WithBands(1000.0, 100.0);
            var config = new MacroConfig
            {
                LevelCount = 4, Wavelength0 = 0.0, Persistence = 0.5f, BaseHeightScale = 400f,
                EquatorTemperature = 15f, PoleTemperature = 15f, LapseRate = 6.5f, TemperatureNoise = 5f,
                MoistureNoise = 1.5f, RuggednessNoise = 1.5f, Seed = 7u,
                Biomes = new[]
                {
                    new BiomeConfig { Temperature = 10f, Moisture = 0.3f, Gain = new float3(-0.2f, -0.5f, 0.2f) },
                    new BiomeConfig { Temperature = 20f, Moisture = 0.3f, Gain = new float3(0.3f, 0.0f, -0.4f) },
                    new BiomeConfig { Temperature = 10f, Moisture = 0.7f, Gain = new float3(0.0f, 0.4f, 0.0f) },
                    new BiomeConfig { Temperature = 20f, Moisture = 0.7f, Gain = new float3(-0.5f, 0.2f, 0.5f) },
                },
                BiomeSharpness = 2, TemperatureScale = 5f, MoistureScale = 0.25f,
                RuggednessGainMin = -0.5f, RuggednessGainMax = 0.5f,
            };
            using var macro = MacroMaps.Build(cube, SurfaceMath.BuildRoots(cube), MacroParams.Create(cube, banded, config));
            var biomes = MatchesTheMeshBeforeTheOcean(cube, banded, new NodeId(4, 3, 6, 1), macro, "cube sphere with biomes");
            Assert.IsTrue(Array.Exists(biomes.Verts, v => v.Climate != biomes.Verts[0].Climate),
                "the biomes put the same climate on every vertex, so the climates are not being compared");

            var s     = cube;
            var roots = SurfaceMath.BuildRoots(s);
            var node  = new NodeId(4, 3, 6, 1);
            int R = hp.Resolution, n = ChunkMeshLayout.VertexCount(R), I = ChunkMeshLayout.IndexCount(R);

            var off   = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0.5f, 3f);
            var coast = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, 0.5f, 3f, Coast(5f), 4f);

            for (int k = 0; k < n; k++)
                Assert.IsTrue(SameBits(off.Verts[k], coast.Verts[k]),
                    $"vertex {k} differs between no ocean and a Coast chunk's terrain");
            for (int k = 0; k < I; k++)
                Assert.AreEqual(off.Indices[k], coast.Indices[k], $"index {k}");
            for (int k = 0; k < 3; k++)
                Assert.AreEqual(BitConverter.SingleToInt32Bits(off.HeightBounds[k]),
                                BitConverter.SingleToInt32Bits(coast.HeightBounds[k]), $"HeightBounds[{k}]");
        }

        // One node built twice, by the job with no ocean and by the frozen one, with a fraction and
        // the surface's real chord sag at its depth, as the scheduler hands them over.
        static ChunkJobRunner.Built MatchesTheMeshBeforeTheOcean(in SurfaceDef s, in HeightParams hp, NodeId node,
                                                                 MacroMaps macro, string label)
        {
            var   roots = SurfaceMath.BuildRoots(s);
            int   R     = hp.Resolution, n = ChunkMeshLayout.VertexCount(R), I = ChunkMeshLayout.IndexCount(R);
            float sag   = (float)ChunkMeshLayout.ChordSag(s, LodMath.NominalSize(hp.S0, node.Depth), R);

            var now = ChunkJobRunner.Build(s, roots, hp, node, macro, 1f, 0.5f, sag);
            var was = ChunkJobRunner.Build(s, roots, hp, node, macro, 1f, 0.5f, sag, beforeOcean: true);

            Assert.AreEqual(ChunkKind.Land, now.Kind, label);
            Assert.AreEqual(n, now.Verts.Length, $"{label}: vertices");
            Assert.AreEqual(I, now.Indices.Length, $"{label}: indices");
            for (int k = 0; k < n; k++)
                Assert.IsTrue(SameBits(was.Verts[k], now.Verts[k]), $"{label}: vertex {k} is not the one main wrote");
            CollectionAssert.AreEqual(was.Indices, now.Indices, $"{label}: the indices");

            Assert.AreEqual(1, now.SubMeshes.Length, $"{label}: submeshes");
            Assert.AreEqual(was.SubMeshes[0].indexStart, now.SubMeshes[0].indexStart, $"{label}: submesh start");
            Assert.AreEqual(was.SubMeshes[0].indexCount, now.SubMeshes[0].indexCount, $"{label}: submesh count");
            Assert.AreEqual(was.SubMeshes[0].baseVertex, now.SubMeshes[0].baseVertex, $"{label}: submesh base vertex");
            Assert.AreEqual(was.SubMeshes[0].topology,   now.SubMeshes[0].topology,   $"{label}: submesh topology");

            for (int k = 0; k < 3; k++)
                Assert.AreEqual(BitConverter.SingleToInt32Bits(was.HeightBounds[k]),
                                BitConverter.SingleToInt32Bits(now.HeightBounds[k]), $"{label}: HeightBounds[{k}]");
            for (int k = 0; k < 2; k++)
                Assert.IsTrue(math.all(math.asuint(was.VertexBounds[k]) == math.asuint(now.VertexBounds[k])),
                    $"{label}: VertexBounds[{k}]");
            return now;
        }

        static bool SameBits(TerrainVertex a, TerrainVertex b) =>
            math.all(math.asuint(a.Position) == math.asuint(b.Position)) &&
            math.all(math.asuint(a.Normal)   == math.asuint(b.Normal)) &&
            a.Climate == b.Climate && a.MorphClimate == b.MorphClimate && a.Cover == b.Cover &&
            math.all(math.asuint(a.TopoElevation)        == math.asuint(b.TopoElevation)) &&
            math.all(math.asuint(a.MorphPosition)        == math.asuint(b.MorphPosition)) &&
            math.all(math.asuint(a.MorphNormalElevation) == math.asuint(b.MorphNormalElevation));
    }
}
