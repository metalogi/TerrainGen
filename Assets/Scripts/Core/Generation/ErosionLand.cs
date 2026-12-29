using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Sonoma.Core.Generation
{
    // ErosionPass.Run over the land and its coast alone, as a chain of jobs (Docs/M6_Polish_Plan.md,
    // M6e, step 3). Half to two thirds of each scene's erosion graph is sea, and all but the coast does
    // nothing in the pass but be walked over, so the sea's interior is left out; and once the flood is
    // done each node's receiver, and each node's diffusion, is its own, so those run on every core.
    //
    // The results are ErosionPass.Run's to the bit, the heights and all of the routing
    // (MacroMapsTests.ErosionJobMatchesTheManagedPass), because:
    //
    //   - The sea is the same nodes in every iteration. With MinOutletArea 0 every node at or below the
    //     base level is an outlet; outlets are neither cut nor diffused, and breaching, incision and
    //     diffusion all keep land above the base level.
    //   - A sea node whose neighbours are all sea has no donors: it is its own receiver, its drainage is
    //     its own area, and its filled height its own. Nothing reads its place in the stack, which is
    //     before every node of the flood, in node order.
    //   - The nodes kept are renumbered in the order they had, so every tie, by index, goes the same way.
    //   - A node's receiver reads its neighbours' filled heights, and the flood sets each once.
    //
    // With MinOutletArea above 0 the first of those fails: a hollow can be sea in one iteration and not
    // in the next. ErosionJob.Run keeps the whole-graph job for those settings.
    //
    // Burst's safety checks are off here for ErosionJob's reason.
    internal static class ErosionLand
    {
        const int MaxNeighbours = ErosionGraph.MaxNeighbours;

        // State's marks, as ErosionPass uses them: unvisited 0, visited 1, an outlet 2, under a lake 5.
        const int Outlet = 2, Lake = 5;

        // Nodes a batch for the parallel steps: tens of microseconds' work.
        const int Batch = 4096;

        public static bool Covers(in ErosionParams p) => !(p.MinOutletArea > 0.0);

        // Erodes heights in place and fills the routing, both over the whole graph, and waits.
        public static void Run(in ErosionParams p, in NativeErosionGraph g, NativeArray<double> heights,
                               in NativeErosionRouting routing)
        {
            int n = g.NodeCount;
            var range  = New<double>(2);
            var counts = New<int>(1);
            var id     = New<int>(n);
            var land   = default(Land);
            var handle = default(JobHandle);
            try
            {
                // The routing's arrays are the breaching's scratch: it runs before anything fills them.
                using (var heap = New<int>(n))
                using (var keys = New<double>(n))
                using (var state = New<int>(n))
                {
                    new BreachJob
                    {
                        Params = p, NodeCount = n, Neighbours = g.Neighbours, Lengths = g.Lengths, Areas = g.Areas,
                        Heights = heights, Filled = routing.Filled, Scratch = routing.Drainage, HeapKeys = keys,
                        Receivers = routing.Receivers, Stack = routing.Stack, Heap = heap, State = state, Range = range,
                    }.Schedule().Complete();
                }

                new CountJob { BaseLevel = p.BaseLevel, Neighbours = g.Neighbours, Heights = heights, Id = id, Count = counts }
                    .Schedule().Complete();
                int c = counts[0];
                land = Land.Allocate(c);
                handle = new GatherJob
                {
                    BaseLevel = p.BaseLevel, Id = id, Neighbours = g.Neighbours, Lengths = g.Lengths, Areas = g.Areas, Heights = heights,
                    Old = land.Old, Sea = land.Sea, LandNeighbours = land.Neighbours, LandLengths = land.Lengths,
                    LandAreas = land.Areas, LandHeights = land.Heights,
                }.Schedule();

                for (int it = 0; it < p.Iterations; it++)
                {
                    handle = Route(land, handle);
                    handle = new DrainJob { Params = p, Incise = p.KDt > 0.0, Land = land.Reads, Heights = land.Heights, State = land.State,
                                            Drainage = land.Drainage }.Schedule(handle);
                    if (p.DiffusionKDt > 0.0)
                    {
                        handle = new DiffuseJob
                        {
                            DiffusionKDt = p.DiffusionKDt, BaseLevel = p.BaseLevel, Neighbours = land.Neighbours, Lengths = land.Lengths,
                            Receivers = land.Receivers, Heights = land.Heights, Next = land.Next,
                        }.Schedule(c, Batch, handle);
                        (land.Heights, land.Next) = (land.Next, land.Heights);
                    }
                }

                handle = new ClampJob { Range = range, Heights = land.Heights }.Schedule(handle);
                handle = Route(land, handle);
                handle = new DrainJob { Params = p, Incise = false, Land = land.Reads, Heights = land.Heights, State = land.State,
                                        Drainage = land.Drainage }.Schedule(handle);
                handle = new ScatterJob
                {
                    Id = id, Old = land.Old, Areas = g.Areas, LandHeights = land.Heights, LandFilled = land.Filled,
                    LandDrainage = land.Drainage, LandReceivers = land.Receivers, LandStack = land.Stack,
                    Heights = heights, Filled = routing.Filled, Drainage = routing.Drainage,
                    Receivers = routing.Receivers, Stack = routing.Stack,
                }.Schedule(handle);
            }
            finally
            {
                handle.Complete();
                range.Dispose();
                counts.Dispose();
                id.Dispose();
                land.Dispose();
            }
        }

        static JobHandle Route(in Land land, JobHandle after)
        {
            after = new FloodJob
            {
                Neighbours = land.Neighbours, Lengths = land.Lengths, Heights = land.Heights, Sea = land.Sea,
                Filled = land.Filled, HeapKeys = land.HeapKeys, Stack = land.Stack, Heap = land.Heap, State = land.State,
            }.Schedule(after);
            return new ReceiverJob
            {
                Neighbours = land.Neighbours, Lengths = land.Lengths, Heights = land.Heights, Filled = land.Filled,
                State = land.State, Receivers = land.Receivers, ReceiverLengths = land.ReceiverLengths,
            }.Schedule(land.Sea.Length, Batch, after);
        }

        static NativeArray<T> New<T>(int length) where T : struct
            => new NativeArray<T>(length, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);

        // The graph without the sea's interior, and the pass's working arrays over it.
        struct Land
        {
            public NativeArray<int>    Old;               // node here -> node of the whole graph
            public NativeArray<byte>   Sea;
            public NativeArray<int>    Neighbours;
            public NativeArray<float>  Lengths;
            public NativeArray<double> Areas;
            public NativeArray<double> Heights, Next, Filled, Drainage, HeapKeys;
            public NativeArray<int>    Receivers, Stack, Heap, State;
            public NativeArray<float>  ReceiverLengths;   // the link to the receiver, so incision need not look for it

            public DrainReads Reads => new DrainReads
                { Areas = Areas, Filled = Filled, Receivers = Receivers, ReceiverLengths = ReceiverLengths, Stack = Stack };

            public static Land Allocate(int c) => new Land
            {
                Old = New<int>(c), Sea = New<byte>(c), Neighbours = New<int>(c * MaxNeighbours), Lengths = New<float>(c * MaxNeighbours),
                Areas = New<double>(c), Heights = New<double>(c), Next = New<double>(c), Filled = New<double>(c), Drainage = New<double>(c),
                HeapKeys = New<double>(c), Receivers = New<int>(c), Stack = New<int>(c), Heap = New<int>(c), State = New<int>(c),
                ReceiverLengths = New<float>(c),
            };

            public void Dispose()
            {
                if (!Old.IsCreated) return;
                Old.Dispose(); Sea.Dispose(); Neighbours.Dispose(); Lengths.Dispose(); Areas.Dispose(); Heights.Dispose(); Next.Dispose();
                Filled.Dispose(); Drainage.Dispose(); HeapKeys.Dispose(); Receivers.Dispose(); Stack.Dispose(); Heap.Dispose();
                State.Dispose(); ReceiverLengths.Dispose();
            }
        }

        // The range the final clamp holds the heights to, then ErosionPass's own breaching, over the
        // whole graph, since both come before there is a sea to leave out.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct BreachJob : IJob
        {
            public ErosionParams Params;
            public int           NodeCount;

            [ReadOnly] public NativeArray<int>    Neighbours;
            [ReadOnly] public NativeArray<float>  Lengths;
            [ReadOnly] public NativeArray<double> Areas;

            public NativeArray<double> Heights, Filled, Scratch, HeapKeys, Range;
            public NativeArray<int>    Receivers, Stack, Heap, State;

            public void Execute()
            {
                double lo = double.MaxValue, hi = double.MinValue;
                for (int i = 0; i < NodeCount; i++)
                {
                    lo = math.min(lo, Heights[i]);
                    hi = math.max(hi, Heights[i]);
                }
                Range[0] = lo;
                Range[1] = hi;
                if (!(Params.BreachDepth > 0.0)) return;

                // Breaching never reads the drainage, so Scratch stands in for it.
                var a = new ErosionArrays<NativeInts, NativeFloats, NativeDoubles>
                {
                    Neighbours = new NativeInts(Neighbours), Lengths = new NativeFloats(Lengths), Areas = new NativeDoubles(Areas),
                    Heights = new NativeDoubles(Heights), Filled = new NativeDoubles(Filled), Drainage = new NativeDoubles(Scratch),
                    Receivers = new NativeInts(Receivers), Stack = new NativeInts(Stack), Heap = new NativeInts(Heap),
                    HeapKeys = new NativeDoubles(HeapKeys), State = new NativeInts(State), Scratch = new NativeDoubles(Scratch),
                };
                ErosionPass.Condition(Params, NodeCount, ref a);
            }
        }

        // Which nodes stay: land, and sea beside land. Numbered in the order they had.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct CountJob : IJob
        {
            public double BaseLevel;
            [ReadOnly]  public NativeArray<int>    Neighbours;
            [ReadOnly]  public NativeArray<double> Heights;
            [WriteOnly] public NativeArray<int>    Id, Count;

            public void Execute()
            {
                int kept = 0;
                for (int i = 0; i < Heights.Length; i++)
                {
                    bool keep = !(Heights[i] <= BaseLevel);
                    for (int k = 0; k < MaxNeighbours && !keep; k++)
                    {
                        int m = Neighbours[i * MaxNeighbours + k];
                        keep = m >= 0 && !(Heights[m] <= BaseLevel);
                    }
                    Id[i] = keep ? kept++ : -1;
                }
                Count[0] = kept;
            }
        }

        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct GatherJob : IJob
        {
            public double BaseLevel;
            [ReadOnly] public NativeArray<int>    Id, Neighbours;
            [ReadOnly] public NativeArray<float>  Lengths;
            [ReadOnly] public NativeArray<double> Areas, Heights;

            [WriteOnly] public NativeArray<int>    Old, LandNeighbours;
            [WriteOnly] public NativeArray<byte>   Sea;
            [WriteOnly] public NativeArray<float>  LandLengths;
            [WriteOnly] public NativeArray<double> LandAreas, LandHeights;

            public void Execute()
            {
                for (int i = 0; i < Id.Length; i++)
                {
                    int j = Id[i];
                    if (j < 0) continue;
                    Old[j]         = i;
                    Sea[j]         = (byte)(Heights[i] <= BaseLevel ? 1 : 0);
                    LandAreas[j]   = Areas[i];
                    LandHeights[j] = Heights[i];
                    for (int k = 0; k < MaxNeighbours; k++)
                    {
                        // Only a coastal node loses neighbours, to the sea's interior, and an outlet's
                        // neighbours are read only to find ground the flood has not reached.
                        int m = Neighbours[i * MaxNeighbours + k];
                        LandNeighbours[j * MaxNeighbours + k] = m >= 0 ? Id[m] : -1;
                        LandLengths[j * MaxNeighbours + k]    = Lengths[i * MaxNeighbours + k];
                    }
                }
            }
        }

        // ErosionPass.Route's flood: the filled surface and the stack. The queue is a total order, as
        // there, so its pop sequence is the same whatever order the coast is pushed in.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct FloodJob : IJob
        {
            [ReadOnly] public NativeArray<int>    Neighbours;
            [ReadOnly] public NativeArray<float>  Lengths;
            [ReadOnly] public NativeArray<double> Heights;
            [ReadOnly] public NativeArray<byte>   Sea;

            public NativeArray<double> Filled, HeapKeys;
            public NativeArray<int>    Stack, Heap, State;

            int _size;

            public void Execute()
            {
                int n = Sea.Length, popped = 0;
                _size = 0;
                for (int i = 0; i < n; i++) State[i] = 0;
                for (int i = 0; i < n; i++)
                    if (Sea[i] != 0) Seed(i);

                while (popped < n)
                {
                    if (_size == 0) SeedLowest(n);

                    int c = Pop();
                    Stack[popped++] = c;
                    double fc = Filled[c];
                    for (int k = 0; k < MaxNeighbours; k++)
                    {
                        int m = Neighbours[c * MaxNeighbours + k];
                        if (m < 0 || State[m] != 0) continue;
                        double f = math.max(Heights[m], fc + ErosionPass.EpsilonSlope * Lengths[c * MaxNeighbours + k]);
                        Filled[m] = f;
                        State[m]  = 1;
                        Push(m, f);
                    }
                }
            }

            void Seed(int node)
            {
                Filled[node] = Heights[node];
                State[node]  = Outlet;
                Push(node, Heights[node]);
            }

            // No sea, or ground it does not reach: the lowest node unvisited drains it, ErosionPass's rule.
            void SeedLowest(int n)
            {
                int lowest = -1;
                for (int i = 0; i < n; i++)
                    if (State[i] == 0 && (lowest < 0 || Heights[i] < Heights[lowest])) lowest = i;
                Seed(lowest);
            }

            static bool Before(double kx, int x, double ky, int y) => kx < ky || (kx == ky && x < y);

            void Push(int node, double key)
            {
                int at = _size++;
                while (at > 0)
                {
                    int    parent = (at - 1) >> 1;
                    int    up     = Heap[parent];
                    double upKey  = HeapKeys[parent];
                    if (!Before(key, node, upKey, up)) break;
                    Heap[at]     = up;
                    HeapKeys[at] = upKey;
                    at = parent;
                }
                Heap[at]     = node;
                HeapKeys[at] = key;
            }

            int Pop()
            {
                int    top     = Heap[0];
                int    last    = Heap[--_size];
                double lastKey = HeapKeys[_size];
                int    at      = 0;
                while (true)
                {
                    int child = 2 * at + 1;
                    if (child >= _size) break;
                    int    c  = Heap[child];
                    double kc = HeapKeys[child];
                    if (child + 1 < _size && Before(HeapKeys[child + 1], Heap[child + 1], kc, c))
                    {
                        child++;
                        c  = Heap[child];
                        kc = HeapKeys[child];
                    }
                    if (!Before(kc, c, lastKey, last)) break;
                    Heap[at]     = c;
                    HeapKeys[at] = kc;
                    at = child;
                }
                if (_size > 0)
                {
                    Heap[at]     = last;
                    HeapKeys[at] = lastKey;
                }
                return top;
            }
        }

        // ErosionPass.Route's receivers, once the flood is done: the steepest descent on the filled
        // surface, ties to the lower index. A neighbour the flood had not popped yet when the reference
        // chose stands no lower than the node, so reading them all chooses the same one.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct ReceiverJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int>    Neighbours;
            [ReadOnly] public NativeArray<float>  Lengths;
            [ReadOnly] public NativeArray<double> Heights, Filled;

            public NativeArray<int> State;
            [WriteOnly] public NativeArray<int>   Receivers;
            [WriteOnly] public NativeArray<float> ReceiverLengths;

            public void Execute(int c)
            {
                int    best   = -1;
                double slope  = 0.0;
                float  length = 1f;
                if (State[c] != Outlet)
                {
                    double fc = Filled[c];
                    for (int k = 0; k < MaxNeighbours; k++)
                    {
                        int m = Neighbours[c * MaxNeighbours + k];
                        if (m < 0) continue;
                        double drop = fc - Filled[m];
                        if (!(drop > 0.0)) continue;
                        double s = drop / Lengths[c * MaxNeighbours + k];
                        if (best < 0 || s > slope || (s == slope && m < best))
                        {
                            best   = m;
                            slope  = s;
                            length = Lengths[c * MaxNeighbours + k];
                        }
                    }
                    if (fc > Heights[c]) State[c] = Lake;
                }
                Receivers[c]       = best >= 0 ? best : c;
                ReceiverLengths[c] = length;
            }
        }

        struct DrainReads
        {
            [ReadOnly] public NativeArray<double> Areas, Filled;
            [ReadOnly] public NativeArray<int>    Receivers, Stack;
            [ReadOnly] public NativeArray<float>  ReceiverLengths;
        }

        // ErosionPass.Drain, then Incise.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct DrainJob : IJob
        {
            public ErosionParams Params;
            public bool          Incise;
            public DrainReads    Land;
            [ReadOnly] public NativeArray<int> State;
            public NativeArray<double> Heights, Drainage;

            public void Execute()
            {
                int n = Drainage.Length;
                for (int i = 0; i < n; i++) Drainage[i] = Land.Areas[i];
                for (int s = n - 1; s >= 0; s--)
                {
                    int i = Land.Stack[s], r = Land.Receivers[i];
                    if (r != i) Drainage[r] = Drainage[r] + Drainage[i];
                }
                if (!Incise) return;

                for (int s = 0; s < n; s++)
                {
                    int i = Land.Stack[s], r = Land.Receivers[i];
                    if (r == i) continue;
                    double hi   = Heights[i];
                    double hr   = State[r] == Lake ? Land.Filled[r] : Heights[r];
                    bool   land = hi > Params.BaseLevel;
                    if (land) hr = math.max(hr, Params.BaseLevel);
                    if (!(hi > hr)) continue;
                    double f = Params.KDt * Params.AreaPower(Drainage[i]) / Land.ReceiverLengths[i];
                    double h = (hi + f * hr) / (1.0 + f);
                    Heights[i] = land ? math.max(h, math.min(hi, Params.BaseLevel + ErosionPass.LandClearance)) : h;
                }
            }
        }

        // ErosionPass.Diffuse's sweep, into Next; the caller swaps the two.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct DiffuseJob : IJobParallelFor
        {
            public double DiffusionKDt, BaseLevel;
            [ReadOnly]  public NativeArray<int>    Neighbours, Receivers;
            [ReadOnly]  public NativeArray<float>  Lengths;
            [ReadOnly]  public NativeArray<double> Heights;
            [WriteOnly] public NativeArray<double> Next;

            public void Execute(int i)
            {
                double h = Heights[i];
                if (Receivers[i] == i)
                {
                    Next[i] = h;
                    return;
                }
                double sum = 0.0;
                for (int k = 0; k < MaxNeighbours; k++)
                {
                    int m = Neighbours[i * MaxNeighbours + k];
                    if (m < 0) continue;
                    double len = Lengths[i * MaxNeighbours + k];
                    sum += (Heights[m] - h) / (len * len);
                }
                double next = h + 0.5 * DiffusionKDt * sum;
                Next[i] = h > BaseLevel ? math.max(next, math.min(h, BaseLevel + ErosionPass.LandClearance)) : next;
            }
        }

        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct ClampJob : IJob
        {
            [ReadOnly] public NativeArray<double> Range;
            public NativeArray<double> Heights;

            public void Execute()
            {
                for (int i = 0; i < Heights.Length; i++)
                    Heights[i] = math.clamp(Heights[i], Range[0], Range[1]);
            }
        }

        // Back onto the whole graph. The sea's interior keeps its heights, which nothing changed, and
        // its routing is what ErosionPass.PlaceSeas and Drain give it.
        [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
        struct ScatterJob : IJob
        {
            [ReadOnly] public NativeArray<int>    Id, Old, LandReceivers, LandStack;
            [ReadOnly] public NativeArray<double> Areas, LandHeights, LandFilled, LandDrainage;

            public NativeArray<double> Heights;
            [WriteOnly] public NativeArray<double> Filled, Drainage;
            [WriteOnly] public NativeArray<int>    Receivers, Stack;

            public void Execute()
            {
                int placed = 0;
                for (int i = 0; i < Id.Length; i++)
                {
                    int j = Id[i];
                    if (j < 0)
                    {
                        Filled[i]       = Heights[i];
                        Drainage[i]     = Areas[i];
                        Receivers[i]    = i;
                        Stack[placed++] = i;
                        continue;
                    }
                    Heights[i]   = LandHeights[j];
                    Filled[i]    = LandFilled[j];
                    Drainage[i]  = LandDrainage[j];
                    Receivers[i] = Old[LandReceivers[j]];
                }
                for (int s = 0; s < LandStack.Length; s++) Stack[placed++] = Old[LandStack[s]];
            }
        }
    }
}
