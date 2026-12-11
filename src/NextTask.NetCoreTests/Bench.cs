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

    sealed class Scenario
    {
        public string Name;
        public int Iterations;
        public Action Body;
        public double MaxBytesPerOp = -1;

        // One entry per sampled round. The report is the median, not a single run: a single run of
        // this set has been observed to swing by 60x (see .mozi/reports/2026-12-08-perf-and-slim.md, 2).
        public readonly System.Collections.Generic.List<double> NsPerOpSamples =
            new System.Collections.Generic.List<double>();

        // Same samples, timed by process CPU time instead of wall clock. On a shared machine the
        // wall clock mostly measures the scheduler; CPU time stays comparable while the box is busy,
        // which is what scripts/bench.sh falls back to when the load gate trips.
        public readonly System.Collections.Generic.List<double> CpuNsPerOpSamples =
            new System.Collections.Generic.List<double>();

        // Worst sample, not the last one: an allocation that only happens while a pool grows is still
        // an allocation, and a budget of 0 B/op is meant to fail on it.
        public double WorstBytesPerOp;
        public int Gc0;
        public int Gc1;
        public int Gc2;
        public TimeSpan PauseDuration;
    }

    static readonly System.Collections.Generic.List<Scenario> scenarios = new System.Collections.Generic.List<Scenario>();

    // Cached: constructing a Process inside a sample window would bill its allocation to the scenario.
    static readonly Process self = Process.GetCurrentProcess();

    static int budgetFailures;

    // A budget is a hard assertion, not a report: an allocation regression on a path the README calls
    // zero-allocation has to fail the build instead of showing up as one larger number in a table.
    //
    // Nothing is timed here. Scenarios are only registered; the driver below (RunAll) owns warmup,
    // sampling and the budget check, so every scenario gets the same measurement discipline.
    static void Measure(string name, int iterations, Action body, double maxBytesPerOp = -1)
    {
        scenarios.Add(new Scenario
        {
            Name = name,
            Iterations = iterations,
            Body = body,
            MaxBytesPerOp = maxBytesPerOp
        });
    }

    // Measurement discipline (plan section 3.2):
    //   M1  >=3 warmup rounds and >=5 sampled rounds, report median with min-max.
    //   M2  rounds are interleaved: every scenario runs once per round, round after round, so a
    //       machine that gets busy halfway is one slow round instead of one arbitrary slow row.
    //   M3  GC collection counts and total pause time are printed per scenario, so a one-off GC
    //       hitch can be attributed instead of guessed at.
    //   M4  CPU model, core count and load average are printed in the header, so a number is never
    //       read as comparable across machines or across load.
    //
    // TieredCompilation is false in the project file (the finalizer tests need it), which means the
    // full-JIT compile of a scenario can land inside a timing window. The warmup rounds are sized for
    // that, not copied from default-JIT advice.
    const int WarmupRounds = 3;

    // Nine samples, not five: interference only ever adds time, so the minimum over more samples is a
    // tighter estimate of the code's own cost. This box is shared — nine samples give the smallest one
    // a real chance of having run uninterrupted.
    const int SampleRounds = 9;

    static void RunAll()
    {
        for (int round = 0; round < WarmupRounds; round++)
        {
            foreach (var s in scenarios)
            {
                s.Body();
                HostLoop.Pump(4);
            }
        }

        for (int round = 0; round < SampleRounds; round++)
        {
            foreach (var s in scenarios)
            {
                HostLoop.Pump(4);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                int gc0 = GC.CollectionCount(0);
                int gc1 = GC.CollectionCount(1);
                int gc2 = GC.CollectionCount(2);
                var pause = GC.GetTotalPauseDuration();

                long before = GC.GetAllocatedBytesForCurrentThread();
                var cpuBefore = self.TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                s.Body();
                sw.Stop();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var cpuElapsed = self.TotalProcessorTime - cpuBefore;

                s.Gc0 += GC.CollectionCount(0) - gc0;
                s.Gc1 += GC.CollectionCount(1) - gc1;
                s.Gc2 += GC.CollectionCount(2) - gc2;
                s.PauseDuration += GC.GetTotalPauseDuration() - pause;

                s.NsPerOpSamples.Add(sw.Elapsed.TotalMilliseconds * 1_000_000.0 / s.Iterations);
                s.CpuNsPerOpSamples.Add(cpuElapsed.TotalMilliseconds * 1_000_000.0 / s.Iterations);
                s.WorstBytesPerOp = Math.Max(s.WorstBytesPerOp, (double)allocated / s.Iterations);
                HostLoop.Pump(4);
            }
        }
    }

    static double Median(System.Collections.Generic.List<double> values)
    {
        var copy = new double[values.Count];
        values.CopyTo(copy);
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return copy.Length % 2 == 0 ? (copy[mid - 1] + copy[mid]) / 2.0 : copy[mid];
    }

    // Machine identity for the header (M4). Shelling out once per run is fine; this is not the
    // hot path, and reading it in-process would need a native call for the CPU brand string anyway.
    static string Shell(string file, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using (var p = Process.Start(psi))
            {
                string text = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                return string.IsNullOrEmpty(text) ? "unknown" : text.Replace('\n', ' ').Replace('\r', ' ');
            }
        }
        catch
        {
            return "unknown";
        }
    }

    static string CpuModel()
    {
        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
        {
            return Shell("sysctl", "-n machdep.cpu.brand_string");
        }
        try
        {
            foreach (var line in System.IO.File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name"))
                {
                    int colon = line.IndexOf(':');
                    if (colon >= 0) return line.Substring(colon + 1).Trim();
                }
            }
        }
        catch { }
        return "unknown";
    }

    // 1/5/15-minute load averages without parsing `uptime` output (the separator differs between
    // macOS and Linux). Used for the BENCHENV line that scripts/bench.sh gates on: a wall-clock
    // median on a machine with more runnable tasks than cores is not a number, it is a coin toss.
    static double[] LoadAverages()
    {
        var load = new[] { double.NaN, double.NaN, double.NaN };
        try
        {
            string text;
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
            {
                text = Shell("sysctl", "-n vm.loadavg").Replace("{", "").Replace("}", "");
            }
            else
            {
                text = System.IO.File.ReadAllText("/proc/loadavg");
            }
            var parts = text.Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < 3 && i < parts.Length; i++)
            {
                if (double.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
                {
                    load[i] = v;
                }
            }
        }
        catch { }
        return load;
    }

    static int Report()
    {
        RunAll();

        Console.WriteLine("bench: NextTask host micro-benchmarks");
        Console.WriteLine($"machine: {CpuModel()} | cpus={Environment.ProcessorCount} | runtime={Environment.Version} | serverGC={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine($"load:    {Shell("uptime", "")}");
        Console.WriteLine($"rounds:  {WarmupRounds} warmup + {SampleRounds} sampled, interleaved");

        // Machine-readable environment line; scripts/bench.sh gates the stability verdict on it.
        var load = LoadAverages();
        Console.WriteLine("BENCHENV\t" + string.Join("\t",
            Environment.ProcessorCount.ToString(),
            load[0].ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            load[1].ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            load[2].ToString("F2", System.Globalization.CultureInfo.InvariantCulture)));
        Console.WriteLine();
        Console.WriteLine($"{"scenario",-46} {"iterations",12} {"median ns/op",12} {"cpu ns/op",12} {"min",10} {"max",10} {"spread",6} {"B/op",8} {"gc0",5} {"gc1",4} {"gc2",4} {"pause_ms",9}");
        Console.WriteLine(new string('-', 150));

        foreach (var s in scenarios)
        {
            double median = Median(s.NsPerOpSamples);
            double min = s.NsPerOpSamples[0];
            double max = s.NsPerOpSamples[0];
            foreach (var sample in s.NsPerOpSamples)
            {
                if (sample < min) min = sample;
                if (sample > max) max = sample;
            }
            double spread = median > 0 ? (max - min) / median * 100.0 : 0;

            Console.WriteLine($"{s.Name,-46} {s.Iterations,12} {median,12:F1} {Median(s.CpuNsPerOpSamples),12:F1} {min,10:F1} {max,10:F1} {spread,6:F0}% {s.WorstBytesPerOp,8:F2} {s.Gc0,5} {s.Gc1,4} {s.Gc2,4} {s.PauseDuration.TotalMilliseconds,9:F1}");

            // Machine-readable twin of the row above; scripts/bench.sh compare consumes it.
            Console.WriteLine("BENCHROW\t" + string.Join("\t",
                s.Name,
                s.Iterations.ToString(),
                median.ToString("F3"),
                min.ToString("F3"),
                max.ToString("F3"),
                s.WorstBytesPerOp.ToString("F2"),
                s.Gc0.ToString(),
                s.Gc1.ToString(),
                s.Gc2.ToString(),
                s.PauseDuration.TotalMilliseconds.ToString("F3"),
                Median(s.CpuNsPerOpSamples).ToString("F3")));

            if (s.MaxBytesPerOp >= 0 && s.WorstBytesPerOp > s.MaxBytesPerOp + 0.01)
            {
                Console.WriteLine($"FAIL  {s.Name}: {s.WorstBytesPerOp:F2} B/op exceeds budget {s.MaxBytesPerOp:F2} B/op");
                budgetFailures++;
            }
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

    // One task per element of the batch: the whole chain (builder state machine, promise, pool,
    // runner resume) is entered once per task instead of once per loop iteration.
    static async NextTaskVoid DelayFrameChainAsync(int[] done)
    {
        await NextTask.DelayFrame(1);
        done[0]++;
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

        // Empty-loop floor: this row creates no task and touches no library code, so every other row
        // can be read as `library cost = row_ns - pump_ns`. Without it, "the library got faster" and
        // "the machine got busier" are indistinguishable.
        Measure("pump-only: 100k empty frames", 100_000, () => HostLoop.Pump(100_000));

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

        // The report's target N, measured instead of assumed: 1M tasks alive at the same time, each
        // awaiting one frame. This is not a zero-allocation row and does not budget as one: the
        // instance pool has a retention cap, so most of 1M simultaneously-pending tasks allocate.
        // Read ns/task, B/task and the spread, not "is it zero".
        {
            int count = 1_000_000;
            var done = new int[1];
            Measure("whole chain: 1M concurrent DelayFrame(1)+await", count, () =>
            {
                done[0] = 0;
                for (int i = 0; i < count; i++) DelayFrameChainAsync(done).Forget();
                HostLoop.Pump(4);
                yieldSink = done[0] == count;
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

        // Fault floor: this row is dominated by the runtime, not by us. Measured on the host with a
        // standalone probe (2026-12-09, net8 Release, 10k iterations, median of 5): a bare
        // `try { throw new InvalidOperationException(); } catch { }` costs ~22 us/op, and reusing the
        // same exception instance is no faster (22.8-23.0 us) — so the price is dispatch, not
        // allocation. Against that floor the row's 23.8 us leaves <2.5 us for everything we do, and
        // `NextTask.FromException` (allocation + ExceptionDispatchInfo.Capture) is only 0.14-0.25 us
        // of it; the rest is EDI dispatch and the state machine's own allocations, not isolated here.
        // Read this row as "how expensive is a throw here",
        // and do not chase it as library overhead (see .mozi/reports/2026-12-08-perf-and-slim.md §9.9).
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

        return Report();
    }
}
