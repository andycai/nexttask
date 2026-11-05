// Behaviour of the pooled combiners (WhenAll/WhenAny over arrays and the fixed-arity WhenAny).
// The rewrite moved these paths off the object[] + boxing + async-unwrap engine onto pooled
// subscription nodes, so the risks are no longer "wrong tuple shape" but lifecycle: a losing WhenAny
// child must still be consumed, a stale node from a previous tenant must not touch the new one, and a
// fault must not be delivered twice.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    // 90. Every combinator validates its arguments. A null array or enumerable used to reach
    //     `tasks.Length` / `foreach` and surface as a NullReferenceException from library internals,
    //     which reads like a library bug rather than a caller mistake.
    static int RunCombinerArgumentChecks()
    {
        void ExpectNull(string what, Action call)
        {
            try
            {
                call();
                Check(false, $"{what} throws ArgumentNullException (it returned normally)");
            }
            catch (ArgumentNullException ex)
            {
                Check(ex.ParamName != null, $"{what} names the parameter (got {ex.ParamName ?? "none"})");
            }
            catch (Exception ex)
            {
                Check(false, $"{what} throws ArgumentNullException (got {ex.GetType().Name})");
            }
        }

        ExpectNull("WhenAll<T>(null array)", () => NextTask.WhenAll<int>(null));
        ExpectNull("WhenAll(null array)", () => NextTask.WhenAll((NextTask[])null));
        ExpectNull("WhenAll<T>(null enumerable)", () => NextTask.WhenAll<int>((System.Collections.Generic.IEnumerable<NextTask<int>>)null));
        ExpectNull("WhenAll(null enumerable)", () => NextTask.WhenAll((System.Collections.Generic.IEnumerable<NextTask>)null));
        ExpectNull("WhenAny<T>(null array)", () => NextTask.WhenAny<int>(null));
        ExpectNull("WhenAny(null array)", () => NextTask.WhenAny((NextTask[])null));
        ExpectNull("WhenAny<T>(null enumerable)", () => NextTask.WhenAny<int>((System.Collections.Generic.IEnumerable<NextTask<int>>)null));
        ExpectNull("WhenAny(null enumerable)", () => NextTask.WhenAny((System.Collections.Generic.IEnumerable<NextTask>)null));

        return failures;
    }

    static int RunCombinerSemantics()
    {
        // 56. WhenAll over an array: values land in the caller's array, in index order.
        {
            var r = NextTask.WhenAll(new[] { NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3) });
            var values = r.GetAwaiter().GetResult();
            Check(values.Length == 3 && values[0] == 1 && values[1] == 2 && values[2] == 3,
                $"WhenAll array delivers values in order (got [{string.Join(",", values)}])");
        }

        // 57. WhenAll over pending children: waits for all of them, not just the first.
        {
            MarkTrackerBaseline();
            var task = NextTask.WhenAll(new[] { NextTask.NextFrame(), NextTask.DelayFrame(3), NextTask.NextFrame() });
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Pending, "WhenAll array stays pending while a child is running");
            RunUntilComplete(task);
            Check(task.Status == NextTaskStatus.Succeeded, "WhenAll array completes when the slowest child does");
            task.GetAwaiter().GetResult();
            CheckTrackerDrained("WhenAll array drains its children");
        }

        // 58. A fault wins over the remaining children, and the children that finish afterwards are still
        //     consumed (otherwise each of them leaks a pooled instance + tracker entry).
        {
            MarkTrackerBaseline();
            var slow = AutoResetNextTaskCompletionSource<int>.Create();
            var slowTask = new NextTask<int>(slow, slow.Version);
            var faulted = NextTask.FromException<int>(new ApplicationException("first"));

            var combined = NextTask.WhenAll(new[] { slowTask, faulted });
            var threw = false;
            try { combined.GetAwaiter().GetResult(); }
            catch (ApplicationException) { threw = true; }
            Check(threw, "WhenAll array propagates the child exception");

            slow.TrySetResult(5); // arrives after the fault: nobody will read it
            HostLoop.Pump(1);
            CheckTrackerDrained("WhenAll array consumes children that finish after a fault");
        }

        // 59. Cancellation of a child surfaces as OperationCanceledException, not as a fault.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceledChild = NextTask.DelayFrame(1, PlayerLoopTiming.Update, cts.Token);
            var combined = NextTask.WhenAll(new[] { canceledChild, NextTask.FromResult(2) });
            HostLoop.Pump(3);
            Check(combined.Status == NextTaskStatus.Canceled, $"a canceled child cancels WhenAll (got {combined.Status})");
            var threw = false;
            try { combined.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { threw = true; }
            Check(threw, "the aggregate throws OperationCanceledException");
            CheckTrackerDrained("canceled WhenAll drains");
        }

        // 60. WhenAny typed array: first winner's index and value.
        {
            MarkTrackerBaseline();
            var slow = AutoResetNextTaskCompletionSource<int>.Create();
            var slowTask = new NextTask<int>(slow, slow.Version);
            var combined = NextTask.WhenAny(new[] { slowTask, NextTask.FromResult(77) });

            var (index, value) = combined.GetAwaiter().GetResult();
            Check(index == 1 && value == 77, $"WhenAny picks the finished child (got index {index}, value {value})");

            // The loser is still pending: completing it must consume it, not corrupt the (already pooled)
            // combiner and not leak.
            slow.TrySetResult(9);
            HostLoop.Pump(1);
            CheckTrackerDrained("WhenAny consumes the loser when it finally finishes");
        }

        // 61. WhenAny must not be settled by a stale node from a previous tenant of the same pooled
        //     instance. This is the pool-corruption case the epoch check exists for.
        {
            MarkTrackerBaseline();
            var a = AutoResetNextTaskCompletionSource<int>.Create();
            var b = AutoResetNextTaskCompletionSource<int>.Create();
            var taskA = new NextTask<int>(a, a.Version);
            var taskB = new NextTask<int>(b, b.Version);

            // Tenant 1: settles on A, so B's node stays registered.
            Check(!ReferenceEquals(a, b), "the two children are distinct sources (pool gave two instances)");
            var first = NextTask.WhenAny(new[] { taskA, taskB });
            a.TrySetResult(1);
            var (index1, value1) = first.GetAwaiter().GetResult();
            Check(index1 == 0 && value1 == 1,
                $"tenant 1 settles on its finished child (got index {index1}, value {value1})");
            // first is now back in the pool, with B's node still registered against epoch 1.

            // Tenant 2 must be the same closed generic type, otherwise it cannot land on the same pooled
            // instance and the test would pass without ever exercising the epoch check.
            var c = AutoResetNextTaskCompletionSource<int>.Create();
            var d = AutoResetNextTaskCompletionSource<int>.Create();
            var second = NextTask.WhenAny(new[] { new NextTask<int>(c, c.Version), new NextTask<int>(d, d.Version) });

            b.TrySetResult(2); // the stale node fires here, against tenant 2's instance
            HostLoop.Pump(1);
            Check(second.Status == NextTaskStatus.Pending,
                $"a stale node must not settle the new tenant (got {second.Status})");

            // The stale child must still have been consumed (returned to its pool), otherwise it leaks
            // even though nobody will ever read it. Checked by pool identity, because a pending tenant-2
            // is legitimately tracked and would muddy a tracker count here.
            var recycled = AutoResetNextTaskCompletionSource<int>.Create();
            Check(ReferenceEquals(b, recycled), "the stale child was consumed and returned to its pool");
            recycled.TrySetResult(0);
            new NextTask<int>(recycled, recycled.Version).GetAwaiter().GetResult();

            c.TrySetResult(3);
            var (index2, value2) = second.GetAwaiter().GetResult();
            Check(index2 == 0 && value2 == 3, $"tenant 2 delivers its own result (got {index2}, {value2})");

            // The loser of tenant 2 is still running: let it finish so the drain check measures the
            // combiner, not the test's own impatience.
            d.TrySetResult(4);
            HostLoop.Pump(1);
            CheckTrackerDrained("tenant 2 drains both children");
        }

        // 62. Fixed-arity WhenAny: only the winner's slot carries a value.
        {
            var combined = NextTask.WhenAny(NextTask.FromResult(10), NextTask.FromResult(20), NextTask.FromResult(30));
            var (index, v1, v2, v3) = combined.GetAwaiter().GetResult();
            Check(index == 0 && v1 == 10 && v2 == 0 && v3 == 0,
                $"WhenAny 3-ary reports index 0 and only its value (got {index}, {v1}, {v2}, {v3})");
        }

        {
            var slow = AutoResetNextTaskCompletionSource<int>.Create();
            var slowTask = new NextTask<int>(slow, slow.Version);
            var combined = NextTask.WhenAny(slowTask, NextTask.FromResult(20), NextTask.FromResult(30), NextTask.FromResult(40));
            var (index, v1, v2, v3, v4) = combined.GetAwaiter().GetResult();
            Check(index == 1 && v1 == 0 && v2 == 20 && v3 == 0 && v4 == 0,
                $"WhenAny 4-ary reports the middle winner (got {index}, {v1}, {v2}, {v3}, {v4})");
            slow.TrySetResult(1);
            HostLoop.Pump(1);
        }

        // 63. A fault inside WhenAny wins immediately and names the real cause.
        {
            var combined = NextTask.WhenAny(
                NextTask.FromException<int>(new InvalidOperationException("boom")),
                NextTask.FromResult(1));
            var threw = false;
            try { combined.GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) { threw = ex.Message == "boom"; }
            Check(threw, "WhenAny propagates a child fault instead of reporting a winner");
        }

        // 64. Empty inputs: WhenAll is trivially completed, WhenAny is a caller bug.
        {
            var emptyAll = NextTask.WhenAll(Array.Empty<NextTask<int>>());
            Check(emptyAll.Status == NextTaskStatus.Succeeded, "WhenAll of nothing is completed");
            Check(emptyAll.GetAwaiter().GetResult().Length == 0, "WhenAll of nothing delivers an empty array");

            var emptyEnumerable = NextTask.WhenAll(new System.Collections.Generic.List<NextTask<int>>());
            Check(emptyEnumerable.Status == NextTaskStatus.Succeeded,
                "WhenAll of an empty IEnumerable is completed");
            Check(emptyEnumerable.GetAwaiter().GetResult().Length == 0,
                "WhenAll of an empty IEnumerable delivers an empty array");

            var emptyVoid = NextTask.WhenAll(Array.Empty<NextTask>());
            Check(emptyVoid.Status == NextTaskStatus.Succeeded, "WhenAll of nothing (void) is completed");

            var threw = false;
            try { NextTask.WhenAny(Array.Empty<NextTask>()); }
            catch (ArgumentException) { threw = true; }
            Check(threw, "WhenAny of nothing throws ArgumentException");
        }

        // 65. A pooled child that had already completed (not FromResult: a real source) is still consumed,
        //     so the combination does not pin it.
        {
            MarkTrackerBaseline();
            var done = AutoResetNextTaskCompletionSource<int>.Create();
            done.TrySetResult(42);
            var doneTask = new NextTask<int>(done, done.Version);

            var values = NextTask.WhenAll(new[] { doneTask }).GetAwaiter().GetResult();
            Check(values[0] == 42, $"an already-completed pooled child delivers its value (got {values[0]})");

            // Consuming it returned it to the pool: the next rent is the same instance.
            var next = AutoResetNextTaskCompletionSource<int>.Create();
            Check(ReferenceEquals(done, next), "the already-completed child was returned to its pool");
            next.TrySetResult(0);
            new NextTask<int>(next, next.Version).GetAwaiter().GetResult();
            CheckTrackerDrained("an already-completed child does not stay tracked");
        }

        // 66. Repeated combinations reuse their promises: no growth, no stale state leaking between runs.
        {
            MarkTrackerBaseline();
            for (var i = 0; i < 200; i++)
            {
                var values = NextTask.WhenAll(new[] { NextTask.FromResult(i), NextTask.FromResult(i + 1) })
                    .GetAwaiter().GetResult();
                if (values[0] != i || values[1] != i + 1)
                {
                    Check(false, $"combination #{i} delivered wrong values ({values[0]}, {values[1]})");
                    break;
                }
            }
            Check(true, "200 sequential combinations all deliver their own values");

            var pending = 0;
            for (var i = 0; i < 200; i++)
            {
                var any = NextTask.WhenAny(new[] { NextTask.FromResult(i), NextTask.FromResult(-1) });
                var (index, value) = any.GetAwaiter().GetResult();
                pending += index == 0 && value == i ? 0 : 1;
            }
            Check(pending == 0, $"200 sequential WhenAny runs all pick their own first child (misses {pending})");
            CheckTrackerDrained("repeated combinations drain");
        }

        // 67. The void -> AsyncUnit wrapper is pooled: repeated use allocates nothing once warm, and the
        //     second consume of one wrapper still throws instead of corrupting the pool.
        {
            MarkTrackerBaseline();
            var sources = new AutoResetNextTaskCompletionSource<int>[64];
            for (var i = 0; i < sources.Length; i++) sources[i] = AutoResetNextTaskCompletionSource<int>.Create();

            var wrappers = new NextTask<AsyncUnit>[sources.Length];
            for (var i = 0; i < sources.Length; i++)
            {
                wrappers[i] = new NextTask<int>(sources[i], sources[i].Version).AsNextTask().AsAsyncUnitNextTask();
                sources[i].TrySetResult(i);
            }
            for (var i = 0; i < wrappers.Length; i++) wrappers[i].GetAwaiter().GetResult();
            CheckTrackerDrained("AsAsyncUnitNextTask wrappers drain");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                var source = AutoResetNextTaskCompletionSource<int>.Create();
                var wrapper = new NextTask<int>(source, source.Version).AsNextTask().AsAsyncUnitNextTask();
                source.TrySetResult(i);
                wrapper.GetAwaiter().GetResult();
            }
            var perOp = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
#if NEXTTASK_TASK_TRACKING
            // Tracking allocates an Entry + WeakReference per task by design; the zero-allocation claim
            // belongs to the shipping build, which the default pass measures.
            Skip($"AsAsyncUnitNextTask reuses its wrapper — tracking build allocates by design (measured {perOp} B/op)");
#else
            Check(perOp == 0, $"AsAsyncUnitNextTask reuses its wrapper (measured {perOp} B/op)");
#endif

            // Second consume of an already-consumed wrapper is rejected by the inner source's token guard.
            var one = AutoResetNextTaskCompletionSource<int>.Create();
            var once = new NextTask<int>(one, one.Version).AsNextTask().AsAsyncUnitNextTask();
            one.TrySetResult(1);
            once.GetAwaiter().GetResult();
            var threw = false;
            try { once.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException) { threw = true; }
            Check(threw, "consuming a pooled wrapper twice is rejected, not silently reused");
        }

        // 68. The IEnumerable overloads do not build a List first. For a sequence with a count (array,
        //     List<T>, any IList) they subscribe straight from it, so the only allocation left is the result
        //     array the caller asked for; the void overloads allocate nothing at all.
        {
            const int children = 4;
            var typed = new NextTask<int>[children];
            var typedList = new System.Collections.Generic.List<NextTask<int>>(children);
            var voidTasks = new NextTask[children];
            var voidList = new System.Collections.Generic.List<NextTask>(children);
            for (var i = 0; i < children; i++)
            {
                typed[i] = NextTask.FromResult(i);
                typedList.Add(typed[i]);
                voidTasks[i] = NextTask.CompletedTask;
                voidList.Add(voidTasks[i]);
            }

            long Measure(Action call)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                call();
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            // Warm up both shapes so pooled combiners and subscription nodes are already retained.
            for (var i = 0; i < 3; i++)
            {
                NextTask.WhenAll(typed).GetAwaiter().GetResult();
                NextTask.WhenAll(typedList).GetAwaiter().GetResult();
                NextTask.WhenAll(voidTasks).GetAwaiter().GetResult();
                NextTask.WhenAll(voidList).GetAwaiter().GetResult();
            }

            var arrayBytes = Measure(() => NextTask.WhenAll(typed).GetAwaiter().GetResult());
            var listBytes = Measure(() => NextTask.WhenAll(typedList).GetAwaiter().GetResult());
            var voidArrayBytes = Measure(() => NextTask.WhenAll(voidTasks).GetAwaiter().GetResult());
            var voidListBytes = Measure(() => NextTask.WhenAll(voidList).GetAwaiter().GetResult());
            var anyListBytes = Measure(() =>
            {
                var (win, _) = NextTask.WhenAny(typedList).GetAwaiter().GetResult();
                if (win != 0) throw new InvalidOperationException("unexpected winner " + win);
            });

            Console.WriteLine($"       IEnumerable overloads: WhenAll<T> array={arrayBytes} B list={listBytes} B,"
                + $" WhenAll array={voidArrayBytes} B list={voidListBytes} B, WhenAny list={anyListBytes} B");
#if NEXTTASK_TASK_TRACKING
            Skip("IEnumerable overloads materialise nothing extra — tracking build allocates by design");
#else
            Check(listBytes == arrayBytes,
                $"IEnumerable overloads: a List input costs what an array input costs ({listBytes} B vs {arrayBytes} B)");
            Check(voidListBytes == voidArrayBytes && voidListBytes == 0,
                $"IEnumerable overloads: the void overload allocates nothing ({voidListBytes} B vs {voidArrayBytes} B)");
            Check(anyListBytes == 0, $"IEnumerable overloads: WhenAny allocates nothing ({anyListBytes} B)");
#endif
            CheckTrackerDrained("IEnumerable overloads drain their children");
        }

        return failures;
    }
}
