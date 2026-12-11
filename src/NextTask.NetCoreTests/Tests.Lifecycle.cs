// Lifecycle regressions found by the production-readiness review: pooled objects must survive
// stale producer references, cross-tenant callbacks, reentrant continuations and failed cleanup.
#pragma warning disable CS1591

using System;
using System.Collections;
using System.Threading;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    static NextTask<(int, int)> reentrantSecond;
    static bool enumeratorReentryCompleted;

    static IEnumerator ThrowAfterOneTick()
    {
        yield return null;
        throw new ApplicationException("enumerator boom");
    }

    static IEnumerator OneFixedTickForTeardown()
    {
        yield return new WaitForFixedUpdate();
    }

    static IEnumerator OneTick()
    {
        yield return null;
    }

    static async NextTaskVoid ReenterEnumeratorAsync()
    {
        try { await ThrowAfterOneTick(); }
        catch (ApplicationException) { }
        // Runs inside the fault callback of the first promise: renting the same pooled instance and
        // then letting the old catch clean up must not wipe the new tenant's driver state.
        await OneTick();
        enumeratorReentryCompleted = true;
    }

    static async NextTaskVoid ReenterWhenAnyAsync(
        AutoResetNextTaskCompletionSource<int> first,
        AutoResetNextTaskCompletionSource<int> second)
    {
        var (win, value) = await NextTask.WhenAny(new[] { new NextTask<int>(first, first.Version) });
        // Runs inside the settlement callback of the first combination.
        reentrantSecond = NextTask.WhenAny(new[] { new NextTask<int>(second, second.Version) });
    }

    /// <summary>Fresh source every time: its token starts at 0, which is what makes the wrapper lease matter.</summary>
    sealed class ManualAsyncUnitSource : INextTaskSource
    {
        NextTaskCompletionSourceCore<AsyncUnit> core;
        public int Version => core.Version;
        public bool TrySetResult() => core.TrySetResult(AsyncUnit.Default);
        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);
        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();
        public void OnCompleted(Action<object> continuation, object state, int token) =>
            core.OnCompleted(continuation, state, token);
        public void GetResult(int token) => core.GetResult(token);
    }

    sealed class ThrowingDisposeEnumerator : IEnumerator, IDisposable
    {
        int step;
        public object Current => null;
        public bool MoveNext() => step++ < 1;
        public void Reset() { }
        public void Dispose() => throw new ApplicationException("dispose boom");
    }

    /// <summary>
    /// Two consumers racing on one completed task: only one may take ownership of the return.
    ///
    /// The guard used to be `if (token != core.Version) return false;` followed by Reset() and the
    /// pool push. Two threads could both pass that check before either reset, each Reset() and each
    /// push, so the pool held the same instance twice — and the next two Create() calls handed one
    /// instance to two tenants, which then overwrote each other's state. The losers' exceptions are
    /// counted, not ignored: a double delivery is allowed (the second consumer may still observe the
    /// value), a shared rent is not.
    /// </summary>
    static void RunPoolReturnRace()
    {
        const int rounds = 600;
        int doubleDelivered = 0;
        int sharedRent = 0;

        for (int round = 0; round < rounds; round++)
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(round);

            Exception left = null;
            Exception right = null;
            using (var gate = new Barrier(2))
            {
                var a = new Thread(() =>
                {
                    gate.SignalAndWait();
                    try { task.GetAwaiter().GetResult(); } catch (Exception ex) { left = ex; }
                });
                var b = new Thread(() =>
                {
                    gate.SignalAndWait();
                    try { task.GetAwaiter().GetResult(); } catch (Exception ex) { right = ex; }
                });
                a.Start();
                b.Start();
                a.Join();
                b.Join();
            }

            if (left == null && right == null) doubleDelivered++;

            // If the same instance went into the pool twice, these two rents are the same object.
            var first = AutoResetNextTaskCompletionSource<int>.Create();
            var second = AutoResetNextTaskCompletionSource<int>.Create();
            if (ReferenceEquals(first, second))
            {
                sharedRent++;
                Console.WriteLine($"       duplicate rent at round {round}: same-object={ReferenceEquals(first, source)}"
                    + $" roundDelivered={left == null}/{right == null}");
            }
        }

        // The rent-based observation only fires when the pool happens to hand out the same object
        // twice, so on its own it is a flaky detector. The push counter sees the second push itself.
#if NEXTTASK_TESTING
        Check(AutoResetNextTaskCompletionSource<int>.DoublePushCount == 0,
            $"pool return race: no pooled source is pushed twice (double pushes: {AutoResetNextTaskCompletionSource<int>.DoublePushCount})");
#endif
        if (sharedRent != 0)
        {
            Console.WriteLine($"       pool return race: {sharedRent}/{rounds} rounds rented one instance twice");
        }
        Console.WriteLine($"       pool return race: {doubleDelivered}/{rounds} rounds delivered to both consumers");

#if NEXTTASK_TESTING
        // Deterministic replay of the interleaving the stress loop above only hopes for: park the first
        // consumer between its ownership check and its reset, let the second consumer run the whole
        // path, then release the first. Before the return claim existed, both reset and both pushed, so
        // the pool held one instance twice and the next two rents were the same object.
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(42);

            using (var parked = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                int entered = 0;
                NextTaskReturnSeam.BeforeReset = _ =>
                {
                    if (Interlocked.Exchange(ref entered, 1) == 0)
                    {
                        parked.Set();
                        release.Wait(TimeSpan.FromSeconds(5));
                    }
                };

                Exception first = null;
                var parkedConsumer = new Thread(() =>
                {
                    try { task.GetAwaiter().GetResult(); } catch (Exception ex) { first = ex; }
                });
                try
                {
                    parkedConsumer.Start();
                    Check(parked.Wait(TimeSpan.FromSeconds(5)), "pool return race: the first consumer parked mid-return");

                    // Runs the same return path to completion while the first one is parked.
                    Exception second = null;
                    try { task.GetAwaiter().GetResult(); } catch (Exception ex) { second = ex; }

                    release.Set();
                    parkedConsumer.Join();

                    var a = AutoResetNextTaskCompletionSource<int>.Create();
                    var b = AutoResetNextTaskCompletionSource<int>.Create();
                    Check(!ReferenceEquals(a, b),
                        "pool return race: a parked consumer cannot push a second copy of the instance"
                        + $" (first={(first == null ? "value" : first.GetType().Name)}, second={(second == null ? "value" : second.GetType().Name)})");
                }
                finally
                {
                    release.Set();
                    if (parkedConsumer.IsAlive) parkedConsumer.Join();
                    NextTaskReturnSeam.BeforeReset = null;
                }
            }
        }
#else
        Skip("pool return race: deterministic interleaving — NEXTTASK_TESTING not defined, the seam is compiled out");
#endif
    }

    /// <summary>
    /// The last thread out of a combination returns it.
    ///
    /// A consumer that is done with a combination announces the return and then backs off while another
    /// callback is still on the instance. The old code cleared its announcement on the way out and relied on
    /// "whoever sees the callback count reach zero first wins"; the callback that drained the count only
    /// bailed. Both threads then saw the other as the winner: the instance never went back to its pool and
    /// its tracker entry was never removed.
    /// </summary>
    static void RunCombineReturnHandoff()
    {
#if NEXTTASK_TESTING
        var winnerSource = AutoResetNextTaskCompletionSource<int>.Create();
        var loserSource = AutoResetNextTaskCompletionSource<int>.Create();
        var winner = new NextTask<int>(winnerSource, winnerSource.Version);
        var loser = new NextTask<int>(loserSource, loserSource.Version);
        var combined = NextTask.WhenAny(new[] { winner, loser });
        winnerSource.TrySetResult(1); // settles the combination; the losing child is still running

        // Isolate the measurement: inside the scenario window nothing else runs, so every instance that
        // comes back to a pool is one of the two this scenario owns.
        TaskPool.ClearAll();
        var pooledBefore = TaskPool.PooledCount;
        using (var consumerClaimed = new ManualResetEventSlim())
        using (var releaseConsumer = new ManualResetEventSlim())
        using (var callbackBailing = new ManualResetEventSlim())
        using (var releaseCallback = new ManualResetEventSlim())
        {
            int consumerParked = 0;
            int callbackParked = 0;
            NextTaskReturnSeam.AfterReturnClaim = _ =>
            {
                if (Interlocked.Exchange(ref consumerParked, 1) == 0)
                {
                    consumerClaimed.Set();
                    releaseConsumer.Wait(TimeSpan.FromSeconds(5));
                }
            };
            NextTaskReturnSeam.BeforeBailExit = _ =>
            {
                if (Interlocked.Exchange(ref callbackParked, 1) == 0)
                {
                    callbackBailing.Set();
                    releaseCallback.Wait(TimeSpan.FromSeconds(5));
                }
            };

            Exception consumerFailure = null;
            Exception callbackFailure = null;
            var consumer = new Thread(() =>
            {
                try { combined.GetAwaiter().GetResult(); } catch (Exception ex) { consumerFailure = ex; }
            });
            var callback = new Thread(() =>
            {
                try { loserSource.TrySetResult(2); } catch (Exception ex) { callbackFailure = ex; }
            });
            try
            {
                consumer.Start();
                Check(consumerClaimed.Wait(TimeSpan.FromSeconds(5)),
                    "combine return handoff: the consumer announced the return");

                // The losing child finishes now: its callback counts itself in and finds the return
                // announced, so it is inside the bail window while the consumer is inside its claim.
                callback.Start();
                Check(callbackBailing.Wait(TimeSpan.FromSeconds(5)),
                    "combine return handoff: the loser's callback reached the bail window");

                // The consumer has to give up here: the count is non-zero.
                releaseConsumer.Set();
                consumer.Join();
                releaseCallback.Set();
                callback.Join();
            }
            finally
            {
                releaseConsumer.Set();
                releaseCallback.Set();
                if (consumer.IsAlive) consumer.Join();
                if (callback.IsAlive) callback.Join();
                NextTaskReturnSeam.AfterReturnClaim = null;
                NextTaskReturnSeam.BeforeBailExit = null;
            }

            Check(consumerFailure == null, $"combine return handoff: the consumer got its result ({consumerFailure?.GetType().Name ?? "no exception"})");
            Check(callbackFailure == null, $"combine return handoff: the losing callback consumed its child ({callbackFailure?.GetType().Name ?? "no exception"})");

            // Three instances have to be back: the combination itself, the consumed loser child and the
            // subscription node that consumed it. A lost handoff leaves the combination out (and its
            // tracker entry behind) while the other two still return.
            var pooledAfter = TaskPool.PooledCount;
            Check(pooledAfter == pooledBefore + 3,
                "combine return handoff: the last one out returned the combination"
                + $" (pool {pooledBefore} -> {pooledAfter}, expected +3)");
        }
#else
        Skip("combine return handoff: deterministic interleaving — NEXTTASK_TESTING not defined, the seam is compiled out");
#endif
    }

    /// <summary>
    /// `ENABLE_IL2CPP` defers the runner/promise return to LastPostLateUpdate (a workaround for an
    /// IL2CPP codegen bug). That call can throw — the loop may not be initialized, or the timing may
    /// not be injected — and it ran from a `finally`/before the publish, so a successful await could
    /// surface as InvalidOperationException and the unobserved exception was dropped on the floor.
    /// This probe removes the timing it defers to and then does exactly those two things.
    /// </summary>
    internal static int RunIl2CppDeferProbe()
    {
#if !ENABLE_IL2CPP
        Console.WriteLine("SKIP  il2cppdefer: ENABLE_IL2CPP not defined, the deferral path is not compiled in");
        return 0;
#else
        var failures = 0;
        void Expect(bool condition, string what)
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  il2cppdefer: {what}");
            if (!condition) failures++;
        }

        // Reachable version of the deferral bug: a task whose source is already complete can be awaited
        // without a player loop at all, and then the only thing the `finally` does is defer the return.
        // If that throws, an await that had already succeeded surfaces as an exception instead.
        var completed = new NextTaskCompletionSource<int>();
        completed.TrySetResult(9);
        int early = 0;
        Exception earlyCaught = null;
        try { early = AwaitCompletedAsync(completed).GetAwaiter().GetResult(); }
        catch (Exception ex) { earlyCaught = ex; }
        Expect(earlyCaught == null && early == 9,
            $"an await of an already-complete source survives an unusable loop (value={early}, caught={earlyCaught?.GetType().Name ?? "none"})");

        var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);
        // The case the deferral cannot honour: the timing it defers to is not there.
        PlayerLoopHelper.ClearTiming(PlayerLoopTiming.LastPostLateUpdate);

        long failuresBefore = PlayerLoopHelper.LoopItemFailureCount;
        var valueTask = ValueAfterYieldAsync();
        HostLoop.Pump(3);
        int value = 0;
        Exception caught = null;
        try { value = valueTask.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
        Expect(caught == null && value == 7,
            $"an await that succeeded still delivers its value (value={value}, caught={caught?.GetType().Name ?? "none"})");
        Expect(PlayerLoopHelper.LoopItemFailureCount == failuresBefore,
            $"a return that cannot be deferred is not a loop item failure (delta={PlayerLoopHelper.LoopItemFailureCount - failuresBefore})");

        // The void path returns the runner before publishing; a throw in between skipped the publish.
        int published = 0;
        Action<Exception> handler = _ => published++;
        NextTaskScheduler.UnobservedTaskException += handler;
        try
        {
            ThrowAfterYield();
            HostLoop.Pump(3);
        }
        finally
        {
            NextTaskScheduler.UnobservedTaskException -= handler;
        }

        Expect(published == 1, $"an unobserved exception still reaches the hub (published={published})");
        return failures == 0 ? 0 : 1;
#endif
    }

#if ENABLE_IL2CPP
    static async NextTask<int> ValueAfterYieldAsync()
    {
        await NextTask.Yield();
        return 7;
    }

    static async NextTask<int> AwaitCompletedAsync(NextTaskCompletionSource<int> source)
    {
        return await source.Task;
    }

    static async NextTaskVoid ThrowAfterYield()
    {
        await NextTask.Yield();
        throw new ApplicationException("il2cppdefer boom");
    }
#endif

    static int RunLifecycleRegressions()
    {
        // L1. A stale producer reference must not pre-complete a source that is sitting in the pool:
        //     otherwise the next Create() hands out a task that is already Succeeded with a stranger's
        //     value. (This is the window UniTask's cached version guards; the re-rented window is
        //     covered by CreateUnpooled below.)
        {
            MarkTrackerBaseline();
            var a = AutoResetNextTaskCompletionSource<int>.Create();
            var ta = new NextTask<int>(a, a.Version);
            a.TrySetResult(1);
            Check(ta.GetAwaiter().GetResult() == 1, "lease: the first tenant delivers its value");

            // The source is back in its pool and has not been re-rented yet.
            var staleResult = a.TrySetResult(99);
            var staleCanceled = a.TrySetCanceled();
            var staleFaulted = a.TrySetException(new ApplicationException("stale"));
            Check(!staleResult && !staleCanceled && !staleFaulted,
                $"lease: stale TrySet* are rejected while pooled (result={staleResult}, canceled={staleCanceled}, faulted={staleFaulted})");

            var b = AutoResetNextTaskCompletionSource<int>.Create();
            Check(ReferenceEquals(a, b), "lease: precondition - the pooled instance is re-rented");
            Check(b.UnsafeGetStatus() == NextTaskStatus.Pending,
                $"lease: a freshly rented source is not pre-completed by a stale producer (got {b.UnsafeGetStatus()})");
            var tb = new NextTask<int>(b, b.Version);
            b.TrySetResult(2);
            Check(tb.GetAwaiter().GetResult() == 2, "lease: the new tenant delivers its own value");
            CheckTrackerDrained("lease: the source lifecycle drains");
        }

        // L1b. A producer handle that outlives its task (an event handler that is never unsubscribed) must
        //      use a non-pooled source: the pooled instance is re-rented and a raw reference cannot be told
        //      apart from the new tenant.
        {
            MarkTrackerBaseline();
            var a = AutoResetNextTaskCompletionSource<int>.CreateUnpooled();
            var ta = new NextTask<int>(a, a.Version);
            a.TrySetResult(1);
            Check(ta.GetAwaiter().GetResult() == 1, "unpooled: the first tenant delivers its value");

            var b = AutoResetNextTaskCompletionSource<int>.CreateUnpooled();
            Check(!ReferenceEquals(a, b), "unpooled: no instance is shared between logical sources");

            a.TrySetResult(99); // the stale handler fires again: it can only touch its own dead source
            Check(b.UnsafeGetStatus() == NextTaskStatus.Pending,
                $"unpooled: a stale producer cannot complete another source (got {b.UnsafeGetStatus()})");
            var tb = new NextTask<int>(b, b.Version);
            b.TrySetResult(2);
            Check(tb.GetAwaiter().GetResult() == 2, "unpooled: the new source delivers its own value");
            CheckTrackerDrained("unpooled: both sources drain");
        }

        // L2. Fixed-arity WhenAll: a child callback from a previous tenant must not touch the new one.
        {
            MarkTrackerBaseline();
            var s1 = AutoResetNextTaskCompletionSource<int>.Create();
            var s2 = AutoResetNextTaskCompletionSource<int>.Create();
            var first = NextTask.WhenAll(new NextTask<int>(s1, s1.Version), new NextTask<int>(s2, s2.Version));
            s1.TrySetException(new ApplicationException("tenant1"));
            var firstThrew = false;
            try { first.GetAwaiter().GetResult(); } catch (ApplicationException) { firstThrew = true; }
            Check(firstThrew, "tenant isolation: the first WhenAll faults");

            var s3 = AutoResetNextTaskCompletionSource<int>.Create();
            var s4 = AutoResetNextTaskCompletionSource<int>.Create();
            var second = NextTask.WhenAll(new NextTask<int>(s3, s3.Version), new NextTask<int>(s4, s4.Version));

            s2.TrySetResult(99); // stale child of tenant 1, fires while tenant 2 owns the promise
            HostLoop.Pump(1);
            Check(second.Status == NextTaskStatus.Pending,
                $"tenant isolation: a stale child does not settle the new WhenAll (got {second.Status})");

            s3.TrySetResult(3);
            s4.TrySetResult(4);
            if (second.Status == NextTaskStatus.Succeeded)
            {
                var (v1, v2) = second.GetAwaiter().GetResult();
                Check(v1 == 3 && v2 == 4, $"tenant isolation: the new WhenAll delivers its own tuple (got {v1},{v2})");
            }
            else
            {
                Check(false, $"tenant isolation: the new WhenAll never succeeded (got {second.Status})");
            }
            CheckTrackerDrained("tenant isolation: both tenants drain");
        }

        // L3. 3-ary WhenAll, stale callback from a faulted tenant.
        {
            MarkTrackerBaseline();
            var a = AutoResetNextTaskCompletionSource<int>.Create();
            var b = AutoResetNextTaskCompletionSource<int>.Create();
            var c = AutoResetNextTaskCompletionSource<int>.Create();
            var first = NextTask.WhenAll(
                new NextTask<int>(a, a.Version),
                new NextTask<int>(b, b.Version),
                new NextTask<int>(c, c.Version));
            a.TrySetException(new ApplicationException("tenant1"));
            try { first.GetAwaiter().GetResult(); } catch (ApplicationException) { }

            var d = AutoResetNextTaskCompletionSource<int>.Create();
            var e = AutoResetNextTaskCompletionSource<int>.Create();
            var f = AutoResetNextTaskCompletionSource<int>.Create();
            var second = NextTask.WhenAll(
                new NextTask<int>(d, d.Version),
                new NextTask<int>(e, e.Version),
                new NextTask<int>(f, f.Version));

            b.TrySetResult(90);
            c.TrySetResult(91);
            HostLoop.Pump(1);
            Check(second.Status == NextTaskStatus.Pending,
                $"tenant isolation (3-ary): stale children do not settle the new WhenAll (got {second.Status})");
            d.TrySetResult(1); e.TrySetResult(2); f.TrySetResult(3);
            if (second.Status == NextTaskStatus.Succeeded)
            {
                var (x, y, z) = second.GetAwaiter().GetResult();
                Check(x == 1 && y == 2 && z == 3, $"tenant isolation (3-ary): own tuple delivered (got {x},{y},{z})");
            }
            else
            {
                Check(false, $"tenant isolation (3-ary): the new WhenAll never succeeded (got {second.Status})");
            }
            CheckTrackerDrained("tenant isolation (3-ary): all children drain");
        }

        // L4. A fault in a WhenAll must not abandon the remaining children: fixed-arity, fault first.
        {
            MarkTrackerBaseline();
            var combined = NextTask.WhenAll(
                NextTask.FromException<int>(new ApplicationException("first")),
                NextTask.DelayFrame(3).AsAsyncUnitNextTask());
            try { combined.GetAwaiter().GetResult(); } catch (ApplicationException) { }
            HostLoop.Pump(8);
            CheckTrackerDrained("fault drain (2-ary): the pending sibling is consumed");
        }

        // L5. Same, fault arrives after subscription (both children pending).
        {
            MarkTrackerBaseline();
            var s1 = AutoResetNextTaskCompletionSource<int>.Create();
            var s2 = AutoResetNextTaskCompletionSource<int>.Create();
            var combined = NextTask.WhenAll(new NextTask<int>(s1, s1.Version), new NextTask<int>(s2, s2.Version));
            s1.TrySetException(new ApplicationException("later"));
            try { combined.GetAwaiter().GetResult(); } catch (ApplicationException) { }
            s2.TrySetResult(2);
            HostLoop.Pump(2);
            CheckTrackerDrained("fault drain (2-ary, later fault): the sibling is consumed");
        }

        // L6. Array WhenAll with a synchronous fault in the first slot: the rest must still be consumed.
        {
            MarkTrackerBaseline();
            var combined = NextTask.WhenAll(new[]
            {
                NextTask.FromException<int>(new ApplicationException("first")),
                NextTask.DelayFrame(3)
            });
            try { combined.GetAwaiter().GetResult(); } catch (ApplicationException) { }
            HostLoop.Pump(8);
            CheckTrackerDrained("fault drain (array): children after a synchronous fault are consumed");
        }

        // L7. WhenAny reentrancy: the continuation consumes the combination and creates another one on
        //     the same tick. The old callback must not touch the instance after user code ran.
        {
            MarkTrackerBaseline();
            var a = AutoResetNextTaskCompletionSource<int>.Create();
            var b = AutoResetNextTaskCompletionSource<int>.Create();
            reentrantSecond = default;
            ReenterWhenAnyAsync(a, b).Forget();
            HostLoop.Pump(1);

            a.TrySetResult(1); // settlement -> option: the continuation creates the second WhenAny
            Check(reentrantSecond.Status == NextTaskStatus.Pending,
                $"reentrancy (WhenAny): the second combination starts pending (got {reentrantSecond.Status})");

            b.TrySetResult(2);
            HostLoop.Pump(1);
            var status = reentrantSecond.Status;
            Check(status == NextTaskStatus.Succeeded,
                $"reentrancy (WhenAny): the second combination completes (got {status})");
            if (status == NextTaskStatus.Succeeded)
            {
                var (win, value) = reentrantSecond.GetAwaiter().GetResult();
                Check(win == 0 && value == 2, $"reentrancy (WhenAny): its own result is delivered (got {win},{value})");
            }
            CheckTrackerDrained("reentrancy (WhenAny): both combinations drain");
        }

        // L8. Enumerator fault reentrancy: the fault continuation starts another await on the same
        //     pooled promise; the old catch must not clear the new tenant's stack.
        {
            MarkTrackerBaseline();
            enumeratorReentryCompleted = false;
            ReenterEnumeratorAsync().Forget();
            HostLoop.Pump(10);
            Check(enumeratorReentryCompleted, "reentrancy (IEnumerator): the new await completes after the old fault");
            CheckTrackerDrained("reentrancy (IEnumerator): both coroutines drain");
        }

        // L9. A throwing Dispose during cancellation must not leave the task pending.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            var task = ((IEnumerator)new ThrowingDisposeEnumerator()).WithCancellation(cts.Token);
            HostLoop.Pump(1);
            cts.Cancel();
            HostLoop.Pump(4);
            Check(task.Status == NextTaskStatus.Canceled,
                $"cleanup (IEnumerator): a throwing Dispose still leaves the task canceled (got {task.Status})");
            if (task.Status == NextTaskStatus.Canceled)
            {
                bool canceledThrew = false;
                try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { canceledThrew = true; }
                Check(canceledThrew, "cleanup (IEnumerator): the cancellation is observable");
            }
            CheckTrackerDrained("cleanup (IEnumerator): the promise drains");
        }

        // L10. AsyncUnit wrapper: a stale wrapper task must not consume the re-rented wrapper's inner
        //      source. The inner tokens are equal on purpose (both sources are fresh, version 0), so only
        //      the wrapper's own lease can tell the two rentals apart.
        {
            var f1 = new ManualAsyncUnitSource();
            var f2 = new ManualAsyncUnitSource();
            var stale = new NextTask(f1, f1.Version).AsAsyncUnitNextTask();
            f1.TrySetResult();
            stale.GetAwaiter().GetResult(); // consumes the inner and releases the wrapper

            var current = new NextTask(f2, f2.Version).AsAsyncUnitNextTask(); // re-rents the same wrapper, inner token 0
            Check(!ReferenceEquals(stale.SourceOrNull, null) && ReferenceEquals(stale.SourceOrNull, current.SourceOrNull),
                "lease (AsyncUnit wrapper): precondition - the wrapper instance was re-rented");
            f2.TrySetResult();

            var staleThrew = false;
            try { stale.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { staleThrew = true; }
            Check(staleThrew, "lease (AsyncUnit wrapper): a stale wrapper task is rejected");

            var currentOk = true;
            try { current.GetAwaiter().GetResult(); } catch (Exception) { currentOk = false; }
            Check(currentOk, "lease (AsyncUnit wrapper): the current tenant still delivers");
        }

        // L12. The real play-mode teardown runs each timing's Run() then Clear(), Update before
        //      FixedUpdate. A coroutine parked on a fixed wait is dropped by Update.Clear while still
        //      pending; its fixed node still runs afterwards and completes it. The deferred return must
        //      then see no outstanding entry and pool the instance.
        {
            MarkTrackerBaseline();
            var task = OneFixedTickForTeardown().WithCancellation(CancellationToken.None);
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);      // parks on the fixed node
            var before = TaskPool.PooledCount;
            PlayerLoopHelper.ClearTiming(PlayerLoopTiming.Update); // Run already no-op'd; Clear drops it
            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);      // the node still fires and completes it
            task.GetAwaiter().GetResult();
            // Exactly two returns: the fixed-step node and the coroutine promise itself.
            Check(TaskPool.PooledCount == before + 2,
                $"teardown: real order - the node and the instance return to their pools (pool {before} -> {TaskPool.PooledCount})");
            CheckTrackerDrained("teardown: real order - no tracker residue");

            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);
            CheckTrackerDrained("teardown: real order - nothing is resurrected");
        }

        // L12b. A completed but still-registered promise dropped by Clear returns immediately.
        {
            MarkTrackerBaseline();
            var task = OneFixedTickForTeardown().WithCancellation(CancellationToken.None);
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);
            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);
            task.GetAwaiter().GetResult();                    // consumed; the return waits for the Update entry

            var before = TaskPool.PooledCount;
            var dropped = PlayerLoopHelper.ClearTiming(PlayerLoopTiming.Update);
            Check(dropped >= 1, $"teardown: the Update entry is dropped (got {dropped})");
            Check(TaskPool.PooledCount > before,
                $"teardown: the deferred promise returns to its pool (pool {before} -> {TaskPool.PooledCount})");
            CheckTrackerDrained("teardown: no tracker residue after the drop");
        }

        // L11. A wrapper consumed through a fault/cancel path must still go back to its pool.
        {
            MarkTrackerBaseline();
            var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
            var wrapperTask = new NextTask(source, source.Version).AsAsyncUnitNextTask();
            source.TrySetCanceled();
            try { wrapperTask.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }

            var next = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
            var nextWrapper = new NextTask(next, next.Version).AsAsyncUnitNextTask();
            Check(ReferenceEquals(wrapperTask.SourceOrNull, nextWrapper.SourceOrNull),
                "wrapper pool: a canceled wrapper is returned to its pool");
            next.TrySetResult(AsyncUnit.Default);
            nextWrapper.GetAwaiter().GetResult();
            CheckTrackerDrained("wrapper pool: the canceled inner drains");
        }

        return failures;
    }

    /// <summary>
    /// Runs in its own process (Program: `-- uninit`): the player loop must not have been injected
    /// yet. A task created before initialization has to fail with an actionable message, not a
    /// bare NullReferenceException.
    /// </summary>
    internal static int RunUninitializedProbe()
    {
#if NEXTTASK_TASK_TRACKING
        TaskTracker.Enabled = true;
        TaskTracker.Clear();
#endif
        var baseline = TaskTracker.Count;
        var beforePool = TaskPool.PooledCount;
        try
        {
            NextTask.Delay(1);
            Console.WriteLine("FAIL  uninit: creating a task before Initialize returned normally");
            return 1;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not initialized"))
        {
            Console.WriteLine($"PASS  uninit: actionable error before Initialize ({ex.Message})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  uninit: expected InvalidOperationException, got {ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        // Every delayed/waiting kind rents a pooled promise before the loop is validated. A throw
        // from AddAction must put that promise back; otherwise the tracker entry it registered on
        // Rent() outlives the failure. Each kind is created separately so one leak is attributable.
        var kinds = new (string Name, Action Create)[]
        {
            ("Yield", () => NextTask.Yield(CancellationToken.None)),
            ("NextFrame", () => NextTask.NextFrame()),
            ("Delay", () => NextTask.Delay(TimeSpan.FromMilliseconds(1))),
            ("DelayFrame", () => NextTask.DelayFrame(1)),
        };
        foreach (var kind in kinds)
        {
            try
            {
                kind.Create();
                Console.WriteLine($"FAIL  uninit/{kind.Name}: creation before Initialize returned normally");
                return 1;
            }
            catch (InvalidOperationException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL  uninit/{kind.Name}: unexpected {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        var after = TaskTracker.Count;
        var afterPool = TaskPool.PooledCount;
        // The tracker must be unchanged (Rent() registered an entry; the rollback removed it) and
        // the pool must have grown: a leaked promise would leave its entry tracked instead.
        var ok = after == baseline && afterPool > beforePool;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  uninit: failed scheduling returns its rent (tracker {after}/{baseline}, pool {afterPool}/{beforePool})");
        return ok ? 0 : 1;
    }

    /// <summary>Ensures a race promise rented before loop validation is returned on AddAction failure.</summary>
    internal static int RunRaceUninitializedProbe()
    {
#if NEXTTASK_TASK_TRACKING
        TaskTracker.Enabled = true;
        TaskTracker.Clear();
#endif
        var inner = AutoResetNextTaskCompletionSource<int>.Create();
        var baseline = TaskTracker.Count;
        var beforePool = TaskPool.PooledCount;
        try
        {
            new NextTask<int>(inner, inner.Version).Timeout(TimeSpan.FromSeconds(1));
            Console.WriteLine("FAIL  raceuninit: Timeout returned before Initialize");
            return 1;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not initialized"))
        {
            var after = TaskTracker.Count;
            var pooled = TaskPool.PooledCount;
            var ok = after == baseline && pooled > beforePool;

            var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopHelper.Initialize(ref loop);
            var recovered = AutoResetNextTaskCompletionSource<int>.Create();
            var recoveredTask = new NextTask<int>(recovered, recovered.Version)
                .Timeout(TimeSpan.FromSeconds(1));
            recovered.TrySetResult(7);
            HostLoop.Pump(2);
            var value = recoveredTask.GetAwaiter().GetResult();
            ok &= value == 7 && TaskTracker.Count == baseline;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  raceuninit: tracker={after} baseline={baseline} pooled={pooled} before={beforePool} recovered={value}");
            return ok ? 0 : 1;
        }
        finally
        {
            inner.TrySetResult(1);
            new NextTask<int>(inner, inner.Version).GetAwaiter().GetResult();
        }
    }
}
