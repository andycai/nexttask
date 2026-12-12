// Per-component probe for the delay path: which of AddAction (lock), the promise lease, or the
// create/resume machinery owns the per-task microsecond. Temporary measurement tool; see
// .mozi/reports/2026-12-12-attribution-profile.md.
//
// Run: dotnet run -c Release --project src/NextTask.NetCoreTests -- probe
#pragma warning disable CS1591

using System;
using System.Diagnostics;
using System.Threading;
using Next.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;

static class Probe
{
    const int N = 200_000;

    sealed class Dummy : IPlayerLoopItem
    {
        public bool MoveNext() => false;
    }

    sealed class ProbePromise : LoopPromise<ProbePromise, AsyncUnit>
    {
        protected override bool MoveNextCore() => false;
        protected override void ResetState() { }

        public static void RentReturn()
        {
            var p = Rent();
            p.ReturnToPool(p.core.Version);
        }
    }

    static readonly Dummy dummy = new Dummy();
    static readonly object lockTarget = new object();

    static int left;

    static void Report(string name, double nsPerOp, double bytesPerOp)
    {
        Console.WriteLine($"{name}\t{nsPerOp:F1} ns/op\t{bytesPerOp:F1} B/op");
    }

    static void Time(string name, Action body)
    {
        // One warm-up round so JIT and the pool's growth are not billed to the median.
        body();
        var samples = new double[5];
        var allocs = new double[5];
        for (int round = 0; round < 5; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long before = GC.GetTotalAllocatedBytes(true);
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            body();
            var elapsed = Process.GetCurrentProcess().TotalProcessorTime - cpu;
            allocs[round] = (double)(GC.GetTotalAllocatedBytes(true) - before) / N;
            samples[round] = elapsed.TotalMilliseconds * 1_000_000 / N;
        }
        Array.Sort(samples);
        Array.Sort(allocs);
        Report(name, samples[2], allocs[2]);
    }

    public static int Run()
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        HostLoop.Pump(2);

        Time("lock (uncontended)", () =>
        {
            for (int i = 0; i < N; i++)
            {
                lock (lockTarget) { }
            }
        });

        Time("AddAction", () =>
        {
            left = N;
            for (int i = 0; i < N; i++) PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, dummy);
            PlayerLoopHelper.ClearTiming(PlayerLoopTiming.Update);
        });

        Time("promise rent+return", () =>
        {
            for (int i = 0; i < N; i++) ProbePromise.RentReturn();
        });

        Time("DelayFrame(20) create", () =>
        {
            left = N;
            for (int i = 0; i < N; i++) NextTask.DelayFrame(20).Forget();
            PlayerLoopHelper.ClearTiming(PlayerLoopTiming.Update);
        });

        Time("DelayFrame(1) one cycle", () =>
        {
            left = N;
            for (int i = 0; i < N; i++) OneDelay().Forget();
            HostLoop.Pump(3);
            if (Volatile.Read(ref left) != 0) throw new Exception($"delay cycle: {left} left");
        });

        Time("Yield one cycle", () =>
        {
            left = N;
            for (int i = 0; i < N; i++) OneYield().Forget();
            HostLoop.Pump(3);
            if (Volatile.Read(ref left) != 0) throw new Exception($"yield cycle: {left} left");
        });

        return 0;
    }

    // Steady-state cost of 200k long timers that never become due: the number the pump optimization
    // has to move. Shared token, because that is the case the incremental index is allowed to skip.
    public static int RunDelayPump()
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        HostLoop.Pump(2);

        foreach (var count in new[] { 1_000, 10_000, 200_000 })
        {
            MeasureSteady(count, sharedToken: true);
            MeasureSteady(count, sharedToken: false);
        }
        return 0;
    }

    static void MeasureSteady(int count, bool sharedToken)
    {
        using var cts = new CancellationTokenSource();
        var token = sharedToken ? cts.Token : CancellationToken.None;
        var pending = new NextTask[count];
        for (int i = 0; i < count; i++)
        {
            pending[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime, PlayerLoopTiming.Update, token);
        }
        pending[0].Forget();
        HostLoop.Pump(2);

        const int pumps = 100;
        var samples = new double[pumps];
        for (int i = 0; i < pumps; i++)
        {
            var sw = Stopwatch.StartNew();
            HostLoop.Pump(1);
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        Console.WriteLine($"delaypump	{count}	sharedToken={sharedToken}	median={samples[pumps / 2]:F3} ms" +
                          $"	p95={samples[(int)(pumps * 0.95)]:F3} ms	mean={Mean(samples):F3} ms");

        cts.Cancel();
        HostLoop.Pump(2);
    }

    // What the parked batch costs in memory: 200k 1h timers, measured before the first pump (items
    // already in the runner's slot array) and after the batch forms (the second array). The delta is
    // the price of the optimization; the released figure shows the batch is dropped, not leaked.
    public static int RunDelayMemory()
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        HostLoop.Pump(2);

        long Heap()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(true);
        }

        var baseline = Heap();

        using var cts = new CancellationTokenSource();
        var tasks = new NextTask[200_000];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime, PlayerLoopTiming.Update, cts.Token);
        }
        var enqueued = Heap();
        HostLoop.Pump(2);
        var parked = Heap();

        cts.Cancel();
        HostLoop.Pump(2);
        cts.Dispose();
        var released = Heap();

        long perTask = (enqueued - baseline) / tasks.Length;
        long batch = parked - enqueued;
        Console.WriteLine($"delaymem\ttasks={tasks.Length}\tbaseline={baseline / 1024.0:F1} KiB" +
                          $"\tenqueued={enqueued / 1024.0:F1} KiB (+{perTask} B/task)" +
                          $"\tparked={parked / 1024.0:F1} KiB (+{batch / 1024.0:F1} KiB batch" +
                          $" = {batch / tasks.Length:F1} B/task)" +
                          $"\treleased={released / 1024.0:F1} KiB (-{(parked - released) / 1024.0:F1} KiB)");
        GC.KeepAlive(tasks);
        return 0;
    }

    // A mixed workload must still skip: 5k per-frame waiters and a churn of short delays run every
    // frame, with and without 50k parked 1h timers. The difference is what the batch costs while
    // other work keeps the scan awake; against the old per-item poll (50k x ~43 ns = ~2.15 ms) it
    // gives the share of frames the batch is still skipped in practice.
    public static int RunMixedPump()
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        HostLoop.Pump(2);

        MeasureMixed(parked: 0);
        MeasureMixed(parked: 50_000);
        return 0;
    }

    static void MeasureMixed(int parked)
    {
        using var cts = new CancellationTokenSource();
        var parkedTasks = new NextTask[parked];
        for (int i = 0; i < parked; i++)
        {
            parkedTasks[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime, PlayerLoopTiming.Update, cts.Token);
        }

        var waiters = new NextTask[5_000];
        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i] = NextTask.WaitUntil(() => false, PlayerLoopTiming.Update, cts.Token);
        }
        HostLoop.Pump(2);

        const int pumps = 60;
        var samples = new double[pumps];
        for (int i = 0; i < pumps; i++)
        {
            for (int j = 0; j < 200; j++)
            {
                NextTask.Delay(16, DelayType.DeltaTime, PlayerLoopTiming.Update, cts.Token).Forget();
            }
            var sw = Stopwatch.StartNew();
            HostLoop.Pump(1);
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        Console.WriteLine($"mixpump\tparked={parked}\tmedian={samples[pumps / 2]:F3} ms" +
                          $"\tp95={samples[(int)(pumps * 0.95)]:F3} ms\tmean={Mean(samples):F3} ms");

        cts.Cancel();
        HostLoop.Pump(2);
    }

    static double Mean(double[] sorted)
    {
        double total = 0;
        for (int i = 0; i < sorted.Length; i++) total += sorted[i];
        return total / sorted.Length;
    }

    static async NextTaskVoid OneDelay()
    {
        await NextTask.DelayFrame(1);
        Interlocked.Decrement(ref left);
    }

    static async NextTaskVoid OneYield()
    {
        await NextTask.Yield();
        Interlocked.Decrement(ref left);
    }
}
