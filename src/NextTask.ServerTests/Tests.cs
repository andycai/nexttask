#pragma warning disable CS1591

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Next.Tasks;

static class Tests
{
    static int failures;
    static int checks;
    static readonly List<string> failures_ = new List<string>();

    static void Check(bool condition, string name, string detail = "")
    {
        checks++;
        var line = name + (detail.Length == 0 ? "" : " :: " + detail);
        if (condition)
        {
            Console.WriteLine("PASS  " + line);
            return;
        }
        failures++;
        failures_.Add(line);
        Console.WriteLine("FAIL  " + line);
    }

    static void Pass(string name, string detail = "")
    {
        checks++;
        Console.WriteLine("PASS  " + name + (detail.Length == 0 ? "" : " :: " + detail));
    }

    static void Skip(string name) => Console.WriteLine("SKIP  " + name);

    // ---- deterministic clock ----------------------------------------------------------------
    // A provider clock makes deadline tests independent of wall time and proves the seam works:
    // nothing below sleeps to wait for a delay.
    static double now;

    static void UseManualClock()
    {
        now = 0;
        NextTaskClock.Provider = _ => now;
    }

    static void Advance(double seconds) => now += seconds;

    static void Pump(int frames = 1)
    {
        for (var i = 0; i < frames; i++) PlayerLoopHelper.Pump();
    }

    // ---- scenarios --------------------------------------------------------------------------

    static bool yieldRan;
    static async NextTaskVoid YieldOnce() { await NextTask.Yield(); yieldRan = true; }

    static bool nextFrameRan;
    static async NextTaskVoid NextFrameOnce() { await NextTask.NextFrame(); nextFrameRan = true; }

    static async NextTaskVoid YieldLoop(int count)
    {
        for (var i = 0; i < count; i++) await NextTask.Yield();
    }

    static async NextTaskVoid Handler(int delayMs)
    {
        await NextTask.Delay(delayMs);
        Interlocked.Increment(ref handlersDone);
    }

    static int handlersDone;

    static async NextTaskVoid Faulting()
    {
        await NextTask.Yield();
        throw new InvalidOperationException("fire-and-forget failure");
    }

    static int RunInitializationChecks()
    {
        // Task creation before the manual init must fail with an actionable message, not hang.
        var threw = false;
        var message = "";
        try
        {
            NextTask.Delay(1);
        }
        catch (InvalidOperationException ex)
        {
            threw = true;
            message = ex.Message;
        }
        Check(threw, "creating a task before InitializeManual throws");
        Check(message.Contains("InitializeManual"), "the message names InitializeManual", message);

        Check(!PlayerLoopHelper.IsInstalled, "IsInstalled is false before init");
        PlayerLoopHelper.InitializeManual();
        PlayerLoopHelper.InitializeManual(); // idempotent
        Check(PlayerLoopHelper.IsInstalled, "IsInstalled is true after init");
        Check(PlayerLoopHelper.IsMainThread, "the initializing thread is the world thread");
        Check(PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming.Update), "every timing has a runner");
        Check(PlayerLoopHelper.EnsureInstalled() == false, "EnsureInstalled does not re-install a healthy manual loop");
        Check(PlayerLoopHelper.LastUnrepairableHeader == null, "manual build never reports a missing header");
        return 0;
    }

    static void RunFrameChecks()
    {
        // Yield resumes on the next pump, in the same frame number.
        yieldRan = false;
        var _ = YieldOnce();
        Check(!yieldRan, "Yield does not resume synchronously");
        Pump();
        Check(yieldRan, "Yield resumes on the next pump");

        // NextFrame and Delay(0) never complete in the creating frame: the first pump of their frame
        // skips them, the next frame completes them. That is Unity's shape, reproduced.
        nextFrameRan = false;
        var __ = NextFrameOnce();
        Pump();
        Check(!nextFrameRan, "NextFrame does not complete in the creating frame");
        Pump();
        Check(nextFrameRan, "NextFrame completes on the following pump");

        var delay0 = NextTask.Delay(TimeSpan.Zero, DelayType.Realtime);
        Pump();
        Check(delay0.Status == NextTaskStatus.Pending, "Delay(0) does not complete in the creating frame");
        Pump();
        Check(delay0.Status == NextTaskStatus.Succeeded, "Delay(0) completes on the following pump");

        // DelayFrame(0) is Yield and DelayFrame(1) is NextFrame. The difference is only visible inside
        // the creating frame: a single-timing pump polls again without advancing the frame, and only
        // the zero-count form may complete there. Pinned before the three share an implementation.
        Pump(); // start on a fresh frame
        var df0 = NextTask.DelayFrame(0);
        var df1 = NextTask.DelayFrame(1);
        PlayerLoopHelper.Pump(PlayerLoopTiming.Update);
        Check(df0.Status == NextTaskStatus.Succeeded, "DelayFrame(0) completes on a same-frame poll");
        Check(df1.Status == NextTaskStatus.Pending, "DelayFrame(1) skips the creating frame");
        // A full Pump() advances the frame after it has run the timings, so the pump right after a
        // same-frame poll is still the creating frame and skips the item again.
        Pump();
        Check(df1.Status == NextTaskStatus.Pending, "DelayFrame(1) is still in the creating frame");
        Pump();
        Check(df1.Status == NextTaskStatus.Succeeded, "DelayFrame(1) completes on the frame after creation");

        // DelayFrame(n) takes n frames after the creating frame.
        var df2 = NextTask.DelayFrame(2);
        Pump();
        Check(df2.Status == NextTaskStatus.Pending, "DelayFrame(2) pending after 1 pump");
        Pump();
        Check(df2.Status == NextTaskStatus.Pending, "DelayFrame(2) pending after 2 pumps");
        Pump();
        Check(df2.Status == NextTaskStatus.Succeeded, "DelayFrame(2) completes after 3 pumps");

        // A single-timing pump must not run another timing's queue, and must not advance the frame.
        Pump(); // move to a fresh frame
        var fixedFrame = NextTask.NextFrame(PlayerLoopTiming.FixedUpdate);
        Pump(1);
        // (the full pump above has already run; create after it so this reads cleanly)
        fixedFrame = NextTask.NextFrame(PlayerLoopTiming.FixedUpdate);
        PlayerLoopHelper.Pump(PlayerLoopTiming.Update);
        PlayerLoopHelper.Pump(PlayerLoopTiming.Update);
        Check(fixedFrame.Status == NextTaskStatus.Pending, "Update-only pumps do not run a FixedUpdate wait");
        Pump();
        Check(fixedFrame.Status == NextTaskStatus.Pending, "the creating frame is skipped");
        Pump();
        Check(fixedFrame.Status == NextTaskStatus.Succeeded, "a full pump reaches the FixedUpdate runner");
    }

    static void RunTimeChecks()
    {
        UseManualClock();

        var delay = NextTask.Delay(TimeSpan.FromMilliseconds(100), DelayType.Realtime);
        Pump();
        Check(delay.Status == NextTaskStatus.Pending, "Delay(100ms) pending at t=0");
        Advance(0.05);
        Pump();
        Check(delay.Status == NextTaskStatus.Pending, "Delay(100ms) pending at t=50ms");
        Advance(0.06);
        Pump();
        Check(delay.Status == NextTaskStatus.Succeeded, "Delay(100ms) completes at t=110ms (no wall-clock sleeping)");

        // Wall clock: a 10 s delay is untouched by 1 s of fake time.
        var longDelay = NextTask.Delay(TimeSpan.FromSeconds(10), DelayType.Realtime);
        Advance(1);
        Pump(2);
        Check(longDelay.Status == NextTaskStatus.Pending, "a 10 s delay survives 1 s of budget");

        // Cancellation is polled once per tick and wins over a still-pending deadline.
        using var cts = new CancellationTokenSource();
        var cancelable = NextTask.Delay(TimeSpan.FromSeconds(10), DelayType.Realtime,
            PlayerLoopTiming.Update, cts.Token);
        Pump();
        cts.Cancel();
        Pump();
        Check(cancelable.Status == NextTaskStatus.Canceled, "a canceled token completes the next tick");
        var oce = false;
        try { cancelable.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { oce = true; }
        Check(oce, "the canceled task throws OperationCanceledException");

        // Pre-canceled: no synchronous short-circuit, canceled on the first tick.
        using var pre = new CancellationTokenSource();
        pre.Cancel();
        var preCanceled = NextTask.Delay(TimeSpan.FromSeconds(1), DelayType.Realtime,
            PlayerLoopTiming.Update, pre.Token);
        Check(preCanceled.Status == NextTaskStatus.Pending, "a pre-canceled token does not short-circuit");
        Pump(2);
        Check(preCanceled.Status == NextTaskStatus.Canceled, "a pre-canceled token cancels on the first ticks");

        // Timeout: the wrapper faults, the inner wait is abandoned.
        var never = new NextTaskCompletionSource<int>();
        var timed = never.Task.Timeout(TimeSpan.FromMilliseconds(100));
        Pump();
        Advance(0.2);
        Pump();
        Check(timed.Status == NextTaskStatus.Faulted, "Timeout faults past its deadline");
        var timeoutType = false;
        try { timed.GetAwaiter().GetResult(); } catch (TimeoutException) { timeoutType = true; }
        Check(timeoutType, "Timeout throws TimeoutException");

        // Result-first ordering: a finished inner wins over a fired deadline.
        var ready = new NextTaskCompletionSource<int>();
        ready.TrySetResult(7);
        var raced = ready.Task.Timeout(TimeSpan.FromMilliseconds(1));
        Advance(5);
        Pump();
        Check(raced.Status == NextTaskStatus.Succeeded, "a completed inner beats an expired deadline");

        NextTaskClock.Provider = null; // restore the platform clock
    }

    static void RunCombineChecks()
    {
        var a = NextTask.DelayFrame(1);
        var b = NextTask.DelayFrame(2);
        var all = NextTask.WhenAll(a, b);
        Pump(4);
        Check(all.Status == NextTaskStatus.Succeeded, "WhenAll(void) completes when both children do");

        var typed = NextTask.WhenAll(
            NextTask.FromResult(1), NextTask.FromResult(2), NextTask.FromResult(3));
        Pump();
        var (x, y, z) = typed.GetAwaiter().GetResult();
        Check(x == 1 && y == 2 && z == 3, "WhenAll(3-ary) delivers every result");

        var array = NextTask.WhenAll(new[] { NextTask.DelayFrame(1), NextTask.DelayFrame(2) });
        Pump(4);
        Check(array.Status == NextTaskStatus.Succeeded, "WhenAll(array) completes");

        var slow = NextTask.DelayFrame(5);
        var quick = NextTask.DelayFrame(1);
        var any = NextTask.WhenAny(slow, quick);
        Pump(3);
        Check(any.Status == NextTaskStatus.Succeeded, "WhenAny completes when one child does");
        Check(any.GetAwaiter().GetResult() == 1, "WhenAny reports the winning index");

        // A faulted child surfaces through WhenAll. The aggregate is consumed here on purpose: an
        // aggregate nobody awaits is an unobserved fault, and this suite runs GC later.
        var faulted = NextTask.FromException(new InvalidOperationException("child"));
        var failing = NextTask.WhenAll(faulted, NextTask.FromResult(1));
        Pump();
        Check(failing.Status == NextTaskStatus.Faulted, "WhenAll faults when a child faults");
        var childFault = false;
        try { failing.GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { childFault = true; }
        Check(childFault, "WhenAll rethrows the child's exception");
    }

    static void RunHandleChecks()
    {
        // Consuming twice must throw, never deliver a stale value.
        var source = AutoResetNextTaskCompletionSource<int>.Create();
        var task = new NextTask<int>(source, source.Version);
        source.TrySetResult(42);
        Check(task.GetAwaiter().GetResult() == 42, "the first consume delivers the result");

        var threw = false;
        try { task.GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { threw = true; }
        Check(threw, "a consumed handle throws on the second consume (no generation aliasing)");

        // NextTaskCompletionSource is the multi-consumer shape: status stays readable, awaits repeat.
        var multi = new NextTaskCompletionSource<int>();
        multi.TrySetResult(9);
        Check(multi.Task.GetAwaiter().GetResult() == 9, "NextTaskCompletionSource stays awaitable");
        Check(multi.Task.GetAwaiter().GetResult() == 9, "NextTaskCompletionSource can be awaited twice");
        Check(multi.Status == NextTaskStatus.Succeeded, "NextTaskCompletionSource keeps its status");

        // Task interop: a BCL task's continuation comes back to the world thread by default.
        var worldThread = Thread.CurrentThread.ManagedThreadId;
        var resumedOn = 0;
        using var done = new ManualResetEventSlim();
        var bridged = Task.Run(() => 5).AsNextTask();
        bridged.GetAwaiter().UnsafeOnCompleted(() =>
        {
            resumedOn = Thread.CurrentThread.ManagedThreadId;
            done.Set();
        });
        for (var i = 0; i < 500 && !done.IsSet; i++)
        {
            Pump();
            Thread.Sleep(1);
        }
        Check(done.IsSet, "Task.AsNextTask resumes within the pump budget");
        Check(resumedOn == worldThread, "Task.AsNextTask resumes on the world thread",
            "world=" + worldThread + " resumed=" + resumedOn);

        // A worker thread can post a continuation into the world loop.
        var postedOn = 0;
        using var posted = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () =>
            {
                postedOn = Thread.CurrentThread.ManagedThreadId;
                posted.Set();
            });
        });
        worker.IsBackground = true;
        worker.Start();
        for (var i = 0; i < 500 && !posted.IsSet; i++)
        {
            Pump();
            Thread.Sleep(1);
        }
        Check(postedOn == worldThread, "AddContinuation from a worker runs on the world thread",
            "world=" + worldThread + " ran=" + postedOn);
    }

    static void RunUnobservedChecks()
    {
        var seen = new List<Exception>();
        Action<Exception> handler = ex => seen.Add(ex);
        NextTaskScheduler.UnobservedTaskException += handler;
        try
        {
            // A fire-and-forget async method that throws: the exception has no caller, so it goes
            // through the publish queue and must reach the handler on a pump (not on the finalizer).
            var _ = Faulting();
            Pump(4);
            Check(seen.Count >= 1, "an unobserved async fault reaches UnobservedTaskException",
                "seen=" + seen.Count);
            Check(NextTaskScheduler.PendingUnobservedCount == 0,
                "the publish queue drains on the pump",
                "pending=" + NextTaskScheduler.PendingUnobservedCount);
        }
        finally
        {
            NextTaskScheduler.UnobservedTaskException -= handler;
        }

        // A null handler falls back to NextTaskLog.Sink; the server default writes to stderr.
        var sunk = new List<Exception>();
        NextTaskLog.Sink = ex => sunk.Add(ex);
        try
        {
            NextTaskScheduler.PublishUnobservedForTest(new InvalidOperationException("sink"));
            Pump(2);
            Check(sunk.Count == 1, "NextTaskLog.Sink receives the fallback publish", "sunk=" + sunk.Count);
        }
        finally
        {
            NextTaskLog.Sink = null;
        }
    }

    static void RunTrackerChecks()
    {
#if NEXTTASK_TASK_TRACKING
        TaskTracker.Enabled = true;
        TaskTracker.Clear();

        var source = AutoResetNextTaskCompletionSource<int>.Create();
        Check(TaskTracker.Count == 1, "tracking build: creating a source registers one entry",
            "count=" + TaskTracker.Count);

        var task = new NextTask<int>(source, source.Version);
        source.TrySetResult(1);
        Check(task.GetAwaiter().GetResult() == 1, "tracking build: the tracked task still delivers");
        Check(TaskTracker.Count == 0, "tracking build: consuming drains its entry", "count=" + TaskTracker.Count);

        var pending = NextTask.DelayFrame(1);
        Check(TaskTracker.Count == 1, "tracking build: a parked loop promise is tracked", "count=" + TaskTracker.Count);
        Pump(3);
        pending.GetAwaiter().GetResult();
        Check(TaskTracker.Count == 0, "tracking build: the pump drains the parked entry", "count=" + TaskTracker.Count);
#else
        Skip("tracker assertions — NEXTTASK_TASK_TRACKING not defined: tracking calls are compiled out");
#endif
    }

    static void RunAllocationChecks()
    {
#if NEXTTASK_TASK_TRACKING
        Skip("100k await Yield() == 0 B — tracking build allocates by design");
#else
        // Warm the exact shape that is measured, not a smaller one: the first pass of a larger count
        // can still grow the runner's pending array, which is a one-time cost and not per-await.
        Pump();
        var warm = YieldLoop(100_000);
        Pump(100_500);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        Pump(4); // drain anything a finalizer published before the window opens
        var before = GC.GetAllocatedBytesForCurrentThread();
        var measured = YieldLoop(100_000);
        Pump(100_500);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, "100k await Yield() allocates 0 B on the manual pump", "measured " + allocated);
#endif

        // Pool cap is enforced in the manual build too.
        var previous = TaskPool.GetMaxPoolSize();
        try
        {
            TaskPool.SetMaxPoolSize(0);
            Check(TaskPool.PooledCount == 0, "SetMaxPoolSize(0) empties every pool");
        }
        finally
        {
            TaskPool.SetMaxPoolSize(previous);
        }
    }

    static void RunLoadChecks()
    {
        // A burst of concurrent waits must all complete, and the loop must not lose one.
        handlersDone = 0;
        const int count = 20_000;
        for (var i = 0; i < count; i++) Handler(0);
        Pump(4);
        Check(handlersDone == count, "20k concurrent handlers complete", "done=" + handlersDone);
        Check(PlayerLoopHelper.GetStatistics().Length == 4, "statistics cover all four timings");
    }

    internal static int Run()
    {
        Console.WriteLine("== NextTask manual build (server) regression ==");
        RunInitializationChecks();
        RunFrameChecks();
        RunTimeChecks();
        RunCombineChecks();
        RunHandleChecks();
        RunUnobservedChecks();
        RunTrackerChecks();
        RunAllocationChecks();
        RunLoadChecks();

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "ALL SERVER TESTS PASSED (" + checks + " checks)"
            : failures + " FAILED of " + checks + " checks");
        foreach (var f in failures_) Console.WriteLine("  - " + f);
        return failures == 0 ? 0 : 1;
    }
}
