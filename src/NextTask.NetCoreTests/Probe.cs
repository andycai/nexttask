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
