using System;
using UnityEngine.Profiling;

namespace Sonoma.Tests
{
    // Counts the managed allocations an action makes on this thread, through the Profiler's GC.Alloc
    // marker: the Recorder the Test Framework's Is.Not.AllocatingGCMemory() reads, as a count, so a
    // failure says how many.
    //
    // GC.GetAllocatedBytesForCurrentThread is no alternative. Under the Editor's Mono it does not
    // move: a thousand 1 KB arrays read as 0 bytes (M6a, step 4). SelectorDoesNotAllocatePerFrame
    // used it from M3a until then, so until then it could not fail.
    //
    // Editor only, like the tests that use it. Burst jobs on worker threads are not counted, and
    // allocate nothing managed anyway. Create the delegate before calling this: a lambda's closure
    // is allocated where the lambda is written, outside the recording.
    static class GcAllocations
    {
        public static int Count(Action action)
        {
            var recorder = Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            try
            {
                action();
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }
            return recorder.sampleBlockCount;
        }
    }
}
