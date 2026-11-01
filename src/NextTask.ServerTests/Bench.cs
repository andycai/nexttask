#pragma warning disable CS1591

using System;
using System.Diagnostics;
using System.Threading;
using Next.Tasks;

// Cost table for the manual build. Numbers are machine-relative; the point is the shape:
// per-tick cost of N parked waits (a poll, not a timer wheel), and the per-handler allocation of
// the suspend/resume path.
static class Bench
{
    static async NextTaskVoid YieldLoop(int count)
    {
        for (var i = 0; i < count; i++) await NextTask.Yield();
    }

    static async NextTaskVoid Handler(int delayMs)
    {
        await NextTask.Delay(delayMs);
        Interlocked.Increment(ref done);
    }

    static int done;

    static void Pump(int frames = 1)
    {
        for (var i = 0; i < frames; i++) PlayerLoopHelper.Pump();
    }

    internal static int Run()
    {
        PlayerLoopHelper.InitializeManual();
        Console.WriteLine("== NextTask manual build: cost table ==");

        // 1. one idle pump with N parked waits. The batch is canceled after measuring: a parked wait
        //    that stays alive would be revisited by every later pump in this run (the poll cost is
        //    exactly what section 1 measures, so leaving 200k of them behind would distort sections 2-4).
        foreach (var n in new[] { 1_000, 10_000, 50_000, 200_000 })
        {
            using var cts = new CancellationTokenSource();
            var batch = new NextTask[n];
            for (var i = 0; i < n; i++)
            {
                batch[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime,
                    PlayerLoopTiming.Update, cts.Token);
            }
            Pump();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            const int pumps = 100;
            for (var i = 0; i < pumps; i++) Pump();
            sw.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            var perPumpUs = sw.Elapsed.TotalMilliseconds / pumps * 1000.0;
            Console.WriteLine($"{n,7} parked waits: {perPumpUs,9:F1} us/pump ({perPumpUs * 1000 / n,5:F1} ns/wait), "
                + $"alloc {allocated,5} B total, still pending={batch[n - 1].Status}");

            cts.Cancel();
            Pump(2); // canceled waits are consumed and returned to the pool on the next ticks
        }

        // 2. spawn/drain a burst of suspending handlers, and the allocation each one costs.
        //    Counters are read relative to the value at spawn time: a batch that finished late must not
        //    be credited to the next batch.
        foreach (var n in new[] { 1_000, 10_000, 50_000 })
        {
            for (var pass = 0; pass < 2; pass++) // pass 0 warms the pools, pass 1 is the reported one
            {
                var start = Volatile.Read(ref done);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var before = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < n; i++) { var spawned = Handler(1); }
                var spawnMs = sw.Elapsed.TotalMilliseconds;

                var pumps = 0;
                sw.Restart();
                while (Volatile.Read(ref done) - start < n && pumps < 200)
                {
                    PlayerLoopHelper.Pump();
                    pumps++;
                }
                var drainMs = sw.Elapsed.TotalMilliseconds;
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var finished = Volatile.Read(ref done) - start;

                if (pass == 0) continue;
                Console.WriteLine($"{n,7} handlers:      spawn {spawnMs,6:F1} ms, drain {drainMs,6:F1} ms over {pumps} pumps, "
                    + $"alloc {allocated / (double)n,5:F1} B/handler, done={finished}");
            }
        }

        // 3. cross-thread hop latency: how long until a worker's continuation runs on the world thread
        var worstMs = 0.0;
        for (var i = 0; i < 20; i++)
        {
            using var doneEvent = new ManualResetEventSlim();
            var sw = Stopwatch.StartNew();
            var worker = new Thread(() =>
            {
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => doneEvent.Set());
            });
            worker.IsBackground = true;
            worker.Start();
            while (!doneEvent.IsSet && sw.ElapsedMilliseconds < 1000)
            {
                PlayerLoopHelper.Pump();
                Thread.SpinWait(50);
            }
            worker.Join();
            if (sw.Elapsed.TotalMilliseconds > worstMs) worstMs = sw.Elapsed.TotalMilliseconds;
        }
        Console.WriteLine($"cross-thread hop: worst {worstMs:F2} ms over 20 runs (pump-bound)");

        // 4. allocation of the zero-allocation path (a budget, not a report)
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var warmYield = YieldLoop(1000);
        Pump(1200);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var measuredYield = YieldLoop(100_000);
        Pump(100_500);
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var bytes = allocAfter - allocBefore;
        Console.WriteLine($"100k await Yield(): {bytes} B total");
        if (bytes != 0)
        {
            Console.WriteLine("FAIL  100k await Yield() is not zero-allocation");
            return 1;
        }
        return 0;
    }
}
