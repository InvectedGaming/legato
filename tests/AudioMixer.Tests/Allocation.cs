using System.Runtime.ExceptionServices;

namespace AudioMixer.Tests;

/// <summary>
/// The zero-allocation tests. They run in this collection, which xUnit runs on its own after every parallel collection, so no
/// other test shares the process (JIT, type initialisation, GC) while they measure.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationCollection
{
    public const string Name = "Allocation (not parallel)";
}

/// <summary>
/// Measures what an audio-thread code path allocates. <see cref="GC.GetAllocatedBytesForCurrentThread"/> counts everything the
/// calling thread allocates, including one-time runtime work (interning a method's string literals the first time it is
/// compiled, class initialisation, tiered-compilation transitions). A test thread from the xUnit pool may have run other code
/// before, or run continuations in between; so the sequence runs on a dedicated, fresh thread, first once to warm up (every
/// method compiled and every type initialised on that thread), then again while measuring. The thread runs nothing else.
/// </summary>
public static class Allocation
{
    /// <summary>Bytes allocated by the second run of <paramref name="sequence"/> (the first run warms up).</summary>
    public static long Measure(Action sequence) => Measure(sequence, sequence);

    /// <summary>Bytes allocated by <paramref name="measured"/>, after <paramref name="warmUp"/> ran on the same dedicated thread.</summary>
    public static long Measure(Action warmUp, Action measured)
    {
        long bytes = -1;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                warmUp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                measured();
                bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        }, maxStackSize: 16 << 20) { IsBackground = true, Name = "allocation probe" };
        thread.Start();
        thread.Join();
        error?.Throw();
        return bytes;
    }
}
