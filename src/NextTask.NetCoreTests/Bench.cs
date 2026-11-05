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

    static int budgetFailures;

    // A budget is a hard assertion, not a report: an allocation regression on a path the README calls
    // zero-allocation has to fail the build instead of showing up as one larger number in a table.
    static void Measure(string name, int iterations, Action body, double maxBytesPerOp = -1)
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

        var bytesPerOp = (double)allocated / iterations;
        results.Add(new Result
        {
            Name = name,
            Iterations = iterations,
            NanosecondsPerOp = sw.Elapsed.TotalMilliseconds * 1_000_000.0 / iterations,
            BytesPerOp = bytesPerOp
        });
        if (maxBytesPerOp >= 0 && bytesPerOp > maxBytesPerOp + 0.01)
        {
            Console.WriteLine($"FAIL  {name}: {bytesPerOp:F2} B/op exceeds budget {maxBytesPerOp:F2} B/op");
            budgetFailures++;
        }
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

    // Array/vector shapes: the public API documents these as "cold path", which is exactly why they
    // were never measured. They are the ones most likely to be used with a runtime-collected list of
    // tasks, so the combinator overhead matters more there than for the 2/3/4-ary sugar.
    static async NextTask<int[]> WhenAllTypedArray3Async()
    {
        return await NextTask.WhenAll(new[] { NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3) });
    }

    static async NextTask<int> WhenAllVoidArray3Async()
    {
        await NextTask.WhenAll(NextTask.CompletedTask, NextTask.CompletedTask, NextTask.CompletedTask);
        return 0;
    }

    static async NextTask<int> WhenAnyVoidArray3Async()
    {
        return await NextTask.WhenAny(NextTask.CompletedTask, NextTask.CompletedTask, NextTask.CompletedTask);
    }

    static async NextTask<int> WhenAnyTypedArray3Async()
    {
        var (index, _) = await NextTask.WhenAny(new[] { NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3) });
        return index;
    }

    // Pending sources: this is the path that allocates a subscription per child if the node pool is
    // missing, so it is the one that proves pooling rather than just measuring the synchronous case.
    static async NextTask<int> WhenAllPending3Async()
    {
        await NextTask.WhenAll(NextTask.NextFrame(), NextTask.NextFrame(), NextTask.NextFrame());
        return 3;
    }

    static async NextTask<int> WhenAnyPending3Async()
    {
        return await NextTask.WhenAny(NextTask.NextFrame(), NextTask.NextFrame(), NextTask.NextFrame());
    }

    static async NextTask<int> WhenAnyTyped3Async()
    {
        var (index, _, __, ___) = await NextTask.WhenAny(NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3));
        return index;
    }

    static async NextTask<int> WhenAnyTyped4Async()
    {
        var (index, _, __, ___, ____) = await NextTask.WhenAny(
            NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3), NextTask.FromResult(4));
        return index;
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
            }, maxBytesPerOp: 0);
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
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenall: 10k x 3-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAll3Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenall: 10k x 4-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAll4Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenany: 10k x 2-ary", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAny2Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        // The array shapes are measured over a PRE-ALLOCATED task buffer, filled in place each
        // iteration. Building `new[] { ... }` per call would charge the caller's own params array to
        // the combinator and hide the thing under test. What is left to measure is exactly the
        // combinator's own overhead (plus, for the typed shape, the result array the caller asked for).
        {
            int count = 10_000;
            var buffer = new NextTask<int>[3];
            Measure("whenall: 10k x typed array-of-3", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.FromResult(1);
                    buffer[1] = NextTask.FromResult(2);
                    buffer[2] = NextTask.FromResult(3);
                    NextTask.WhenAll(buffer).GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 40); // only the int[3] handed back to the caller
        }

        {
            int count = 10_000;
            var buffer = new NextTask[3];
            Measure("whenall: 10k x void array-of-3", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.CompletedTask;
                    buffer[1] = NextTask.CompletedTask;
                    buffer[2] = NextTask.CompletedTask;
                    NextTask.WhenAll(buffer).GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            var buffer = new NextTask[3];
            Measure("whenall: 10k x 3 pending (nodes)", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.NextFrame();
                    buffer[1] = NextTask.NextFrame();
                    buffer[2] = NextTask.NextFrame();
                    var task = NextTask.WhenAll(buffer);
                    HostLoop.Pump(4);
                    task.GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            var buffer = new NextTask[3];
            Measure("whenany: 10k x void array-of-3", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.CompletedTask;
                    buffer[1] = NextTask.CompletedTask;
                    buffer[2] = NextTask.CompletedTask;
                    NextTask.WhenAny(buffer).GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            var buffer = new NextTask<int>[3];
            Measure("whenany: 10k x typed array-of-3", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.FromResult(1);
                    buffer[1] = NextTask.FromResult(2);
                    buffer[2] = NextTask.FromResult(3);
                    NextTask.WhenAny(buffer).GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            var buffer = new NextTask[3];
            Measure("whenany: 10k x 3 pending (nodes)", count, () =>
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[0] = NextTask.NextFrame();
                    buffer[1] = NextTask.NextFrame();
                    buffer[2] = NextTask.NextFrame();
                    var task = NextTask.WhenAny(buffer);
                    HostLoop.Pump(4);
                    task.GetAwaiter().GetResult();
                }
            }, maxBytesPerOp: 0);
        }

        // The IEnumerable overloads, measured over a pre-built List. A sequence with a count is
        // subscribed straight from it, so the typed shape pays only the result array and the void
        // shapes pay nothing at all — the budgets below are what keeps that true.
        {
            int count = 10_000;
            var list = new System.Collections.Generic.List<NextTask<int>>(3)
            {
                NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3)
            };
            Measure("whenall: 10k x typed list-of-3", count, () =>
            {
                for (int i = 0; i < count; i++) NextTask.WhenAll(list).GetAwaiter().GetResult();
            }, maxBytesPerOp: 40); // only the int[3] handed back to the caller
        }

        {
            int count = 10_000;
            var list = new System.Collections.Generic.List<NextTask>(3)
            {
                NextTask.CompletedTask, NextTask.CompletedTask, NextTask.CompletedTask
            };
            Measure("whenall: 10k x void list-of-3", count, () =>
            {
                for (int i = 0; i < count; i++) NextTask.WhenAll(list).GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            var list = new System.Collections.Generic.List<NextTask>(3)
            {
                NextTask.CompletedTask, NextTask.CompletedTask, NextTask.CompletedTask
            };
            Measure("whenany: 10k x void list-of-3", count, () =>
            {
                for (int i = 0; i < count; i++) NextTask.WhenAny(list).GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenany: 10k x 2-ary typed", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAny2Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenany: 10k x 3-ary typed", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAnyTyped3Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
        }

        {
            int count = 10_000;
            Measure("whenany: 10k x 4-ary typed", count, () =>
            {
                for (int i = 0; i < count; i++) WhenAnyTyped4Async().GetAwaiter().GetResult();
            }, maxBytesPerOp: 0);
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
        if (budgetFailures > 0)
        {
            Console.WriteLine($"{budgetFailures} allocation budget(s) exceeded");
            return 1;
        }
        return yieldSink ? 0 : 1;
    }
}
