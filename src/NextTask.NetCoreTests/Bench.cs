// Host-side micro-benchmarks for NextTask. Allocation and timing numbers are only meaningful
// relative to the same machine/run; scripts/bench.sh runs the same set before/after a change.
//
// Run: ./scripts/bench.sh   (dotnet run -c Release --project src/NextTask.NetCoreTests -- bench)
#pragma warning disable CS1591

using System;
using System.Diagnostics;
using System.Threading;
using Next.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;

static class Bench
{

    sealed class Result
    {
        public string Name;
        public int Iterations;
        public double NanosecondsPerOp;
        public double BytesPerOp;
    }

    static readonly System.Collections.Generic.List<Result> results = new System.Collections.Generic.List<Result>();

    static void Measure(string name, int iterations, Action body)
    {
        // warmup
        body();
        HostLoop.Pump(4);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        body();
        sw.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        results.Add(new Result
        {
            Name = name,
            Iterations = iterations,
            NanosecondsPerOp = sw.Elapsed.TotalMilliseconds * 1_000_000.0 / iterations,
            BytesPerOp = (double)allocated / iterations
        });
        HostLoop.Pump(4);
    }

    // ---- scenarios ----

    static bool yieldSink;
    static async NextTaskVoid YieldLoopAsync(int count)
    {
        for (int i = 0; i < count; i++) await NextTask.Yield();
        yieldSink = true;
    }

    static async NextTaskVoid DelayFrameLoopAsync(int count)
    {
        for (int i = 0; i < count; i++) await NextTask.DelayFrame(1);
    }

    static async NextTaskVoid NextFrameLoopAsync(int count)
    {
        for (int i = 0; i < count; i++) await NextTask.NextFrame();
    }

    static async NextTask<int> SyncChainAsync()
    {
        return await NextTask.FromResult(1) + await NextTask.FromResult(2);
    }

    static async NextTask<(int, int)> WhenAll2Async()
    {
        return await NextTask.WhenAll(NextTask.FromResult(1), NextTask.FromResult(2));
    }

    static async NextTask<(int, int, int)> WhenAll3Async()
    {
        return await NextTask.WhenAll(NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3));
    }

    static async NextTask<(int, int, int, int)> WhenAll4Async()
    {
        return await NextTask.WhenAll(
            NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3), NextTask.FromResult(4));
    }

    static async NextTask<int> WhenAny2Async()
    {
        var (index, _, __) = await NextTask.WhenAny(NextTask.FromResult(1), NextTask.FromResult(2));
        return index;
    }

    static async NextTaskVoid FaultAwaitAsync()
    {
        try { await NextTask.FromException(new InvalidOperationException("bench")); }
        catch (InvalidOperationException) { }
    }

    static async NextTaskVoid DelayFrameAwaitAsync()
    {
        await NextTask.DelayFrame(1);
    }

    internal static int Run()
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        HostLoop.Pump(2);

        // Runner dispatch: many independent continuations queued into one frame. This isolates the
        // player-loop runner's own cost, which is what the lock/reentrancy change touches. Kept under
        // the pool cap so instance reuse is not part of the measurement.
        {
            int count = 50_000;
            Measure("runner: 50k continuations in one Update", count, () =>
            {
                int remaining = count;
                for (int i = 0; i < count; i++)
                {
                    PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => remaining--);
                }
                HostLoop.Pump(2);
                yieldSink = remaining == 0;
            });
        }

        // Same shape, deliberately above the retention cap: the pool stops retaining, so the
        // overflow is re-allocated. This is the bounded-pool tradeoff, measured instead of assumed.
        {
            int count = 200_000;
            Measure("pool overflow: 200k continuations over the cap", count, () =>
            {
                int remaining = count;
                for (int i = 0; i < count; i++)
                {
                    PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => remaining--);
                }
                HostLoop.Pump(2);
                yieldSink = remaining == 0;
            });
        }

        // Yield path: 100k awaits driven across frames (the number quoted in the README).
        {
            int count = 100_000;
            Measure("yield: 100k awaits", count, () =>
            {
                YieldLoopAsync(count).Forget();
                HostLoop.Pump(count + 8);
            });
        }

        {
            int count = 10_000;
            Measure("nextframe: 10k awaits", count, () =>
            {
                NextFrameLoopAsync(count).Forget();
                HostLoop.Pump(count + 8);
            });
        }

        {
            int count = 10_000;
            Measure("delayframe(1): 10k awaits", count, () =>
            {
                DelayFrameLoopAsync(count).Forget();
                HostLoop.Pump(count * 2 + 8);
            });
        }

        {
            int count = 10_000;
            Measure("sync: 10k FromResult chains", count, () =>
            {
                for (int i = 0; i < count; i++) SyncChainAsync().GetAwaiter().GetResult();
            });
        }

        {
            int count = 10_000;
            Measure("whenall: 10k x 2-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAll2Async().GetAwaiter().GetResult();
            });
        }

        {
            int count = 10_000;
            Measure("whenall: 10k x 3-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAll3Async().GetAwaiter().GetResult();
            });
        }

        {
            int count = 10_000;
            Measure("whenall: 10k x 4-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAll4Async().GetAwaiter().GetResult();
            });
        }

        {
            int count = 10_000;
            Measure("whenany: 10k x 2-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAny2Async().GetAwaiter().GetResult();
            });
        }

        {
            int count = 10_000;
            Measure("exception: 10k faulted awaits", count, () =>
            {
                for (int i = 0; i < count; i++) FaultAwaitAsync().Forget();
                HostLoop.Pump(4);
            });
        }

        {
            int count = 10_000;
            Measure("cancel: 10k already-canceled awaits", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    var t = NextTask.FromCanceled(new CancellationToken(true));
                    try { t.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                }
            });
        }

        Console.WriteLine($"{"scenario",-46} {"iterations",12} {"ns/op",10} {"bytes/op",10}");
        Console.WriteLine(new string('-', 82));
        foreach (var r in results)
        {
            Console.WriteLine($"{r.Name,-46} {r.Iterations,12} {r.NanosecondsPerOp,10:F1} {r.BytesPerOp,10:F2}");
        }
        Console.WriteLine();
        Console.WriteLine($"verified={yieldSink} runtime={Environment.Version} gc={System.Runtime.GCSettings.IsServerGC}");
        return yieldSink ? 0 : 1;
    }
}
