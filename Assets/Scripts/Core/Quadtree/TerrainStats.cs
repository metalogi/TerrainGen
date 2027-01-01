namespace Sonoma.Core.Quadtree
{
    // What the terrain is doing, as TerrainRoot.GetStats reports it for the debug overlay (M6b,
    // step 1). A struct the caller owns and the terrain fills, so reading it allocates nothing.
    public struct TerrainStats
    {
        // The tree: nodes wanted this frame, those with a chunk, those drawn, and the resident
        // chunks by kind.
        public int Wanted, Resident, Visible, Land, Coast, Ocean;

        // Generation: jobs in flight and nodes waiting for one.
        public int InFlight, Queued;

        // Collision (M6c): drawn chunks with a collider, collider meshes cooking on workers, and the
        // shallowest depth with colliders, -1 for none.
        public int Colliders, Baking, ColliderMinDepth;

        // TerrainRoot.Update's own time in its last frame, in milliseconds, timed by Stopwatch
        // timestamps, so it reads in a release build too.
        public float UpdateMs;

        // Chunks uploaded since the terrain was last built, and the main thread's time in them.
        public long   Uploads;
        public double UploadMs;

        // The scatter (M7d): things on resident chunks and those drawn, the buffer's use and size in
        // things, 0 for no scatter, the chunks placed since the terrain was built with the workers' time
        // in them, those shown before theirs had landed, and the main thread's time last frame.
        public int    Scattered, ScatterDrawn, ScatterUsed, ScatterCapacity;
        public long   ScatterPlaced, ScatterLate;
        public double ScatterPlaceMs;
        public float  ScatterMs;

        // The forest (M7e): tiles and trees on resident chunks and tiles drawn, the buffer's use and size in
        // tiles, 0 for no forest, the chunks planted with the workers' time in them, and the main thread's
        // time last frame, which is part of the scatter's.
        public int    ForestTiles, ForestTrees, ForestDrawn, ForestUsed, ForestCapacity;
        public long   ForestPlaced;
        public double ForestPlaceMs;
        public float  ForestMs;

        // The grass (M7g): chunks whose ground is on the GPU and the room for them, 0 for no grass, the groups of
        // cells looked at last frame, the chunks copied with the workers' time in them, and the main thread's
        // time last frame, which is part of the scatter's.
        public int    GrassChunks, GrassCapacity, GrassGroups;
        public long   GrassPlaced;
        public double GrassPlaceMs;
        public float  GrassMs;

        // What can be walked into (M7g): trunks and rocks on resident chunks, chunks whose own collide, those in the
        // making, and the main thread's time last frame, which is part of the scatter's. SolidChunks is -1 for none ever.
        public int   SolidThings, SolidChunks, SolidMaking;
        public float SolidMs;

        // Rebases of the world origin this session, from the scene's WorldOriginSystem.
        public int Rebases;

        // Whether LOD selection and the morph are frozen (TerrainRoot.FreezeLod), and the deepest
        // depth the configuration subdivides to.
        public bool Frozen;
        public int  MaxDepth;
    }
}
