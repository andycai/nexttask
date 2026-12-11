// Thread dispatch: SwitchToMainThread / SwitchToThreadPool / RunOnThreadPool / Task.AsNextTask.
// These are the only places where work leaves the main thread, so each case pins both the thread it
// resumed on and that the pooled sources drain.
#pragma warning disable CS1591

using System;
using System.Threading;
using System.Threading.Tasks;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    static int switchStartThread = -1;
    static int switchEndThread = -1;
    static int poolHopThread = -1;
    static int mainHopThread = -1;
    static int runOnPoolThread = -1;
    static int asyncTaskThread = -1;
    static int asyncTaskValue;
    static Exception switchCancelError;
    static int switchCancelThread = -1;

    static async NextTaskVoid SwitchFromWorkerAsync()
    {
        switchStartThread = Environment.CurrentManagedThreadId;
        await NextTask.SwitchToMainThread();
        switchEndThread = Environment.CurrentManagedThreadId;
    }

    static async NextTaskVoid PoolRoundTripAsync()
    {
        await NextTask.SwitchToThreadPool();
        poolHopThread = Environment.CurrentManagedThreadId;
        await NextTask.SwitchToMainThread();
        mainHopThread = Environment.CurrentManagedThreadId;
    }

    static async NextTaskVoid SwitchWithCancelledTokenAsync(CancellationToken ct)
    {
        try { await NextTask.SwitchToMainThread(PlayerLoopTiming.Update, ct); }
        catch (Exception ex)
        {
            switchCancelError = ex;
            switchCancelThread = Environment.CurrentManagedThreadId;
        }
    }

    static async NextTaskVoid AwaitTaskOnPoolAsync(Task<int> task)
    {
        // continueOnMainThread: false keeps this continuation on the completing (pool) thread.
        asyncTaskValue = await task.AsNextTask(continueOnMainThread: false);
        asyncTaskThread = Environment.CurrentManagedThreadId;
    }

    static bool WaitUntil(Func<bool> condition, int milliseconds = 2000)
    {
        var deadline = Environment.TickCount + milliseconds;
        while (Environment.TickCount < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(1);
        }
        return condition();
    }

    static bool PumpUntil(Func<bool> condition, int milliseconds = 2000)
    {
        var deadline = Environment.TickCount + milliseconds;
        while (Environment.TickCount < deadline)
        {
            if (condition()) return true;
            HostLoop.Pump(1);
            Thread.Sleep(1);
        }
        return condition();
    }

    static int RunThreading()
    {
        var mainThread = Environment.CurrentManagedThreadId;

        // T1. SwitchToMainThread from a worker; the awaitable never completes at await time, which is what
        //     makes the "posts unconditionally" guarantee structural instead of a race with the loop.
        {
            MarkTrackerBaseline();
            Check(!NextTask.SwitchToMainThread().GetAwaiter().IsCompleted,
                "threading: the main-thread switch is never completed at await time");
            switchStartThread = switchEndThread = -1;
            var worker = new Thread(() => SwitchFromWorkerAsync().Forget());
            worker.Start();
            worker.Join();
            Check(switchStartThread > 0 && switchStartThread != mainThread,
                $"threading: the async method starts on the worker (got {switchStartThread}, main {mainThread})");
            HostLoop.Pump(2);
            Check(switchEndThread == mainThread,
                $"threading: SwitchToMainThread resumes on the main thread (got {switchEndThread})");
            CheckTrackerDrained("threading: the switch source drains");
        }

        // T2. SwitchToThreadPool then back to main.
        {
            MarkTrackerBaseline();
            poolHopThread = mainHopThread = -1;
            PoolRoundTripAsync().Forget();
            Check(WaitUntil(() => poolHopThread > 0), "threading: the pool hop runs");
            Check(poolHopThread != mainThread,
                $"threading: SwitchToThreadPool resumes off the main thread (got {poolHopThread})");
            Check(PumpUntil(() => mainHopThread >= 0), "threading: the return hop runs");
            Check(mainHopThread == mainThread,
                $"threading: the return hop resumes on the main thread (got {mainHopThread})");
            CheckTrackerDrained("threading: the round trip drains");
        }

        // T3. RunOnThreadPool: runs off the main thread, delivers the value and faults.
        {
            MarkTrackerBaseline();
            runOnPoolThread = -1;
            var task = NextTask.RunOnThreadPool(() =>
            {
                runOnPoolThread = Environment.CurrentManagedThreadId;
                return 42;
            });
            Check(WaitUntil(() => task.Status != NextTaskStatus.Pending), "threading: RunOnThreadPool settles");
            Check(runOnPoolThread != mainThread, $"threading: RunOnThreadPool runs off the main thread (got {runOnPoolThread})");
            Check(task.GetAwaiter().GetResult() == 42, "threading: RunOnThreadPool delivers its value");

            var faulted = NextTask.RunOnThreadPool<int>(() => throw new ApplicationException("pool boom"));
            Check(WaitUntil(() => faulted.Status != NextTaskStatus.Pending), "threading: a faulted pool action settles");
            Exception fault = null;
            try { faulted.GetAwaiter().GetResult(); } catch (Exception ex) { fault = ex; }
            Check(fault is ApplicationException && fault.Message == "pool boom",
                $"threading: a pool fault propagates unchanged (got {fault?.GetType().Name})");
            CheckTrackerDrained("threading: RunOnThreadPool sources drain");
        }

        // T4. A token cancelled before the pool item starts skips the action.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var ran = false;
            var task = NextTask.RunOnThreadPool(() => ran = true, cts.Token);
            Check(WaitUntil(() => task.Status != NextTaskStatus.Pending), "threading: a pre-cancelled pool action settles");
            Check(task.Status == NextTaskStatus.Canceled, $"threading: a pre-cancelled pool action is Canceled (got {task.Status})");
            Check(!ran, "threading: a pre-cancelled pool action does not run");
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            CheckTrackerDrained("threading: the cancelled pool action drains");
        }

        // T5. SwitchToMainThread with a cancelled token: the continuation is still posted, then GetResult
        //     throws on the main thread at the tick (the same "no synchronous short-circuit" rule).
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            switchCancelError = null;
            switchCancelThread = -1;
            SwitchWithCancelledTokenAsync(cts.Token).Forget();
            HostLoop.Pump(1);
            Check(switchCancelError is OperationCanceledException,
                $"threading: a pre-cancelled switch throws OCE on the tick (got {switchCancelError?.GetType().Name ?? "none"})");
            Check(switchCancelThread == mainThread,
                $"threading: the cancellation surfaces on the main thread (got {switchCancelThread})");
            CheckTrackerDrained("threading: the cancelled switch leaves no source");
        }

        // T6. Task<T>.AsNextTask: main-thread continuation by default, value preserved.
        {
            MarkTrackerBaseline();
            var task = Task.Run(() => 7);
            var next = task.AsNextTask();
            Check(WaitUntil(() => task.IsCompleted), "threading: the BCL task completes");
            Check(next.Status == NextTaskStatus.Pending, "threading: AsNextTask waits for the main-thread tick");
            Check(PumpUntil(() => next.Status != NextTaskStatus.Pending), "threading: AsNextTask completes");
            Check(next.Status == NextTaskStatus.Succeeded, $"threading: AsNextTask completes on the main-thread tick (got {next.Status})");
            Check(next.GetAwaiter().GetResult() == 7, "threading: AsNextTask preserves the value");
            CheckTrackerDrained("threading: the Task bridge drains");
        }

        // T7. continueOnMainThread: false resumes on the completing (pool) thread.
        {
            MarkTrackerBaseline();
            asyncTaskThread = -1;
            asyncTaskValue = -1;
            // A pending task so the continuation is subscribed before completion; otherwise a finished Task
            // invokes the bridge inline on the caller (the main thread), which is correct awaiter semantics.
            var tcs = new TaskCompletionSource<int>();
            AwaitTaskOnPoolAsync(tcs.Task).Forget();
            Task.Run(() => tcs.SetResult(11));
            Check(WaitUntil(() => asyncTaskThread > 0), "threading: the pool continuation runs");
            Check(asyncTaskThread != mainThread,
                $"threading: continueOnMainThread:false stays off the main thread (got {asyncTaskThread})");
            Check(asyncTaskValue == 11, $"threading: the bridged value survives (got {asyncTaskValue})");
            HostLoop.Pump(1);
            CheckTrackerDrained("threading: the off-main-thread bridge drains");
        }

        // T8. Faulted and cancelled BCL tasks keep their outcome.
        {
            MarkTrackerBaseline();
            var faulted = Task.FromException<int>(new ApplicationException("task boom")).AsNextTask();
            Check(PumpUntil(() => faulted.Status != NextTaskStatus.Pending), "threading: the faulted bridge completes");
            Check(faulted.Status == NextTaskStatus.Faulted, $"threading: a faulted Task bridges as Faulted (got {faulted.Status})");
            Exception fault = null;
            try { faulted.GetAwaiter().GetResult(); } catch (Exception ex) { fault = ex; }
            Check(fault is ApplicationException && fault.Message == "task boom",
                $"threading: the Task exception propagates unchanged (got {fault?.GetType().Name})");

            using var cancellation = new CancellationTokenSource();
            var tcs = new TaskCompletionSource<int>();
            tcs.TrySetCanceled(cancellation.Token);
            var canceled = tcs.Task.AsNextTask();
            Check(PumpUntil(() => canceled.Status != NextTaskStatus.Pending), "threading: the cancelled bridge completes");
            Check(canceled.Status == NextTaskStatus.Canceled, $"threading: a cancelled Task bridges as Canceled (got {canceled.Status})");
            try { canceled.GetAwaiter().GetResult(); }
            catch (OperationCanceledException ex)
            {
                Check(ex.CancellationToken == cancellation.Token,
                    "threading: cancelled Task preserves its cancellation token");
            }
            CheckTrackerDrained("threading: faulted/cancelled bridges drain");

            // The void bridge runs over a plain Task; this is the only path that reaches TaskBridge<AsyncUnit>.
            var voidBridge = Task.Delay(1).AsNextTask();
            Check(PumpUntil(() => voidBridge.Status != NextTaskStatus.Pending), "threading: a plain Task bridges without a result");
            Check(voidBridge.Status == NextTaskStatus.Succeeded, $"threading: a plain Task bridges as Succeeded (got {voidBridge.Status})");
            voidBridge.GetAwaiter().GetResult();
            CheckTrackerDrained("threading: the void bridge drains");
        }

        return failures;
    }

    static int RunAsTask()
    {
        // T20. A completed task is consumed at the call and maps onto an already-completed Task.
        {
            var voidTask = NextTask.CompletedTask.AsTask();
            Check(voidTask.IsCompletedSuccessfully, "AsTask: a default task maps to a completed Task");

            var completed = NextTask.FromResult(42).AsTask();
            Check(completed.IsCompletedSuccessfully, "AsTask: a completed task maps to a completed Task");
            Check(completed.Result == 42, $"AsTask: the value survives (got {completed.Result})");
        }

        // T21. A pending task completes when the loop does; the awaited result is available.
        {
            var pending = NextTask.DelayFrame(3).AsTask();
            Check(!pending.IsCompleted, "AsTask: a pending task is not completed at conversion time");
            HostLoop.Pump(4);
            Check(pending.Status == System.Threading.Tasks.TaskStatus.RanToCompletion,
                $"AsTask: the player loop completes the Task (got {pending.Status})");
        }
        {
            var pending = AsTaskValueFlow().AsTask();
            HostLoop.Pump(4);
            Check(pending.Result == 7, $"AsTask: the generic value survives (got {pending.Result})");
        }

        // T22. Faults and cancellation keep their identity: no AggregateException wrapper, and a
        //      canceled task is Canceled rather than Faulted.
        {
            var faultedNow = NextTask.FromException<int>(new ApplicationException("now"))
                .AsTask();
            Check(faultedNow.IsFaulted, "AsTask: an already-faulted task is Faulted");
            Check(faultedNow.Exception?.InnerException is ApplicationException,
                $"AsTask: the fault is unwrapped (got {faultedNow.Exception?.InnerException?.GetType().Name})");

            var faultedLater = AsTaskFaultFlow().AsTask();
            HostLoop.Pump(4);
            Check(faultedLater.IsFaulted, "AsTask: a task that faults later becomes Faulted");
            Check(faultedLater.Exception?.InnerException is ApplicationException,
                $"AsTask: the later fault is unwrapped (got {faultedLater.Exception?.InnerException?.GetType().Name})");

            using var cts = new CancellationTokenSource();
            var canceled = AsTaskCancelFlow(cts.Token).AsTask();
            cts.Cancel();
            HostLoop.Pump(3);
            Check(canceled.IsCanceled, $"AsTask: cancellation becomes TaskStatus.Canceled (got {canceled.Status})");
        }

        // T23. The conversion is a consumption, not a second subscription: the tracker drains.
        {
            var pending = NextTask.DelayFrame(2).AsTask();
            HostLoop.Pump(3);
            CheckTrackerDrained("AsTask: the source is consumed by the conversion");

            var completed = NextTask.FromResult(1).AsTask();
            completed.Wait();
            CheckTrackerDrained("AsTask: a completed source is consumed at the call");
        }

        return failures;
    }

    static async NextTask<int> AsTaskValueFlow()
    {
        await NextTask.DelayFrame(2);
        return 7;
    }

    static async NextTask<int> AsTaskFaultFlow()
    {
        await NextTask.DelayFrame(2);
        throw new ApplicationException("later");
    }

    static async NextTask<int> AsTaskCancelFlow(CancellationToken cancellationToken)
    {
        await NextTask.DelayFrame(10, PlayerLoopTiming.Update, cancellationToken);
        return 1;
    }
}
