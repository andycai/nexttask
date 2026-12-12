// Host-side behavior verification for NextTask (run: dotnet run --project Test).
// Uses stubbed UnityEngine; drives the real injected player loop.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;

static partial class Tests
{
    static int failures;

    static void Check(bool cond, string name)
    {
        Console.WriteLine($"{(cond ? "PASS" : "FAIL")}  {name}");
        if (!cond) failures++;
    }

    /// <summary>A check that this build cannot make. Printed, never counted as a pass.</summary>
    static void Skip(string name) => Console.WriteLine($"SKIP  {name}");

    /// <summary>
    /// "The tracker drained" can only be believed in a build where the tracker is compiled in.
    /// TaskTracker.TrackActiveTask is [Conditional], so in the default host build these assertions used
    /// to be compiled away and always passed; scripts/verify.sh runs a second pass with
    /// NEXTTASK_TASK_TRACKING defined, where the same assertions actually measure something.
    /// </summary>
    static void MarkTrackerBaseline()
    {
#if NEXTTASK_TASK_TRACKING
        trackerBaseline = TaskTracker.Snapshot().Count;
#endif
    }

    static void CheckTrackerDrained(string what)
    {
#if NEXTTASK_TASK_TRACKING
        // A scenario that finishes work on a pool thread removes its tracker entry from that thread, so an
        // immediate snapshot on the main thread races the removal: measured 3 failures in 10 runs before
        // this wait existed (and 2 in 10 on the pre-change baseline, i.e. it was never about this slice).
        //
        // Waiting does not weaken the assertion: a leaked entry is never removed, so it still fails — it
        // just fails after the bounded wait instead of at a random moment. The negative-delta rule is
        // kept for the same reason as before: consuming an earlier scenario's leftover is not a leak.
        var pending = WaitForTrackerBaseline();
        var leaked = pending - trackerBaseline;
        Check(leaked <= 0,
            leaked <= 0
                ? what
                : $"{what} (this scenario leaked {leaked}; pending {pending}: {TaskTracker.DescribePending()})");
        trackerBaseline = pending;
#else
        Skip($"{what} — NEXTTASK_TASK_TRACKING not defined: tracker calls are compiled out here");
#endif
    }

#if NEXTTASK_TASK_TRACKING
    /// <summary>
    /// The tracker count once it has stopped dropping, or the last reading if the wait expires. Bounded so
    /// a genuine leak still reports promptly; <c>HostLoop.Pump</c> so deferred returns (the teardown drain)
    /// also get their chance to run.
    /// </summary>
    static int WaitForTrackerBaseline(int milliseconds = 500)
    {
        var deadline = Environment.TickCount + milliseconds;
        var last = TaskTracker.Snapshot().Count;
        while (Environment.TickCount < deadline)
        {
            HostLoop.Pump(1);
            var now = TaskTracker.Snapshot().Count;
            if (now <= trackerBaseline)
            {
                return now;
            }
            // Still above the baseline: give the producing thread a moment to finish its removal.
            last = now;
            Thread.Sleep(1);
        }
        return last;
    }
#endif


    static NextTask RunUntilComplete(NextTask task, int maxFrames = 100000)
    {
        var spin = 0;
        while (task.Status == NextTaskStatus.Pending)
        {
            if (++spin > maxFrames) throw new TimeoutException("task did not complete within frame budget");
            HostLoop.Pump();
        }
        return task;
    }

    static NextTask<T> RunUntilComplete<T>(NextTask<T> task, int maxFrames = 100000)
    {
        var spin = 0;
        while (task.Status == NextTaskStatus.Pending)
        {
            if (++spin > maxFrames) throw new TimeoutException("task did not complete within frame budget");
            HostLoop.Pump();
        }
        return task;
    }

    // ---- scenarios ----

    static bool yieldLoopRan;
    static async NextTaskVoid YieldLoop(int count)
    {
        for (int i = 0; i < count; i++)
        {
            await NextTask.Yield();
        }
        yieldLoopRan = true;
    }

    static async NextTask<int> DelayTwoFramesAsync()
    {
        await NextTask.Yield();
        await NextTask.DelayFrame(2);
        return 42;
    }

    static async NextTask<bool> CanceledFlow(CancellationToken ct)
    {
        try
        {
            await NextTask.Yield(PlayerLoopTiming.Update, ct);
            await NextTask.DelayFrame(5, PlayerLoopTiming.Update, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    static async NextTask<int> WhenAllTuples()
    {
        var (a, b, c) = await NextTask.WhenAll(
            DelayTwoFramesAsync(),
            DelayTwoFramesAsync(),
            NextTask.FromResult(3));
        return a + b + c;
    }

    static async NextTask<int> WhenAll4()
    {
        var (a, b, c, d) = await NextTask.WhenAll(
            NextTask.FromResult(1),
            NextTask.FromResult(2),
            NextTask.FromResult(3),
            NextTask.FromResult(4));
        return a + b + c + d;
    }

    static async NextTask<int> TypedDelay(int frames)
    {
        await NextTask.DelayFrame(frames);
        return frames;
    }

    static async NextTask<int> WhenAnyTyped()
    {
        var slow = TypedDelay(10);
        var fast = TypedDelay(2);
        var (win, r1, r2) = await NextTask.WhenAny(fast, slow);
        Console.WriteLine($"  whenany<T> winner={win}");
        return win;
    }

    static async NextTask<int> WhenAnyNonGeneric()
    {
        var a = NextTask.DelayFrame(3);
        var b = NextTask.DelayFrame(1);
        var win = await NextTask.WhenAny(a, b);
        return win;
    }

    static async NextTask WhenAllFaultAsync()
    {
        var failed = NextTask.FromException(new ApplicationException("fail"));
        var ok = NextTask.FromResult(1);
        await NextTask.WhenAll(failed, ok);
    }

    static async NextTask<bool> ExceptionFlow()
    {
        try
        {
            await ThrowAsync();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    static async NextTask ThrowAsync()
    {
        await NextTask.Yield();
        throw new InvalidOperationException("boom");
    }

    /// <summary>
    /// Positive control for every "tracker drained" assertion below. Without it those checks are
    /// unfalsifiable: if the tracker never registers anything, "count == 0" passes forever.
    /// </summary>
#if NEXTTASK_TASK_TRACKING
    /// <summary>Entries present when the current scenario started; see MarkTrackerBaseline.</summary>
    static int trackerBaseline;
#endif

    static void RunTrackerSelfCheck()
    {
#if NEXTTASK_TASK_TRACKING
        TaskTracker.Enabled = true;
        TaskTracker.Clear();

        var source = AutoResetNextTaskCompletionSource<int>.Create();
        Check(TaskTracker.Count >= 1, "positive control: creating a source registers a tracker entry");

        var task = new NextTask<int>(source, source.Version);
        source.TrySetResult(1);
        task.GetAwaiter().GetResult();
        Check(TaskTracker.Count == 0, $"positive control: consuming drains its own entry (got {TaskTracker.Count})");
#else
        Skip("tracker positive control — build without NEXTTASK_TASK_TRACKING compiles TrackActiveTask out");
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static NextTask CreateTrackedStackTask() => NextTask.DelayFrame(1);

    /// <summary>
    /// With <see cref="TaskTracker.CaptureStacks"/> on, the recorded stack has to start at the code that
    /// created the task. It used to start with the capture and the library's own rent frames, so the first
    /// lines of every diagnostic entry named the tracker instead of the caller.
    /// </summary>
    static void RunTrackerStackCapture()
    {
#if NEXTTASK_TASK_TRACKING
        TaskTracker.Enabled = true;
        TaskTracker.CaptureStacks = true;
        try
        {
            TaskTracker.Clear();
            var task = CreateTrackedStackTask();
            var entries = TaskTracker.Snapshot();
            Check(entries.Count == 1, $"tracker stacks: one entry is recorded (got {entries.Count})");

            var stack = entries.Count == 0 ? string.Empty : entries[0].StackTrace ?? string.Empty;
            var head = string.Join(" | ", stack.Split('\n'));
            Check(stack.Contains(nameof(CreateTrackedStackTask)),
                "tracker stacks: the capture names the code that created the task");
            Check(!stack.Contains("get_StackTrace") && !stack.Contains("TrackActiveTask"),
                "tracker stacks: the capture and the tracker's own frames are trimmed");
            Check(!stack.Contains(".Rent"), "tracker stacks: the rent frame above the caller is trimmed");
            Console.WriteLine($"       tracker stacks head: {head.Substring(0, Math.Min(300, head.Length))}");

            task.Forget();
            HostLoop.Pump(3);
        }
        finally
        {
            TaskTracker.CaptureStacks = false;
        }
#else
        Skip("tracker stacks — build without NEXTTASK_TASK_TRACKING compiles TrackActiveTask out");
#endif
    }

    internal static int Run()
    {
        // Initialize the real injection path over the stubbed player loop.
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopHelper.Initialize(ref loop);

        RunTrackerSelfCheck();
        RunTrackerStackCapture();

        // 1. 100k Yield awaits: zero GC allocation.
        {
            HostLoop.Pump(); // settle machinery
            YieldLoop(1000);
            HostLoop.Pump(1200);
            Check(yieldLoopRan, "YieldLoop warmup completes");

            yieldLoopRan = false;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long before = GC.GetAllocatedBytesForCurrentThread();
            YieldLoop(100_000);
            HostLoop.Pump(100_500);
            long after = GC.GetAllocatedBytesForCurrentThread();
            Check(yieldLoopRan, "YieldLoop 100k completes");
#if NEXTTASK_TASK_TRACKING
            // With tracking compiled in, every task costs an Entry + WeakReference by design; the
            // zero-allocation promise belongs to the shipping build, which the default pass measures.
            Skip($"100k await Yield() GC alloc == 0 — tracking build allocates by design (measured {after - before})");
#else
            Check(after - before == 0, $"100k await Yield() GC alloc == 0 (measured {after - before})");
#endif
        }

        // 2. NextFrame timing.
        {
            bool done = false;
            var probe = NextTask.NextFrame();
            DelayCheckAsync(() => done = true).Forget();
            Check(!done, "NextFrame not completed synchronously");
            Check(probe.Status == NextTaskStatus.Pending, "NextFrame probe pending before pump");
            HostLoop.Pump(1);
            Check(done, "NextFrame completes on next pump");
        }

        // 2a. DelayFrame(0) is Yield and DelayFrame(1) is NextFrame; the same-frame difference is pinned
        // in the manual-build suite (`src/NextTask.ServerTests`), which can poll twice in one frame.
        {
            var zero = NextTask.DelayFrame(0);
            var one = NextTask.DelayFrame(1);
            var yield = NextTask.Yield().ToNextTask();
            Check(zero.Status == NextTaskStatus.Pending && one.Status == NextTaskStatus.Pending &&
                  yield.Status == NextTaskStatus.Pending, "DelayFrame(0|1) and Yield are pending before a pump");
            HostLoop.Pump(1);
            Check(zero.Status == NextTaskStatus.Succeeded, "DelayFrame(0) completes on the next pump");
            Check(one.Status == NextTaskStatus.Succeeded, "DelayFrame(1) completes on the next pump");
            Check(yield.Status == NextTaskStatus.Succeeded, "Yield completes on the next pump");
        }

        // 3. Delay by time.
        {
            var task = NextTask.Delay(50);
            HostLoop.Pump(2); // ~32ms
            Check(task.Status == NextTaskStatus.Pending, "Delay(50ms) pending at 32ms");
            HostLoop.Pump(2); // ~64ms
            Check(task.Status == NextTaskStatus.Succeeded, "Delay(50ms) completes by 64ms");
            RunUntilComplete(task); // drain
        }

        // 3a. Time waits compare an absolute deadline rather than summing Time.deltaTime. Unity clamps
        // deltaTime to Time.maximumDeltaTime (0.333s) on a hitch, so an accumulated sum under-counts the
        // wall clock by however long the hitch lasted.
        {
            var task = NextTask.Delay(2000, DelayType.Realtime);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending, "Delay(2s) is pending after two 16ms frames");

            HostLoop.PumpHitch(realSeconds: 5f); // 5s wall clock, 0.333s scaled
            Check(task.Status == NextTaskStatus.Succeeded,
                $"a 5s hitch completes Delay(2s) on the realtime clock (got {task.Status})");
            RunUntilComplete(task);
        }

        // 4. Same source double await throws (not dirty value).
        {
            var task = NextTask.DelayFrame(2);
            RunUntilComplete(task);
            task.GetAwaiter().GetResult(); // returns to pool
            bool threw = false;
            try { task.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "second await/GetResult on consumed source throws InvalidOperationException");
        }

        // 5. Exception propagation.
        {
            var task = RunUntilComplete(ExceptionFlow());
            Check(task.GetAwaiter().GetResult(), "async exception propagates to awaiter");
        }

        // 6. Cancellation: throw OCE, tracker drains to zero.
        {
            MarkTrackerBaseline();
            using (var cts = new CancellationTokenSource())
            {
                var flow = CanceledFlow(cts.Token);
                HostLoop.Pump(1);
                cts.Cancel();
                HostLoop.Pump(2);
                var ok = RunUntilComplete(flow).GetAwaiter().GetResult();
                Check(!ok, "cancellation surfaces OperationCanceledException");
                CheckTrackerDrained("tracker pending count == 0 after cancel");
            }
        }

        // 7. WhenAll: heterogeneous + list.
        {
            var r4 = RunUntilComplete(WhenAll4()).GetAwaiter().GetResult();
            Check(r4 == 10, "WhenAll 4-ary tuple result");
            var r3 = RunUntilComplete(WhenAllTuples()).GetAwaiter().GetResult();
            Check(r3 == 87, "WhenAll mixed (async+sync) 3-ary result");
        }

        // 8. WhenAll exception propagation.
        {
            var task = WhenAllFaultAsync();
            RunUntilComplete(task);
            bool threw = false;
            try { task.GetAwaiter().GetResult(); }
            catch (ApplicationException) { threw = true; }
            Check(threw, "WhenAll propagates first exception");
        }

        // 9. WhenAny: typed + non-generic.
        {
            var win = RunUntilComplete(WhenAnyTyped()).GetAwaiter().GetResult();
            Check(win == 0, "WhenAny<T> winner is fast task (index 0)");
            var win2 = RunUntilComplete(WhenAnyNonGeneric()).GetAwaiter().GetResult();
            Check(win2 == 1, "WhenAny non-generic winner is fast task (index 1)");
        }

        // 10. Unobserved exception hub (repeat: pooled source path).
        {
            Exception observed = null;
            bool onMainThread = false;
            NextTaskScheduler.UnobservedTaskException += ex =>
            {
                observed = ex;
                onMainThread = PlayerLoopHelper.IsMainThread;
            };
            CreateUnobservedFaultOnFreshThread();
            for (int attempt = 0; attempt < 10 && observed == null; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                HostLoop.Pump(); // the publish is deferred to the player loop, never run on the finalizer thread
            }
            Check(observed is ApplicationException, "unobserved exception published via finalizer");
            Check(onMainThread, "unobserved exception handler runs on the player-loop thread");
        }

        // 11. Destroy cancellation.
        {
            MarkTrackerBaseline();
            var go = new GameObject();
            var token = go.GetCancellationTokenOnDestroy();
            Check(!token.IsCancellationRequested, "destroy token initially active");
            go.SimulateDestroy();
            Check(token.IsCancellationRequested, "destroy token canceled on destroy");

            var task = NextTask.DelayFrame(10, PlayerLoopTiming.Update, token);
            HostLoop.Pump(3);
            Check(task.Status == NextTaskStatus.Canceled, "task canceled after GameObject destroyed");
            bool threw = false;
            try { RunUntilComplete(task).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { threw = true; }
            Check(threw, "destroyed-cancelled task throws OCE");
            CheckTrackerDrained("tracker pending count == 0 after destroy-cancel");
        }

        // 12. Pooled source: pending -> double-registration guard -> result -> reuse.
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            Check(task.GetAwaiter().IsCompleted == false, "pending source not completed");
            task.GetAwaiter().OnCompleted(() => { }); // register continuation #1
            bool threw = false;
            try { task.GetAwaiter().OnCompleted(() => { }); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "second continuation registration on same source throws");
            source.TrySetResult(7);
            Check(task.GetAwaiter().GetResult() == 7, "pooled source result delivered");

            var auto2 = AutoResetNextTaskCompletionSource<int>.Create();
            Check(ReferenceEquals(source, auto2), "consumed source returned to pool");
            auto2.TrySetResult(2);
            bool dirty = false;
            try { task.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { dirty = true; }
            Check(dirty, "stale pooled await throws (no dirty value)");
        }

        // 13. AsyncOperation awaiter (completed event path), IEnumerator, WaitUntil.
        {
            MarkTrackerBaseline();
            var op = new AsyncOperation();
            var task = AsyncOpFlow(op);
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Pending, "AsyncOperation pending before done");
            op.Complete();
            HostLoop.Pump(1);
            Check(RunUntilComplete(task).GetAwaiter().GetResult(), "AsyncOperation awaits via completed event");

            SetFlag(false);
            var fireAndForget = IEnumeratorTest(SetFlag);
            fireAndForget.Forget();
            HostLoop.Pump(2);
            Check(flagRan, "IEnumerator await runs to completion");

            int counter = 0;
            var until = NextTask.WaitUntil(() => ++counter >= 3);
            HostLoop.Pump(2);
            Check(until.Status == NextTaskStatus.Pending && counter == 2, "WaitUntil keeps polling while false");
            HostLoop.Pump(1);
            Check(until.Status == NextTaskStatus.Succeeded && counter == 3, "WaitUntil completes when predicate true");
            CheckTrackerDrained("tracker drained after WaitUntil");
        }

        // 14. A GetResult() on a still-pending source must be rejected without touching the pool.
        //     The live promise may still be awaited by its real consumer, so resetting or pooling
        //     it here corrupts that consumer's token and double-schedules the loop item.
        {
            MarkTrackerBaseline();
            var task = NextTask.DelayFrame(3);
            bool rejected = false;
            try { task.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "GetResult on a pending task throws InvalidOperationException");
            Check(task.Status == NextTaskStatus.Pending, "pending task is still pending after a rejected GetResult");
            RunUntilComplete(task);
            Check(task.Status == NextTaskStatus.Succeeded, "pending task still completes on the player loop after a rejected GetResult");
            task.GetAwaiter().GetResult(); // consume: a completed-but-unconsumed task stays tracked by design
            CheckTrackerDrained("tracker drained after rejected GetResult + completion");

            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var manual = new NextTask<int>(source, source.Version);
            bool rejected2 = false;
            try { manual.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { rejected2 = true; }
            Check(rejected2, "GetResult on a pending manual source throws InvalidOperationException");
            source.TrySetResult(11);
            Check(manual.GetAwaiter().GetResult() == 11, "manual source survives a rejected early GetResult and still delivers its value");
        }

        // 15. Status must describe "completed but not awaited yet" as completed.
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(5);
            Check(task.Status == NextTaskStatus.Succeeded, "completed-but-unawaited source reports Succeeded");
            Check(task.GetAwaiter().IsCompleted, "completed-but-unawaited awaiter reports IsCompleted");
            Check(task.GetAwaiter().GetResult() == 5, "completed-but-unawaited source still delivers its value");
        }

        // 16. AsNextTask / AsAsyncUnitNextTask fast-path semantics.
        {
            MarkTrackerBaseline();
            var slow = TypedDelay(2);
            var asTask = slow.AsNextTask();
            Check(asTask.Status == NextTaskStatus.Pending, "AsNextTask keeps pending status");
            RunUntilComplete(slow);
            Check(asTask.Status == NextTaskStatus.Succeeded, "AsNextTask reports Succeeded once the source completes");
            asTask.GetAwaiter().GetResult();

            var faulty = NextTask.FromException<int>(new ApplicationException("as-next-task"));
            var wrapped = faulty.AsNextTask();
            Check(wrapped.Status == NextTaskStatus.Faulted, "AsNextTask reports Faulted");
            bool propagated = false;
            try { wrapped.GetAwaiter().GetResult(); }
            catch (ApplicationException) { propagated = true; }
            Check(propagated, "AsNextTask propagates the exception");

            var unitSource = AutoResetNextTaskCompletionSource<int>.Create();
            var unitTask = new NextTask<int>(unitSource, unitSource.Version);
            unitSource.TrySetResult(9);
            var unit = unitTask.AsNextTask().AsAsyncUnitNextTask();
            Check(unit.Status == NextTaskStatus.Succeeded, "AsAsyncUnitNextTask succeeded fast path reports Succeeded");
            unit.GetAwaiter().GetResult();

            var pendingUnitSource = NextTask.DelayFrame(2);
            var pendingUnit = pendingUnitSource.AsAsyncUnitNextTask();
            Check(pendingUnit.Status == NextTaskStatus.Pending, "AsAsyncUnitNextTask keeps pending status");
            RunUntilComplete(pendingUnitSource);
            Check(pendingUnit.Status == NextTaskStatus.Succeeded, "AsAsyncUnitNextTask reports Succeeded once the source completes");
            pendingUnit.GetAwaiter().GetResult();
            CheckTrackerDrained("tracker drained after AsNextTask/AsAsyncUnitNextTask flows");
        }

        // 17. Destroy-cancel boundary: a token handed out before destroy must stay canceled, including
        //     when it is read again after OnDestroy.
        {
            var go = new GameObject();
            var canceller = go.AddComponent<GameObjectDestroyCanceller>();
            var token = canceller.Token;
            Check(!token.IsCancellationRequested, "destroy token active before destroy");
            go.SimulateDestroy();
            Check(token.IsCancellationRequested, "token handed out before destroy stays canceled");
            Check(canceller.Token.IsCancellationRequested, "token read after destroy is still canceled");
        }

        // 18. Pool policy: bounded retention, observable count, clearable.
        {
            var defaultMax = TaskPool.GetMaxPoolSize();
            Check(defaultMax > 0, "pool retention default is bounded");

            TaskPool.SetMaxPoolSize(2);
            int before = TaskPool.PooledCount;
            var sources = new System.Collections.Generic.List<AutoResetNextTaskCompletionSource<int>>();
            for (int i = 0; i < 5; i++)
            {
                var source = AutoResetNextTaskCompletionSource<int>.Create();
                source.TrySetResult(i);
                sources.Add(source);
            }
            foreach (var source in sources)
            {
                var task = new NextTask<int>(source, source.Version);
                task.GetAwaiter().GetResult();
            }
            int grown = TaskPool.PooledCount - before;
            Check(grown <= 2, $"pool retention respects the cap (grew {grown})");
            Check(TaskPool.PoolTypeCount > 0, "pool types register themselves for clearing");

            TaskPool.SetMaxPoolSize(0);
            Check(TaskPool.PooledCount == 0, "lowering pool cap drops already retained instances");

            // Concurrent returns must obey a zero cap as well; this is the memory-ceiling contract,
            // not merely a single-threaded policy check.
            var workers = new Thread[4];
            for (var workerIndex = 0; workerIndex < workers.Length; workerIndex++)
            {
                workers[workerIndex] = new Thread(() =>
                {
                    for (var i = 0; i < 64; i++)
                    {
                        var source = AutoResetNextTaskCompletionSource<int>.Create();
                        source.TrySetResult(i);
                        new NextTask<int>(source, source.Version).GetAwaiter().GetResult();
                    }
                });
                workers[workerIndex].Start();
            }
            foreach (var worker in workers) worker.Join();
            Check(TaskPool.PooledCount == 0, "concurrent returns obey a zero pool cap");

            TaskPool.ClearAll();
            Check(TaskPool.PooledCount == 0, "ClearAll drops retained instances");
            TaskPool.SetMaxPoolSize(defaultMax);
        }

        // Public handle and timing inputs fail explicitly instead of surfacing null/index errors later.
        {
            try { _ = new NextTask(null, 0); Check(false, "null task source is rejected"); }
            catch (ArgumentNullException) { Check(true, "null task source is rejected"); }
            try { _ = new NextTask<int>(null, 0); Check(false, "null typed task source is rejected"); }
            catch (ArgumentNullException) { Check(true, "null typed task source is rejected"); }
        }

        // 18b. FromException(null) has to fail before it rents: the pooled source used to be created and
        //      tracked first, and TrySetException then threw ArgumentNullException, leaking one pool
        //      instance and one tracker entry per call.
        {
            MarkTrackerBaseline();
            var pooledBefore = TaskPool.PooledCount;

            var rejected = 0;
            try { NextTask.FromException(null); }
            catch (ArgumentNullException ex) { if (ex.ParamName == "ex") rejected++; }
            try { NextTask.FromException<int>(null); }
            catch (ArgumentNullException ex) { if (ex.ParamName == "ex") rejected++; }

            Check(rejected == 2, $"FromException(null) is rejected with the parameter named (got {rejected}/2)");
            Check(TaskPool.PooledCount == pooledBefore,
                $"FromException(null) rents nothing (pool {pooledBefore} -> {TaskPool.PooledCount})");
            CheckTrackerDrained("FromException(null) leaves no tracker entry");
        }

        // 19. Manual source completed from another thread: no corruption of a later rent.
        {
            MarkTrackerBaseline();
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            int delivered = 0;
            task.GetAwaiter().SourceOnCompleted(_ => delivered = 1, null);
            Check(delivered == 0, "manual source continuation waits for completion");

            var worker = new Thread(() => source.TrySetResult(42));
            worker.Start();
            worker.Join();
            Check(delivered == 1, "manual source continuation ran after cross-thread completion");
            Check(task.GetAwaiter().GetResult() == 42, "cross-thread completion delivers its value");
            CheckTrackerDrained("tracker drained after cross-thread completion");
        }

        // 20. A late callback that fires after its source was consumed and re-rented must be rejected
        //     by the token guard, never delivered to the new renter.
        {
            MarkTrackerBaseline();
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var oldTask = new NextTask<int>(source, source.Version);
            var oldToken = source.Version;
            int oldSink = 0;
            oldTask.GetAwaiter().SourceOnCompleted(_ => oldSink = 1, null);
            source.TrySetResult(1);
            Check(oldSink == 1, "first continuation delivered once");
            oldTask.GetAwaiter().GetResult(); // consume -> back to pool

            var reused = AutoResetNextTaskCompletionSource<int>.Create();
            Check(ReferenceEquals(source, reused), "the instance was reused from the pool");
            var newTask = new NextTask<int>(reused, reused.Version);
            int newSink = 0;

            // A stale registration carrying the old token must not attach to the new renter.
            bool staleRejected = false;
            try { reused.OnCompleted(_ => oldSink = 2, null, oldToken); }
            catch (InvalidOperationException) { staleRejected = true; }
            Check(staleRejected, "stale-token continuation is rejected on a reused instance");
            Check(oldSink == 1, "the stale callback did not fire against the reused instance");

            newTask.GetAwaiter().SourceOnCompleted(_ => newSink = 1, null);
            reused.TrySetResult(2);
            Check(newSink == 1, "the current renter's continuation still fires");
            Check(newTask.GetAwaiter().GetResult() == 2, "the reused instance delivers the new value only");
            CheckTrackerDrained("tracker drained after reuse cycle");
        }

        // 21. PlayerLoop statistics are opt-in: off by default, and they report real counts when on.
        {
            Check(!PlayerLoopHelper.TrackStatistics, "statistics are off by default");

            var offSnapshot = PlayerLoopHelper.GetStatistics();
            Check(offSnapshot.Length == 4, $"statistics cover all four timings (got {offSnapshot.Length})");

            PlayerLoopHelper.TrackStatistics = true;
            try
            {
                int ran = 0;
                for (int i = 0; i < 5; i++) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => ran++);
                HostLoop.Pump(1);
                Check(ran == 5, "queued continuations still run with statistics on");

                var stats = PlayerLoopHelper.GetStatistics();
                var update = stats[(int)PlayerLoopTiming.Update];
                Check(update.TotalItemsRun >= 5, $"items-run counter advances (got {update.TotalItemsRun})");
                Check(update.TotalRuns >= 1, $"run counter advances (got {update.TotalRuns})");
                Check(update.TotalAdded >= 5, $"added counter advances (got {update.TotalAdded})");
                Check(update.PeakItemsInRun >= 5, $"peak tracks the largest run (got {update.PeakItemsInRun})");
            }
            finally
            {
                PlayerLoopHelper.TrackStatistics = false;
            }
        }

        // 22. IsMainThread answers for the calling thread, not just for "am I the one that called
        //     Initialize": the calling thread's id is cached on first use, so a worker has to get
        //     false and the pumping thread has to keep getting true with its cache warm.
        {
            Check(PlayerLoopHelper.IsMainThread, "pumping thread is the main thread");
            Check(PlayerLoopHelper.IsMainThread, "pumping thread stays the main thread once its id is cached");

            bool workerSaw = true;
            var worker = new System.Threading.Thread(() =>
            {
                workerSaw = PlayerLoopHelper.IsMainThread; // first read: resolves and caches this thread's id
                workerSaw |= PlayerLoopHelper.IsMainThread; // second read: takes the cached path
            });
            worker.Start();
            worker.Join();
            Check(!workerSaw, "a worker thread is not the main thread");
            Check(PlayerLoopHelper.IsMainThread, "the main thread is still the main thread after a worker asked");
        }

        RunForget();
        RunWithCancellation();
        RunTimeout();
        RunTimeoutWithoutException();
        RunWaitHelpers();
        RunInterop();
#if NEXTTASK_TESTING
        RunCoroutineStopRace();
#endif
        RunCancelAfterSlim();
        RunTimeoutController();
        RunSuppressCancellationThrow();
        RunUnityBridges();
        RunRaceRegressions();
        RunUnityAwaiterSemantics();
        RunCombinerSemantics();
        RunCombinerArgumentChecks();
        RunLifecycleRegressions();
        RunPoolReturnRace();
        RunCombineReturnHandoff();
        RunPlayerLoopOwnership();
        RunDeferral();
        RunStatisticsSnapshot();
        RunLoopAbortCleanup();
        RunLoopContracts();
        RunLoserDiagnostics();
        RunUnobservedHandlerFaults();
        RunUnobservedQueueBound();
        RunPooledDelegateOwnership();
        RunThreading();
        RunAsTask();
        RunCompletionSource();
        RunCancellationAlias();
        RunTokenWidth();

        Console.WriteLine(failures == 0 ? "\nALL TESTS PASSED" : $"\n{failures} FAILURES");
        return failures;
    }

    [System.Runtime.CompilerServices.MethodImplAttribute(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void CreateUnobservedFault()
    {
        NextTask.FromException(new ApplicationException("unobserved"));
    }

    // Creating the fault on a throwaway thread: the host JIT can keep objects alive via
    // stale stack slots of long-lived frames, which would defeat the finalizer test.
    static void CreateUnobservedFaultOnFreshThread()
    {
        var t = new Thread(CreateUnobservedFault);
        t.Start();
        t.Join();
    }

    [System.Runtime.CompilerServices.MethodImplAttribute(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void ClobberRegisters()
    {
        for (int i = 0; i < 64; i++) { GC.KeepAlive(new object()); }
    }

    static bool flagRan;
    static void SetFlag() => flagRan = true;
    static void SetFlag(bool _) => flagRan = true;

    static System.Collections.IEnumerator CounterEnumerator(Action done)
    {
        yield return null;
        yield return null;
        done();
    }

    static async NextTask<bool> AsyncOpFlow(AsyncOperation op)
    {
        await op; // struct awaiter, zero-alloc continuation via pooled delegate
        return true;
    }

    static async NextTaskVoid IEnumeratorTest(Action done)
    {
        await CounterEnumerator(done);
    }

    static async NextTaskVoid DelayCheckAsync(Action flag)
    {
        await NextTask.NextFrame();
        flag();
    }
}
