using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.AI;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Rendering;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // Trunks, rocks and boulders to walk into, the NavMesh round them and someone on foot among them
    // (Docs/M7_Content_Plan.md, M7g, H6 to H8). Editor-only: PhysX, the jobs and the camera.
    public class SolidTests
    {
        const float Far = 300f;

        static ForestSettings Tile(string name) => AssetDatabase.LoadAssetAtPath<ForestSettings>($"Assets/Settings/{name}.asset");

        // A world with things to walk into, everything in range of the camera solid.
        static ScatterJobTests.World Solid(bool forest, Action<ScatterSettings> change = null, bool draw = true)
        {
            var w = new ScatterJobTests.World(change, forest ? _ => { } : (Action<ForestSettings>)null);
            if (forest) w.Stand(w.Woodland());
            Ready(w, draw);
            return w;
        }

        static void Ready(ScatterJobTests.World w, bool draw = true)
        {
            w.Settle(draw);
            w.Root.Scatter.SettleSolids(w.Camera);
        }

        static ScatterLayerSettings Layer(ScatterSettings s, string name) => s.Layers.First(l => l.name.ToLowerInvariant().Contains(name));

        // Every solid thing near enough to be so, with where it is in render space.
        static List<(SolidThing thing, float3 at, TerrainChunk chunk)> Things(ScatterJobTests.World w, float within)
        {
            var all = new List<(SolidThing, float3, TerrainChunk)>();
            var s   = w.Root.Scatter.Solids;
            foreach (var c in w.Chunks)
            {
                if (c.ContentSlot < 0 || !c.gameObject.activeInHierarchy) continue;
                foreach (var t in s.ThingsOf(c.ContentSlot))
                {
                    float3 at = (float3)c.transform.position + t.At;
                    if (math.distance(at, w.Camera.transform.position) < within) all.Add((t, at, c));
                }
            }
            return all;
        }

        static bool IsTree(ScatterJobTests.World w, in SolidThing t) => w.Root.Scatter.Solids.Params.FirstTrunk >= 0 && t.Shape >= w.Root.Scatter.Solids.Params.FirstTrunk;

        // Only what is drawn of one thing, put where the shader's own rule puts it, by Unity's transform and not ours.
        static MeshCollider Drawn(Mesh mesh, float3 at, float3 x, float3 up, float size, List<GameObject> made)
        {
            var go = new GameObject("Drawn") { layer = 31 };
            made.Add(go);
            go.transform.SetPositionAndRotation(at, Quaternion.LookRotation(math.cross(x, up), up));
            go.transform.localScale = Vector3.one * size;
            var c = go.AddComponent<MeshCollider>();
            c.sharedMesh = mesh;
            return c;
        }

        static Mesh TreeMesh(ForestCorner[] corners, int from, int to)
        {
            var m = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            m.vertices  = Enumerable.Range(from, to - from).Select(i => (Vector3)corners[i].Position).ToArray();
            m.triangles = Enumerable.Range(0, to - from).ToArray();
            return m;
        }

        // -- The trunks --------------------------------------------------------

        // The measured trunks are the ones drawn: rays at each from eight sides, at four heights up to where it ends,
        // meet the cone within 5 cm of the tile's own trunk.
        [Test]
        public void TheTrunksAreTheTiles([Values("Forest", "ForestBoreal")] string name)
        {
            var s = Tile(name);
            ForestMesh.Corners(s.Levels[0], out var corners, out var first);
            var again = ForestTrunk.Measure(corners, first);
            Assert.AreEqual(ForestTile.Trees, s.Canopy.Trunks.Length);
            float worst = 0f, sum = 0f; int n = 0;
            for (int t = 0; t < ForestTile.Trees; t++)
            {
                var k = s.Canopy.Trunks[t];
                Assert.AreEqual(again[t].Foot, k.Foot, 1e-5f, "bake the canopy again");
                Assert.That(k.Foot, Is.InRange(0.08f, 0.5f)); Assert.That(k.Top, Is.InRange(0.03f, k.Foot + 0.01f)); Assert.Greater(k.Height, 1.2f);
                foreach (float up in new[] { 0.5f, 1f, 1.5f, 0.9f * k.Height })
                {
                    if (up > k.Height) continue;
                    float f = up / k.Height, r = math.lerp(k.Foot, k.Top, f);
                    float2 mid = math.lerp((float2)k.FootAt, (float2)k.TopAt, f);
                    // The drawn trunk's outline there, by how far its edges' cuts lie from our middle.
                    float mean = 0f; int cuts = 0;
                    for (int i = first[t]; i < first[t + 1]; i += 3)
                        for (int e = 0; e < 3; e++)
                        {
                            float3 a = corners[i + e].Position, b = corners[i + (e + 1) % 3].Position;
                            if (a.y < up == b.y < up) continue;
                            float d = math.distance(math.lerp(a.xz, b.xz, (up - a.y) / (b.y - a.y)), mid);
                            if (d > 2f * r + 0.05f) continue;      // a branch
                            mean += d; cuts++;
                        }
                    Assert.Greater(cuts, 4, $"tree {t} has no trunk {up} m up");
                    float off = math.abs(mean / cuts - r);
                    worst = math.max(worst, off); sum += off; n++;
                }
            }
            TestContext.WriteLine($"{name}: a trunk's radius is {1000f * sum / n:F0} mm off in the mean and {1000f * worst:F0} at worst");
            Assert.Less(worst, 0.06f);
        }

        // -- Where they are ----------------------------------------------------

        // A ray at a trunk, a rock or a boulder lands within 5 cm and 5% of its size of what is drawn, says what it hit,
        // and goes by where there is nothing. All of it again after a rebase.
        [Test]
        public void RaysLandOnWhatIsDrawn([Values(false, true)] bool forest)
        {
            using var w = Solid(forest, s => s.Layers = s.Layers.Where(l => l.SizeMax > s.SolidFrom).ToArray());
            var solids = w.Root.Scatter.Solids;
            var made = new List<GameObject>(); var meshes = new Dictionary<int, Mesh>();
            var scatter = w.Root.Settings.Macro.Scatter;
            ForestCorner[] corners = null; int[] first = null;
            if (forest) ForestMesh.Corners(w.Root.Settings.Macro.Forest.Levels[0], out corners, out first);
            try
            {
                for (int round = 0; round < 2; round++)
                {
                    var near = Things(w, 50f).Where(t => IsTree(w, t.thing) == forest).Take(60).ToList();
                    Assert.Greater(near.Count, 20, "too little to walk into");
                    Assert.Greater(solids.Solid, 0);
                    int hits = 0, behind = 0; float worst = 0f, sum = 0f;
                    foreach (var (thing, at, chunk) in near)
                    {
                        Mesh mesh; float3 middle; float reach;
                        if (forest)
                        {
                            int tree = thing.Shape - solids.Params.FirstTrunk;
                            if (!meshes.TryGetValue(thing.Shape, out mesh))
                                meshes[thing.Shape] = mesh = TreeMesh(corners, first[tree], first[tree + 1]);
                            middle = at + thing.Up * 1.2f; reach = 2f;
                        }
                        else
                        {
                            int layer = Enumerable.Range(0, scatter.Layers.Length).Last(l => solids.Params.RocksOf(l) >= 0 && solids.Params.RocksOf(l) <= thing.Shape);
                            mesh = scatter.Layers[layer].Variants[thing.Shape - solids.Params.RocksOf(layer)].Lods[0];
                            middle = at + thing.Up * (0.45f * thing.Size); reach = 2f * thing.Size;
                        }
                        var drawn = Drawn(mesh, at, thing.X, thing.Up, thing.Size, made);
                        Physics.SyncTransforms();
                        float3 side = math.normalize(math.cross(thing.Up, thing.X));
                        for (int a = 0; a < 6; a++)
                        {
                            float3 way = math.mul(quaternion.AxisAngle(thing.Up, a * math.PI / 3f), side);
                            var    ray = new Ray(middle - way * reach, way);
                            if (!drawn.Raycast(ray, out var want, 2f * reach)) continue;
                            // The ground, or something else standing in front of it, is not what this asks about.
                            bool any = Physics.Raycast(ray, out var got, 2f * reach, 1), solid = TerrainSolid.Of(got, out var said);
                            if (any && got.distance < want.distance && (!solid || math.distance((float3)(said.Position - WorldOriginSystem.WorldOrigin), at) > 0.01f)) { behind++; continue; }
                            // A branch in the way of the trunk.
                            if (forest && math.length(math.cross((float3)want.point - at, thing.Up)) > 0.42f * thing.Size) continue;
                            Assert.IsTrue(any && solid, $"nothing there to walk into: shape {thing.Shape}, {thing.Size:F2} across");
                            float off = math.abs(got.distance - want.distance);
                            sum += off; worst = math.max(worst, off / (0.05f + 0.05f * (forest ? 1f : thing.Size)));
                            hits++;
                            Assert.AreEqual(forest, said.IsTree);
                            Assert.AreEqual(thing.Size, said.Size, 1e-5f);
                            Assert.AreEqual(forest ? thing.Shape - solids.Params.FirstTrunk : said.Variant, said.Variant);
                            if (!forest) Assert.That(thing.Size, Is.InRange(0.5f * scatter.Layers[said.Layer].SizeMin, scatter.Layers[said.Layer].SizeMax + 1e-3f));
                        }
                        UnityEngine.Object.DestroyImmediate(drawn.gameObject);
                    }
                    TestContext.WriteLine($"{hits} rays at {near.Count} things, {behind} more met something before it: {1000f * sum / hits:F0} mm off in the mean, {worst:P0} of what is allowed at worst; {solids.Solid} chunks solid of {solids.Things} things");
                    Assert.Greater(hits, 60);
                    Assert.Less(worst, 1f);

                    if (round == 1) break;
                    var chunks = w.Chunks.ToList();
                    foreach (var c in chunks) TerrainChunk.AllChunks.Add(c);
                    try { w.Origin.ShiftOrigin(w.Camera.transform.position); w.Camera.transform.position = Vector3.zero; }
                    finally { foreach (var c in chunks) TerrainChunk.AllChunks.Remove(c); }
                }
            }
            finally
            {
                foreach (var g in made) if (g != null) UnityEngine.Object.DestroyImmediate(g);
                foreach (var m in meshes.Values) if (forest) UnityEngine.Object.DestroyImmediate(m);
            }
        }

        // The rocks as the camera sees them: where the picture has one, a ray through the pixel meets one, and the other
        // way about, but for their edges. This is what holds our copy of the shader's rule to the shader.
        [Test]
        public void TheRocksAreSolidWhereTheyAreDrawn()
        {
            using var w = Solid(false, s => s.Layers = new[] { Layer(s, "boulder") }, draw: false);
            var big = Things(w, 90f).OrderByDescending(t => t.thing.Size).First();
            // Across the ground from it, looking at it.
            float3 up = math.normalize((float3)((double3)big.at + WorldOriginSystem.WorldOrigin)), side = math.normalize(math.cross(up, big.thing.X + 0.3f * up));
            float3 eye = big.at + side * (3f * big.thing.Size) + up * (1.5f * big.thing.Size);
            w.Camera.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(big.at + up * (0.3f * big.thing.Size) - eye, up));
            w.Settle(draw: false);
                var bare  = ScatterJobTests.Picture(w, null);
            var rocks = ScatterJobTests.Picture(w, 0f);
            w.Root.Scatter.SettleSolids(w.Camera);

            w.Camera.aspect = 480f / 270f;
            int drawn = 0, solid = 0, both = 0;
            for (int y = 2; y < 270; y += 2)
                for (int x = 2; x < 480; x += 2)
                {
                    var ray = w.Camera.ViewportPointToRay(new Vector3((x + 0.5f) / 480f, (y + 0.5f) / 270f, 0f));
                    // Another further off is drawn and may not be solid.
                    if (math.length(math.cross((float3)ray.direction, big.at - (float3)ray.origin)) > big.thing.Size) continue;
                    bool seen = ScatterJobTests.Distance(bare[y * 480 + x], rocks[y * 480 + x]) > 6;
                    bool met  = Physics.Raycast(ray, out var hit, 60f, 1) &&
                                hit.collider.GetComponent<TerrainSolid>() != null;
                    if (seen) drawn++;
                    if (met)  solid++;
                    if (seen && met) both++;
                }
            w.Camera.ResetAspect();
            TestContext.WriteLine($"a boulder {big.thing.Size:F1} m across: {drawn} points drawn, {solid} solid, {both} both");
            Assert.Greater(both, 800);
            Assert.Greater(both, 0.95 * solid, "something is solid where nothing is drawn");
            Assert.Greater(both, 0.95 * drawn, "something drawn is not solid");
        }

        // None is left when a chunk goes, and one in the making is stopped; nothing is solid on a world that says so.
        [Test]
        public void NothingIsLeftBehind()
        {
            int before = Resources.FindObjectsOfTypeAll<TerrainSolid>().Length;
            using (var w = Solid(true))
            {
                var s = w.Root.Scatter.Solids;
                Assert.Greater(s.Solid, 4); Assert.AreEqual(0, s.Making); Assert.AreEqual(0, s.Waiting);
                // Only shown chunks near the camera.
                foreach (var t in w.Chunks.SelectMany(c => c.GetComponentsInChildren<TerrainSolid>(true)))
                    if (t.GetComponent<MeshCollider>().enabled) Assert.IsTrue(t.gameObject.activeInHierarchy, "a hidden chunk kept its trunks");

                // Away while some are being made.
                w.Stand(900.0); w.Settle();
                for (int i = 0; i < 3; i++) w.Root.DrawContent();
                Assert.Greater(s.Making, 0);
                w.Camera.transform.position = (float3)(w.Out * 60000.0 - WorldOriginSystem.WorldOrigin);
                w.Settle();
                w.Root.Scatter.SettleSolids(w.Camera);
                Assert.AreEqual(0, s.Things); Assert.AreEqual(0, s.Solid); Assert.AreEqual(0, s.Making);
                Assert.IsFalse(w.Chunks.SelectMany(c => c.GetComponentsInChildren<MeshCollider>(true)).Any(c => c.enabled && c.GetComponent<TerrainSolid>() != null));
            }
            Assert.AreEqual(before, Resources.FindObjectsOfTypeAll<TerrainSolid>().Length, "a world left colliders behind");

            using (var w = new ScatterJobTests.World(s => s.SolidRange = 0f)) Assert.IsNull(w.Root.Scatter.Solids);
            using (var w = new ScatterJobTests.World(s => s.SolidFrom = 100f, f => f.SolidTrunks = false)) Assert.IsNull(w.Root.Scatter.Solids);
        }

        // -- The NavMesh -------------------------------------------------------

        // A way through the stand goes round every trunk. Without the trunks among its sources it goes through one.
        [Test]
        public void ThePathGoesRoundTheTrees()
        {
            using var w = Solid(true);
            var solids = w.Root.Scatter.Solids;
            Vector3 eye = w.Camera.transform.position, up = w.Camera.transform.up;
            var sources = new List<NavMeshBuildSource>();
            w.Root.CollectNavMeshSources(eye, 60f, sources);
            int trees = sources.Count(s => s.area == 1);
            Assert.Greater(trees, 0, "no trunks among the sources"); Assert.Less(trees, sources.Count);
            var near = Things(w, 25f).Where(t => IsTree(w, t.thing)).ToList();
            Assert.Greater(near.Count, 10);

            bool Ground(Vector3 at, out Vector3 on)
            {
                on = at;
                foreach (var h in Physics.RaycastAll(at + up * 20f, -up, 40f, 1))
                    if (h.collider.GetComponent<TerrainSolid>() == null) { on = h.point; return true; }
                return false;
            }

            // How near to a trunk's middle the ways past each come, where there is one.
            (float nearest, int ways) Ways(List<NavMeshBuildSource> from)
            {
                var turned = Quaternion.FromToRotation(Vector3.up, up);
                var data   = NavMeshBuilder.BuildNavMeshData(NavMesh.GetSettingsByID(0), from, new Bounds(Vector3.zero, new Vector3(70f, 60f, 70f)), eye, turned);
                var there  = NavMesh.AddNavMeshData(data);
                float nearest = float.MaxValue; int ways = 0;
                try
                {
                    foreach (var t in near)
                    {
                        Vector3 foot = t.at, across = Vector3.ProjectOnPlane((Vector3)t.thing.X, up).normalized;
                        if (!Ground(foot - across * 2.5f, out var a) || !Ground(foot + across * 2.5f, out var b)) continue;
                        var path = new NavMeshPath();
                        if (!NavMesh.CalculatePath(a, b, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete) continue;
                        ways++;
                        for (int i = 1; i < path.corners.Length; i++)
                            foreach (var o in near)
                            {
                                Vector3 p = Vector3.ProjectOnPlane(path.corners[i - 1] - (Vector3)o.at, up), q = Vector3.ProjectOnPlane(path.corners[i] - (Vector3)o.at, up);
                                Vector3 pq = q - p;
                                float along = pq.sqrMagnitude > 0f ? Mathf.Clamp01(-Vector3.Dot(p, pq) / pq.sqrMagnitude) : 0f;
                                nearest = Mathf.Min(nearest, (p + pq * along).magnitude);
                            }
                    }
                }
                finally { there.Remove(); UnityEngine.Object.DestroyImmediate(data); }
                return (nearest, ways);
            }

            var round   = Ways(sources);
            var through = Ways(sources.Where(s => s.area != 1).ToList());
            TestContext.WriteLine($"{round.ways} ways come within {round.nearest:F2} m of a trunk's middle; {through.ways} without the trunks, {through.nearest:F2} m");
            Assert.Greater(round.ways, 5); Assert.Greater(through.ways, 5);
            Assert.Greater(round.nearest, 0.4f, "a way goes through a tree");
            Assert.Less(through.nearest, 0.1f, "there was no tree in the way to begin with");

            // A change in what is solid is one the NavMesh hears of.
            int version = TerrainChunk.ColliderVersion;
            w.Camera.transform.position += up * 400f;
            w.Root.Scatter.SettleSolids(w.Camera);
            Assert.AreEqual(0, solids.Solid);
            Assert.AreNotEqual(version, TerrainChunk.ColliderVersion);
        }

        // The ground a boulder stands on is no place for an agent, though its collider is hollow.
        [Test]
        public void NoOneStandsInsideABoulder()
        {
            using var w = Solid(false, s => s.Layers = new[] { Layer(s, "boulder") });
            Vector3 eye = w.Camera.transform.position, up = w.Camera.transform.up;
            var big = Things(w, 90f).Where(t => t.thing.Size > 3f).ToList();
            Assert.Greater(big.Count, 0);
            int Inside(List<NavMeshBuildSource> from)
            {
                var data  = NavMeshBuilder.BuildNavMeshData(NavMesh.GetSettingsByID(0), from, new Bounds(Vector3.zero, new Vector3(190f, 80f, 190f)), eye, Quaternion.FromToRotation(Vector3.up, up));
                var there = NavMesh.AddNavMeshData(data);
                int n = 0;
                foreach (var t in big)
                    if (NavMesh.SamplePosition(t.at + t.thing.Up * (0.25f * t.thing.Size), out _, 0.3f * t.thing.Size, NavMesh.AllAreas)) n++;
                there.Remove(); UnityEngine.Object.DestroyImmediate(data);
                return n;
            }
            var sources = new List<NavMeshBuildSource>();
            w.Root.CollectNavMeshSources(eye, 120f, sources);
            int with = Inside(sources), without = Inside(sources.Where(s => s.shape != NavMeshBuildSourceShape.ModifierBox).ToList());
            TestContext.WriteLine($"{big.Count} boulders over 3 m: a place to stand in {with}, and in {without} without the boxes");
            Assert.AreEqual(0, with);
            Assert.Greater(without, 0, "the boxes do nothing");
        }

        // -- On foot -----------------------------------------------------------

        // Someone walking keeps to the ground, goes round a trunk and not through it, and jumps and lands.
        [Test]
        public void AWalkerKeepsToTheGroundAndOutOfTheTrees()
        {
            using var w = Solid(true);
            var host = new GameObject("WalkerTest") { layer = 2 };
            try
            {
                var walker = new TerrainWalker(host.AddComponent<CapsuleCollider>());
                Vector3 up = w.Camera.transform.up;
                var near = Things(w, 30f).Where(t => IsTree(w, t.thing)).ToList();
                float Floor(Vector3 feet)
                {
                    double3 abs = WorldOriginSystem.WorldOrigin + (double3)(float3)feet;
                    double  r   = math.length(abs);
                    return (float)(w.Root.Radius + w.Root.HeightAt(abs * (w.Root.Radius / r)) - r);
                }
                // At a tree from 3 m off, straight on for 6 m, at a walk and at a run.
                int passed = 0; float least = float.MaxValue, worst = 0f;
                foreach (var t in near.Take(24))
                {
                    Vector3 across = Vector3.ProjectOnPlane((Vector3)t.thing.X, up).normalized;
                    Vector3 feet = (Vector3)t.at - across * 3f;
                    feet += up * (Floor(feet) + 0.05f);
                    walker.Stop();
                    float speed = passed % 2 == 0 ? 1.5f : 5f;
                    Vector3 from = feet;
                    if (near.Any(o => Vector3.ProjectOnPlane(feet - (Vector3)o.at, up).magnitude < 0.8f)) continue;     // in another tree
                    for (int i = 0; i < 6f / speed * 60f; i++)
                    {
                        feet = walker.Step(feet, up, across * (speed / 60f), 0f, 1f / 60f, Floor(feet), 1f);
                        foreach (var o in near) least = Mathf.Min(least, Vector3.ProjectOnPlane(feet - (Vector3)o.at, up).magnitude);
                        if (i > 20) worst = Mathf.Max(worst, Mathf.Abs(Floor(feet)));
                    }
                    Assert.Greater(Vector3.Dot(feet - from, across), 0.5f, "it stuck where it started");
                    passed++;
                }
                TestContext.WriteLine($"{passed} walks: {least:F2} m from a trunk's middle at the nearest, feet within {worst:F2} m of the ground");
                Assert.Greater(passed, 10);
                Assert.Greater(least, walker.Radius + 0.05f, "it walked into a tree");
                Assert.Less(worst, 0.35f, "it left the ground");

                // A jump: 4 m/s is 0.82 m, and back down again.
                Vector3 start = w.Camera.transform.position - w.Camera.transform.right * 0.5f;
                start += up * (Floor(start) + 0.05f);
                walker.Stop();
                for (int i = 0; i < 30; i++) start = walker.Step(start, up, Vector3.zero, 0f, 1f / 60f, Floor(start), 1f);
                Assert.IsTrue(walker.Grounded, "it never came to rest");
                Vector3 jump = start; float high = 0f;
                for (int i = 0; i < 90; i++)
                {
                    jump = walker.Step(jump, up, Vector3.zero, i == 0 ? 4f : 0f, 1f / 60f, Floor(jump), 1f);
                    high = Mathf.Max(high, Vector3.Dot(jump - start, up));
                }
                Assert.AreEqual(0.82f, high, 0.08f, "the jump");
                Assert.IsTrue(walker.Grounded); Assert.Less(Vector3.Distance(jump, start), 0.05f);

                // Where no ground has come in there is the height function's.
                Vector3 off = start + w.Camera.transform.forward * 1500f;
                up = (float3)math.normalize(WorldOriginSystem.WorldOrigin + (double3)(float3)off);
                off += up * (Floor(off) + 2f);
                walker.Stop();
                for (int i = 0; i < 120; i++) off = walker.Step(off, up, w.Camera.transform.forward * 0.025f, 0f, 1f / 60f, Floor(off), 1f);
                Assert.AreEqual(0f, Floor(off), 0.1f, "it fell through ground that had not come in");
            }
            finally { UnityEngine.Object.DestroyImmediate(host); }
        }

        // Off a flat and onto what is too steep to stand on: it slides, as fast at any frame rate, and is not thrown.
        [Test]
        public void SteepGroundIsSlidDown([Values(30, 60, 120, 240)] int rate)
        {
            var far = new Vector3(5000f, 5000f, 5000f);
            var host = new GameObject("WalkerTest") { layer = 2 }; var flat = GameObject.CreatePrimitive(PrimitiveType.Cube); var steep = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                flat.transform.localScale = new Vector3(10f, 1f, 10f); flat.transform.position = far + new Vector3(-5f, -0.5f, 0f);
                // Its top face goes down from the flat's edge at 65 degrees.
                var turn = Quaternion.Euler(0f, 0f, -65f);
                steep.transform.localScale = new Vector3(20f, 1f, 10f); steep.transform.SetPositionAndRotation(far + turn * new Vector3(10f, -0.5f, 0f), turn);
                Physics.SyncTransforms();
                var walker = new TerrainWalker(host.AddComponent<CapsuleCollider>());
                Vector3 feet = far + new Vector3(-1f, 0.05f, 0f), then = feet; float most = 0f;
                // It walks until it is over the slope and then stands still, or its own walking would bring it down.
                for (int i = 0; i < 5 * rate / 2; i++)
                {
                    var     walk = new Vector3((feet - far).x < 0.5f ? 1.5f / rate : 0f, 0f, 0f);
                    Vector3 to   = walker.Step(feet, Vector3.up, walk, 0f, 1f / rate, float.NegativeInfinity, 1f);
                    if (i > rate / 6) most = Mathf.Max(most, (to - feet).magnitude * rate);
                    feet = to;
                    if (i == 2 * rate - 1) then = feet;
                }
                float slid = (feet - then).magnitude / (5 * rate / 2 - 2 * rate) * rate;
                TestContext.WriteLine($"{rate} a second: {(feet - far).x:F2} along and {(far - feet).y:F2} down, {slid:F2} m/s at the end and at most {most:F1}");
                Assert.AreEqual(4f, slid, 0.5f, "it stands on what is too steep, or its slide goes by the frame rate");
                Assert.Less(most, 7f, "it was thrown");
            }
            finally { foreach (var o in new[] { host, flat, steep }) UnityEngine.Object.DestroyImmediate(o); }
        }

        // Put out of a trunk it is inside of, and left alone beside one that leans over it.
        [Test]
        public void OnlyWhoIsInsideATrunkIsPutOut()
        {
            using var w = Solid(true);
            Vector3 up = w.Camera.transform.up;
            var trees = Things(w, 60f).Where(t => IsTree(w, t.thing)).ToList();
            int under = 0, alone = 0;
            foreach (var t in trees)
            {
                Vector3 foot = (Vector3)t.at, out1 = TopologyFlyCamera.Unburied(foot, up);
                float off = Vector3.ProjectOnPlane(out1 - foot, up).magnitude;
                Assert.Greater(off, 0.35f, "left in a trunk"); Assert.Less(off, 1.2f);
                for (int i = 0; i < 16; i++)
                {
                    Vector3 feet = foot + Quaternion.AngleAxis(22.5f * i, up) * Vector3.ProjectOnPlane(w.Camera.transform.right, up).normalized * 0.45f;
                    if (Physics.Raycast(feet + up * 12f, -up, out var over, 11f) && TerrainSolid.Of(over, out _)) under++;
                    if (TopologyFlyCamera.Unburied(feet, up) == feet) alone++;
                }
            }
            TestContext.WriteLine($"{trees.Count} trees; of {16 * trees.Count} places beside them {under} are under a trunk, and {alone} were left alone");
            Assert.Greater(under, 0, "nothing leans, so this says nothing");
            // A few are in another tree, or in a rock.
            Assert.Greater(alone, 0.99f * 16 * trees.Count, "put out of a trunk that leans over");
        }

        // With every collider in use, what is near takes what is far off: a hundred metres on, all near is solid again.
        [Test]
        public void TheNearestIsNeverLeftWaitingForTheFarthest()
        {
            var chunks = new NativeArray<SolidChunk>(3, Allocator.Temp); var at = new NativeArray<float4>(3, Allocator.Temp);
            var left = new NativeArray<int>(3, Allocator.Temp); var got = new NativeArray<int3>(1, Allocator.Temp);
            int3 Pick(float near, float far, float mid)
            {
                chunks[0] = new SolidChunk { Slot = 0, Body = 5 }; chunks[1] = new SolidChunk { Slot = 1, Body = -1 }; chunks[2] = new SolidChunk { Slot = 2, Body = 6 };
                at[0] = new float4(far, 0f, 0f, 0f); at[1] = new float4(near, 0f, 0f, 0f); at[2] = new float4(mid, 0f, 0f, 0f);
                new SolidPickJob { Camera = 0f, Range = 96f, Leave = 110f, Count = 3, Chunks = chunks, Positions = at, Left = left, Result = got }.Execute();
                return got[0];
            }
            Assert.AreEqual(new int3(1, 0, 0), Pick(20f, 90f, 40f));
            Assert.AreEqual(new int3(1, 0, -1), Pick(88f, 90f, 40f), "two as far off as each other would change places for ever");
            Assert.AreEqual(new int3(-1, 0, 0), new int3(Pick(100f, 105f, 40f).xy, 0), "nothing in range waits");
            Assert.AreEqual(new int3(1, 1, 2), Pick(20f, 111f, 40f), "what has gone out of reach is given up anyway");
        }

        // F6 puts the camera at eye height over the ground below it, and not in the sea.
        [Test]
        public void TheCameraStandsUpWhereItIs()
        {
            using var w = Solid(false);
            var fly = w.Camera.gameObject.AddComponent<TopologyFlyCamera>();
            fly.Terrain = w.Root;
            w.Stand(0.0, 40.0);
            Assert.IsTrue(fly.SetOnFoot(true));
            double3 abs = WorldOriginSystem.WorldOrigin + (double3)(float3)w.Camera.transform.position;
            double  r   = math.length(abs);
            Assert.AreEqual(fly.EyeHeight, r - w.Root.Radius - w.Root.HeightAt(abs * (w.Root.Radius / r)), 0.1);
            Assert.IsFalse(fly.SetOnFoot(false)); Assert.IsFalse(fly.OnFoot);

            // Over a boulder it stands on top, and not inside.
            w.Stand(0.0); Ready(w);
            var big = Things(w, 80f).OrderByDescending(t => t.thing.Size).First();
            Vector3 up = (float3)math.normalize((double3)big.at + WorldOriginSystem.WorldOrigin);
            w.Camera.transform.position = (Vector3)big.at + up * 20f;
            w.Root.Scatter.SettleSolids(w.Camera);
            Assert.IsTrue(fly.SetOnFoot(true));
            Assert.IsTrue(Physics.Raycast(w.Camera.transform.position, -up, out var below, 3f) && TerrainSolid.Of(below, out var on) && !on.IsTree, "it is not on the boulder");
            Assert.AreEqual(fly.EyeHeight, below.distance, 0.1f);
            fly.SetOnFoot(false);

            var settings = w.Root.Settings;      // the world's own copy
            w.Stand(0.0);
            abs = WorldOriginSystem.WorldOrigin + (double3)(float3)w.Camera.transform.position;
            settings.Ocean = true; settings.SeaLevel = w.Root.HeightAt(abs * (w.Root.Radius / math.length(abs))) + 3f;
            w.Root.OceanMaterial = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Ocean.mat");
            w.Root.Rebuild(true);
            Assert.IsTrue(w.Root.HasOcean);
            Assert.IsFalse(fly.SetOnFoot(true), "it stood up at the bottom of the sea");
        }
    }
}
