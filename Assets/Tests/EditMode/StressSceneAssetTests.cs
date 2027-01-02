using System.Globalization;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.Rendering.Universal;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;
using static Sonoma.Tests.StressSceneTests;

namespace Sonoma.Tests
{
    // StressSceneTests' constants are hand copies of the four stress scenes' assets and
    // TerrainRoots, which is what lets it run out of Editor. This holds the copies to the files,
    // as EarthSettingsAssetTests does for EarthStress, so retuning a scene without re-deriving its
    // tests fails here rather than nowhere.
    //
    // Editor-only: it loads the assets through AssetDatabase.
    public class StressSceneAssetTests
    {
        [Test]
        public void ConstantsMatchTheAssets()
        {
            foreach (var sc in All)
            {
                var s = AssetDatabase.LoadAssetAtPath<TerrainSettings>(sc.Asset);
                Assert.IsNotNull(s, $"{sc.Asset} is missing or is not a TerrainSettings");

                Assert.AreEqual(Resolution,       s.ChunkResolution,    $"{sc.Asset}: ChunkResolution");
                Assert.AreEqual(sc.MaxDepth,      s.MaxDepth,           $"{sc.Asset}: MaxDepth");
                Assert.AreEqual(sc.HeightScale,   s.HeightScale,        $"{sc.Asset}: HeightScale");
                Assert.AreEqual(sc.SplitFactor,   s.SplitFactor,        $"{sc.Asset}: SplitFactor");
                Assert.AreEqual(Hysteresis,       s.HysteresisFactor,   $"{sc.Asset}: HysteresisFactor");
                Assert.AreEqual(sc.MorphStart,    s.MorphStartFraction, $"{sc.Asset}: MorphStartFraction");
                Assert.AreEqual(Preload,          s.PreloadFactor,      $"{sc.Asset}: PreloadFactor");
                Assert.AreEqual(sc.LodVerticalScale, s.LodVerticalScale, $"{sc.Asset}: LodVerticalScale");
                Assert.AreEqual(sc.Budget,        s.MaxResidentChunks,  $"{sc.Asset}: MaxResidentChunks");
                Assert.IsTrue(s.SkirtsEnabled,                          $"{sc.Asset}: SkirtsEnabled");
                Assert.AreEqual(SkirtDepth,       s.SkirtDepth,         $"{sc.Asset}: SkirtDepth");
                Assert.AreEqual(sc.SkirtFraction, s.SkirtFraction,      $"{sc.Asset}: SkirtFraction");
                Assert.AreEqual(0.0,              s.OctaveWavelength0,  $"{sc.Asset}: OctaveWavelength0");
                Assert.AreEqual(sc.OctaveCount,   s.OctaveCount,        $"{sc.Asset}: OctaveCount");
                Assert.AreEqual(sc.Persistence,   s.Persistence,        $"{sc.Asset}: Persistence");
                Assert.AreEqual(Lacunarity,       s.Lacunarity,         $"{sc.Asset}: Lacunarity");
                Assert.AreEqual(Seed,             s.Seed,               $"{sc.Asset}: Seed");
                Assert.AreEqual(sc.RoughnessCrossover, s.RoughnessCrossover, $"{sc.Asset}: RoughnessCrossover");
                Assert.AreEqual(sc.FinePersistence,    s.FinePersistence,    $"{sc.Asset}: FinePersistence");
                Assert.AreEqual(sc.GullyDamping,         s.GullyDamping,         $"{sc.Asset}: GullyDamping");
                Assert.AreEqual(sc.GullyStartWavelength, s.GullyStartWavelength, $"{sc.Asset}: GullyStartWavelength");
                Assert.AreEqual(sc.WetFloorDamping,      s.WetFloorDamping,      $"{sc.Asset}: WetFloorDamping");
                Assert.AreEqual(sc.GullyAmplitude,       s.GullyAmplitude,       $"{sc.Asset}: GullyAmplitude");
                Assert.AreEqual(sc.GullyWavelength,      s.GullyWavelength,      $"{sc.Asset}: GullyWavelength");
                Assert.AreEqual(sc.GullyOctaves,         s.GullyOctaves,         $"{sc.Asset}: GullyOctaves");
                Assert.AreEqual(sc.GullySlope,           s.GullySlope,           $"{sc.Asset}: GullySlope");
                Assert.AreEqual(sc.WetGullyFade,         s.WetGullyFade,         $"{sc.Asset}: WetGullyFade");
            }
        }

        // ocean-a, the parent plan's test 11: every stress scene has an ocean, at its erosion's base
        // level (A3) -- one number in two homes, so a retune of one fails here before TerrainRoot
        // refuses the scene -- with the shared waves and the overlap they need (ocean-b), and its
        // TerrainRoot draws it with Ocean.mat.
        // SampleScene has no ocean, no erosion and no ocean material. The scenes are read as text
        // through SceneConfig, as the other scene checks are.
        [Test]
        public void StressScenesHaveTheirOcean()
        {
            var scenes = new System.Collections.Generic.List<(string Name, string Asset)>
                { ("EarthStress", "Assets/Settings/EarthTerrainSettings.asset") };
            foreach (var sc in All) scenes.Add((sc.Name, sc.Asset));
            string ocean = AssetDatabase.AssetPathToGUID(OceanMaterial);
            Assert.IsNotEmpty(ocean, $"{OceanMaterial} is missing");
            var waves = AssetDatabase.LoadAssetAtPath<OceanWaveSettings>(OceanWavesAsset);
            Assert.IsNotNull(waves, $"{OceanWavesAsset} is missing");
            double amplitude = Sonoma.Core.Generation.OceanWaves.MaxAmplitude(
                Sonoma.Core.Generation.OceanWaves.Build(waves.ToConfig()));
            // The shallows show the terrain through the water down to _ShoreFadeDepth, and an Ocean
            // chunk, everything deeper than the overlap, draws no terrain to show.
            float shoreFade = AssetDatabase.LoadAssetAtPath<UnityEngine.Material>(OceanMaterial).GetFloat("_ShoreFadeDepth");

            foreach (var (name, path) in scenes)
            {
                var s = AssetDatabase.LoadAssetAtPath<TerrainSettings>(path);
                Assert.IsNotNull(s, $"{path} is missing or is not a TerrainSettings");
                Assert.IsTrue(s.Ocean, $"{path}: Ocean");
                Assert.IsNotNull(s.Macro != null ? s.Macro.Erosion : null, $"{path}: every stress scene erodes");
                Assert.AreEqual((double)s.Macro.Erosion.BaseLevel, s.SeaLevel, $"{path}: SeaLevel against BaseLevel");
                // ocean-b (B6): every stress scene's sea has the shared waves, and an overlap of their
                // amplitude rounded up to the next tenth of a metre. Less, and TerrainRoot refuses
                // the scene; much more buys Coast chunks, two grids each, for nothing.
                Assert.AreEqual(waves, s.Waves, $"{path}: Waves");
                Assert.GreaterOrEqual((double)s.OceanTerrainOverlap, amplitude, $"{path}: an overlap under the waves");
                Assert.Less((double)s.OceanTerrainOverlap, amplitude + 0.1, $"{path}: an overlap past the waves rounded up");
                Assert.LessOrEqual(shoreFade, s.OceanTerrainOverlap,
                    $"{path}: {OceanMaterial}'s _ShoreFadeDepth reaches past the overlap, into Ocean chunks with no terrain");
                // The shore rule (Docs/Shore_Stability_Plan.md, amendment 3): two depths finer, and at
                // least the depth of 20 km nodes.
                Assert.AreEqual(2, s.ShoreLead, $"{path}: ShoreLead");
                Assert.AreEqual(20000.0, s.ShoreReferenceSize, $"{path}: ShoreReferenceSize");
                Assert.AreEqual(ocean, SceneConfig.Field(SceneConfig.TerrainRoot(name), "OceanMaterial",
                                                         @"\{fileID: 2100000, guid: ([0-9a-f]{32}), type: 2\}"),
                                $"{name}'s TerrainRoot does not draw the sea with {OceanMaterial}");
            }
            Assert.AreEqual(68.0, AssetDatabase.LoadAssetAtPath<TerrainSettings>(
                "Assets/Settings/TerrariumTerrainSettings.asset").SeaLevel, "the terrarium's sea");

            var sample = AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset");
            Assert.IsFalse(sample.Ocean, "SampleScene has no ocean");
            Assert.AreEqual(0.0, sample.SeaLevel, "SampleScene's sea level");
            Assert.IsNull(sample.Waves, "SampleScene has no waves");
            Assert.AreEqual(0, sample.ShoreLead, "SampleScene has no shore rule");
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(SceneConfig.TerrainRoot("SampleScene"),
                               @"OceanMaterial: \{fileID: [1-9]"),
                           "SampleScene's TerrainRoot has an ocean material");
        }

        const string OceanMaterial   = "Assets/Materials/Ocean.mat";
        const string OceanWavesAsset = "Assets/Settings/OceanWaves.asset";

        // Each scene runs its own asset, on the surface the constants describe.
        [Test]
        public void ScenesRunTheirAssets()
        {
            var ci = CultureInfo.InvariantCulture;
            foreach (var sc in All)
            {
                string root = SceneConfig.TerrainRoot(sc.Name);
                SceneConfig.Settings(root, out string path);
                Assert.AreEqual(sc.Asset, path, $"{sc.Name}'s TerrainRoot points at another settings asset");

                var s = sc.Surface;
                Assert.AreEqual((int)s.Type, int.Parse(SceneConfig.Field(root, "Topology", @"(\d+)"), ci), $"{sc.Name}: Topology");
                Assert.AreEqual(s.Radius, double.Parse(SceneConfig.Field(root, "Radius", @"(\S+)"), ci), $"{sc.Name}: Radius");
                if (s.Type == SurfaceType.Cylinder)
                {
                    Assert.AreEqual(s.Length, double.Parse(SceneConfig.Field(root, "Length", @"(\S+)"), ci), $"{sc.Name}: Length");
                    Assert.AreEqual(s.Cols, int.Parse(SceneConfig.Field(root, "Cols", @"(\d+)"), ci), $"{sc.Name}: Cols");
                    Assert.AreEqual(s.Rows, int.Parse(SceneConfig.Field(root, "Rows", @"(\d+)"), ci), $"{sc.Name}: Rows");
                }
                else
                    Assert.AreEqual("1", SceneConfig.Field(root, "TangentAdjust", @"(\d)"), $"{sc.Name}: TangentAdjust");
            }
        }

        // Every stress scene spans more than a fixed pair of clip planes can: the planets from
        // orbit to the ground, the cylinders from the floor to the far wall overhead. So each
        // camera's own planes stay cullable and the fly camera manages them.
        [Test]
        public void SceneCamerasManageTheirClipPlanes()
        {
            var ci = CultureInfo.InvariantCulture;
            foreach (var sc in All)
            {
                string cam  = SceneConfig.Camera(sc.Name);
                double near = double.Parse(SceneConfig.Field(cam, "near clip plane", @"(\S+)"), ci);
                double far  = double.Parse(SceneConfig.Field(cam, "far clip plane",  @"(\S+)"), ci);
                Assert.LessOrEqual(far / near, TopologyFlyCamera.MaxClipRatio,
                    $"{sc.Name}: a far/near ratio of {far / near:G3} leaves the float culling frustum too imprecise");

                string fly = SceneConfig.Script(sc.Name, "Assets/Scripts/Tools/TopologyFlyCamera.cs");
                Assert.AreEqual("1", SceneConfig.Field(fly, "AutoClipPlanes", @"(\d)"), $"{sc.Name}: AutoClipPlanes");
            }
        }

        // Each rebases by clearance, as EarthStress does: the planets and the ring span megametres,
        // and at a fixed 1000 m a fast descent rebases every frame.
        [Test]
        public void ScenesScaleTheirRebaseThreshold()
        {
            var ci = CultureInfo.InvariantCulture;
            foreach (var sc in All)
            {
                string origin = SceneConfig.Script(sc.Name, "Assets/Scripts/Core/CoordinateSpace/WorldOriginSystem.cs");
                Assert.AreEqual(1000.0, double.Parse(SceneConfig.Field(origin, "RebaseThreshold", @"(\S+)"), ci), $"{sc.Name}: RebaseThreshold");
                Assert.AreEqual(10.0, double.Parse(SceneConfig.Field(origin, "RebasePerClearance", @"(\S+)"), ci), $"{sc.Name}: RebasePerClearance");
            }
        }

        // The automatic physics step is off (Docs/M6_Polish_Plan.md, M6d, amendment 5). It simulated
        // nothing, and it waits for the job workers: with it on, nearly every rebuild of TerrainNavMesh
        // froze a frame for half a second, and a busy terrain stalled it too. The terrain's queries,
        // colliders and NavMesh need no step. A Rigidbody or ArticulationBody does, and silently hangs in
        // the air without one, so a scene that gains either fails here: turn the step on again (Project
        // Settings, Physics, Simulation Mode), or call Physics.Simulate where the game wants it. Wheels
        // and joints need one of those bodies, so they are caught with it.
        [Test]
        public void ThePhysicsStepIsOffWhileNothingNeedsIt()
        {
            Assert.AreEqual(UnityEngine.SimulationMode.Script, UnityEngine.Physics.simulationMode,
                            "the automatic physics step is on");
            int scenes = 0;
            foreach (string path in System.IO.Directory.GetFiles("Assets/Scenes", "*.unity"))
            {
                scenes++;
                string scene = System.IO.File.ReadAllText(path).Replace("\r\n", "\n");
                foreach (string body in new[] { "Rigidbody", "ArticulationBody" })
                    Assert.IsFalse(scene.Contains($"\n{body}:"), $"{path} has a {body}, which needs the physics step");
            }
            Assert.Greater(scenes, 5, "the scenes were not found");
        }

        // Occlusion and anti-aliasing (M7g, step 1). The stress scenes draw with PC_StressRenderer, whose
        // occlusion is drawn onto the finished picture from its depth: no shader of ours reads it, so the
        // other way is unseen, and taking it from normals draws the world a second time. Its pattern is the
        // fixed one, because the other changes every frame and shimmers. 4x MSAA comes from the pipeline.
        // SampleScene keeps its look: PC_Renderer as it was, and no MSAA.
        [Test]
        public void TheStressScenesShowTheirOcclusion()
        {
            const string PC = "Assets/Settings/PC_RPAsset.asset", Mobile = "Assets/Settings/Mobile_RPAsset.asset";
            var pc = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PC);
            Assert.AreEqual(4, pc.msaaSampleCount);
            Assert.AreEqual("PC_Renderer", pc.rendererDataList[0].name);
            Assert.AreEqual("PC_StressRenderer", pc.rendererDataList[2].name);
            // A camera asking for a renderer the pipeline has not got logs a warning every frame.
            Assert.AreEqual(pc.rendererDataList.Length, AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(Mobile).rendererDataList.Length);

            SerializedProperty Occlusion(int renderer, string field)
            {
                var found = pc.rendererDataList[renderer].rendererFeatures.FindAll(f => f.name == "ScreenSpaceAmbientOcclusion");
                Assert.AreEqual(1, found.Count);
                return new SerializedObject(found[0]).FindProperty("m_Settings." + field);
            }
            Assert.IsTrue(Occlusion(2, "AfterOpaque").boolValue, "occlusion no shader reads");
            Assert.AreEqual(0, Occlusion(2, "Source").intValue, "occlusion from normals, which draws the world twice");
            Assert.AreEqual(1, Occlusion(2, "AOMethod").intValue, "a pattern that changes every frame");
            Assert.Greater(Occlusion(2, "Intensity").floatValue, 0f);
            Assert.IsFalse(Occlusion(0, "AfterOpaque").boolValue, "SampleScene's look has changed");

            foreach (string scene in new[] { "EarthStress", "SmallPlanetStress", "RingworldStress", "NarrowRingStress", "TerrariumStress", "ContinentSandbox", "SampleScene" })
            {
                bool sample = scene == "SampleScene";
                string data = System.IO.File.ReadAllText($"Assets/Scenes/{scene}.unity");
                Assert.AreEqual(sample ? "-1" : "2", SceneConfig.Field(data, "m_RendererIndex", @"(-?\d+)"), scene);
                Assert.AreEqual(sample ? "0" : "1", SceneConfig.Field(SceneConfig.Camera(scene), "m_AllowMSAA", @"(\d)"), scene);
            }
        }
    }
}
