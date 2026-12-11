// Phase D behavior: fire-and-forget, external cancellation, timeout, cancellation-as-data,
// and the Unity cancellation bridges. Split out of Tests.cs so each phase-D slice stays readable.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    static async NextTask FaultsAfterOneFrame()
    {
        await NextTask.NextFrame();
        throw new InvalidOperationException("forgotten fault");
    }

    static async NextTask<int> ReturnsAfterFrames(int frames, int value)
    {
        for (int i = 0; i < frames; i++) await NextTask.NextFrame();
        return value;
    }

    static async NextTask NeverCompletes(CancellationToken cancellationToken)
    {
        while (true) await NextTask.Yield(PlayerLoopTiming.Update, cancellationToken);
    }

    // Runs a body with the unobserved-exception handler attached, handing the collected list to the
    // body so assertions see the live list (not the previous run's one).
    static void WithUnobservedHandler(Action<System.Collections.Generic.List<Exception>> body)
    {
        var seen = new System.Collections.Generic.List<Exception>();
        Action<Exception> handler = ex => seen.Add(ex);
        NextTaskScheduler.UnobservedTaskException += handler;
        try
        {
            body(seen);
        }
        finally
        {
            NextTaskScheduler.UnobservedTaskException -= handler;
        }
    }

    static int RunForget()
    {
        // 22. Forget() takes over a still-pending task: it stays pending until the task finishes, then
        // the fault is routed to UnobservedTaskException on the player loop instead of at GC time.
        WithUnobservedHandler(seen =>
        {
            var task = FaultsAfterOneFrame();
            task.Forget();
            Check(task.Status == NextTaskStatus.Pending, "forget does not consume a still-pending task synchronously");
            Check(seen.Count == 0, $"forget reports nothing before the task finishes (got {seen.Count})");

            HostLoop.Pump(8); // 1 frame to fault, 1 more to publish the queued exception
            Check(seen.Count == 1 && seen[0] is InvalidOperationException,
                $"forget publishes the fault on the player loop (got {seen.Count})");
            Check(NextTaskScheduler.PendingUnobservedCount == 0,
                "forget leaves no exception stuck in the publish queue");
        });

        // 23. Forget() on a task that already completed successfully consumes it without reporting.
        WithUnobservedHandler(seen =>
        {
            NextTask.FromResult(42).Forget();
            var src = AutoResetNextTaskCompletionSource<int>.Create();
            var pending = new NextTask<int>(src, src.Version);
            pending.Forget();
            src.TrySetResult(7);
            HostLoop.Pump(2);

            Check(seen.Count == 0, $"forget reports nothing for a successful task (got {seen.Count})");

            // the source was really consumed: a second Forget is a use-after-consume, like double await
            bool threw = false;
            try { pending.Forget(); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "forget after consumption is rejected like a double await");
        });

        // 24. Forget() on an already-canceled task stays quiet: OperationCanceledException is filtered
        // unless NextTaskScheduler.PropagateOperationCanceledException is turned on.
        WithUnobservedHandler(seen =>
        {
            var canceled = NextTask.FromCanceled(new CancellationToken(canceled: true));
            canceled.Forget();
            HostLoop.Pump(2);
            Check(seen.Count == 0, $"forget filters OperationCanceledException by default (got {seen.Count})");
        });

        // 25. Forget(handler) routes the fault to the handler instead of the global sink.
        WithUnobservedHandler(seen =>
        {
            var handled = new System.Collections.Generic.List<Exception>();
            var task = FaultsAfterOneFrame();
            task.Forget(ex => handled.Add(ex));
            HostLoop.Pump(8);

            Check(handled.Count == 1 && handled[0] is InvalidOperationException,
                $"forget(handler) delivers the fault to the handler (got {handled.Count})");
            Check(seen.Count == 0, $"forget(handler) keeps the fault out of the global sink (got {seen.Count})");
        });

        // 26. A canceled task does not call the handler; cancellation is not a fault.
        {
            var calls = 0;
            NextTask.FromCanceled(new CancellationToken(canceled: true)).Forget(_ => calls++);
            HostLoop.Pump(2);
            Check(calls == 0, $"forget(handler) stays quiet on cancellation (got {calls})");
        }

        // 27. A throwing handler is reported to the global sink instead of being lost.
        WithUnobservedHandler(seen =>
        {
            var task = FaultsAfterOneFrame();
            task.Forget(_ => throw new ApplicationException("handler boom"));
            HostLoop.Pump(8);
            Check(seen.Count == 1 && seen[0] is ApplicationException,
                $"a throwing forget handler is published to the sink (got {seen.Count})");
        });

        // 28. The handler overload rejects null like any other callback.
        {
            bool threw = false;
            try { NextTask.FromResult(1).Forget(null); }
            catch (ArgumentNullException) { threw = true; }
            Check(threw, "forget(null) is rejected");
        }

        return failures;
    }

    // ---- D2: WithCancellation ----

    static int RunWithCancellation()
    {
        // 25. The external token wins while the source is still pending: the wrapper is Canceled and
        // carries that same token, so callers can tell who canceled.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(3).WithCancellation(cts.Token);
            cts.Cancel();
            HostLoop.Pump(1);

            Check(task.Status == NextTaskStatus.Canceled, $"WithCancellation reports Canceled (got {task.Status})");

            var tokenSeen = default(CancellationToken);
            bool threw = false;
            try { task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException oce) { threw = true; tokenSeen = oce.CancellationToken; }
            Check(threw, "awaiting a canceled wrapper throws OperationCanceledException");
            Check(tokenSeen == cts.Token, "the thrown cancellation carries the caller's token");

            HostLoop.Pump(4); // let the abandoned source finish; it must not disturb anything
        }

        // 26. The source wins when it completes before the token fires; a later cancel is irrelevant.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(2).WithCancellation(cts.Token); // non-generic: NextTask
            HostLoop.Pump(3);
            Check(task.Status == NextTaskStatus.Succeeded, $"source completion wins over a quiet token (got {task.Status})");
            task.GetAwaiter().GetResult();
            cts.Cancel();
            Check(true, "canceling after completion is a no-op");
        }

        // 27. Values pass through unchanged, and a fault keeps its original type and message.
        {
            var value = NextTask.FromResult(42).WithCancellation(CancellationToken.None);
            Check(value.Status == NextTaskStatus.Succeeded, "already-completed value passes through");
            Check(value.GetAwaiter().GetResult() == 42, "the value survives WithCancellation");

            var faulted = NextTask.FromException<int>(new ApplicationException("boom"))
                .WithCancellation(CancellationToken.None);
            Check(faulted.Status == NextTaskStatus.Faulted, "a faulted source stays faulted");
            Exception caught = null;
            try { faulted.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException && caught.Message == "boom",
                $"the original exception is preserved (got {caught?.GetType().Name})");
        }

        // 28. An already-canceled token does NOT short-circuit. DelayFrame with a canceled token is
        // Pending and cancels on the next tick (that is the library-wide rule), so the race must
        // behave the same way instead of inventing a synchronous path of its own.
        {
            var preCanceled = NextTask.DelayFrame(5, PlayerLoopTiming.Update, new CancellationToken(canceled: true));
            Check(preCanceled.Status == NextTaskStatus.Pending,
                "sanity: the library reports Pending for a pre-canceled token");

            // The fast path used to return Canceled here even though a result existed. The rule is
            // result-first, so a pre-canceled token must not discard an already-finished source.
            var finished = NextTask.FromResult(42).WithCancellation(new CancellationToken(canceled: true));
            Check(finished.GetAwaiter().GetResult() == 42,
                "a finished source beats a pre-canceled token");

            var task = NextTask.DelayFrame(5).WithCancellation(new CancellationToken(canceled: true));
            Check(task.Status == NextTaskStatus.Pending,
                "a pre-canceled token does not short-circuit the race");
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Canceled, "it cancels on the next tick");
            HostLoop.Pump(6);
        }

        return failures;
    }

    // ---- regressions found in review (phase D/E) ----

    static int RunRaceRegressions()
    {
        // 41. A pre-canceled token must still abandon the in-flight source. The fast path used to
        // return a canceled task and simply drop `source`: nobody would ever consume it, so its
        // tracker entry leaked and a later fault only surfaced at GC time. The signal here is
        // "fault reported promptly", which only happens if the abandonment was registered.
        WithUnobservedHandler(seen =>
        {
            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();

            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var inner = new NextTask<int>(source, source.Version);
            var wrapper = inner.WithCancellation(cts.Token);
            HostLoop.Pump(2);
            Check(wrapper.Status == NextTaskStatus.Canceled, "the wrapper is canceled");

            source.TrySetException(new InvalidOperationException("abandoned after pre-cancel"));
            HostLoop.Pump(4);
            Check(seen.Count == 1,
                $"a pre-canceled wrapper must abandon its source, not leak it (faults seen: {seen.Count})");
        });

        // 42. Same-tick conflict: the operation finished AND the token fired. The finished result
        // wins (docs: "已有可交付结果优先"). The bridge used to check the token before isDone, so a
        // completed web request was Abort()ed and its payload discarded.
        {
            using var cts = new System.Threading.CancellationTokenSource();
            var op = new UnityEngine.AsyncOperation();
            var task = op.WithCancellation(cts.Token);

            op.Complete();          // the operation is done...
            cts.Cancel();           // ...in the same tick the token fires
            HostLoop.Pump(2);

            Check(task.Status == NextTaskStatus.Succeeded,
                $"a finished AsyncOperation delivers its result, not a cancellation (got {task.Status})");
        }

        // 43. Two races over one source is a misuse (each consumes the source). The loser must
        // report a fault: the alternative is a Pending task that never completes and never throws,
        // i.e. an await that hangs forever with no diagnostic.
        {
            var src = AutoResetNextTaskCompletionSource<int>.Create();
            var inner = new NextTask<int>(src, src.Version);
            var first = inner.WithCancellation(CancellationToken.None);
            var second = inner.WithCancellation(CancellationToken.None);

            src.TrySetResult(5);
            HostLoop.Pump(4);

            Check(first.Status == NextTaskStatus.Succeeded, $"the winning race delivers (got {first.Status})");
            // Must be specifically Faulted: `!= Pending` would also pass if the loser spuriously
            // succeeded, i.e. if one source were consumed twice — the bug class under test.
            Check(second.Status == NextTaskStatus.Faulted,
                $"a race that lost its source must fault, not hang (got {second.Status})");
            Exception lost = null;
            try { second.GetAwaiter().GetResult(); } catch (Exception ex) { lost = ex; }
            Check(lost != null && lost.Message.Contains("Token version mismatch"),
                $"the fault names the real cause (got {lost?.Message})");
        }

        // 44. A finished web request must not be Abort()ed by a token that fired the same tick.
        {
            using var cts = new System.Threading.CancellationTokenSource();
            var request = new UnityEngine.Networking.UnityWebRequest();
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var task = op.WithCancellation(cts.Token);

            op.Complete();
            cts.Cancel();
            HostLoop.Pump(2);

            Check(!request.aborted, "a completed web request is not aborted by a same-tick cancel");
        }

        return failures;
    }

    // ---- D3: Timeout ----

    static int RunTimeout()
    {
        // 29. Exceeding the budget faults with TimeoutException (a Faulted task, not a Canceled one).
        {
            var task = NextTask.DelayFrame(50).Timeout(TimeSpan.FromSeconds(0.05));
            HostLoop.Pump(5); // 0.05s / 0.016s per frame == 4 frames

            Check(task.Status == NextTaskStatus.Faulted, $"Timeout faults on budget exhaustion (got {task.Status})");
            Exception caught = null;
            try { task.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is TimeoutException, $"the fault is a TimeoutException (got {caught?.GetType().Name})");

            HostLoop.Pump(60); // drain the abandoned source
        }

        // 30. Finishing inside the budget delivers the real result and no TimeoutException.
        {
            var task = NextTask.DelayFrame(2).Timeout(TimeSpan.FromSeconds(1));
            HostLoop.Pump(3);
            Check(task.Status == NextTaskStatus.Succeeded, $"a fast source is unaffected by Timeout (got {task.Status})");
            task.GetAwaiter().GetResult();
        }

        // 31. Values and faults pass through Timeout unchanged.
        {
            var value = NextTask.FromResult("ok").Timeout(TimeSpan.FromSeconds(1));
            Check(value.GetAwaiter().GetResult() == "ok", "the value survives Timeout");

            var faulted = NextTask.FromException<int>(new ApplicationException("boom"))
                .Timeout(TimeSpan.FromSeconds(1));
            Exception caught = null;
            try { faulted.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException, $"the original fault beats the timeout (got {caught?.GetType().Name})");
        }

        // 31a. The budget is wall clock, not an accumulation of Time.deltaTime. Unity clamps
        // deltaTime to Time.maximumDeltaTime (0.333s) on a hitch, so an accumulating timer cannot
        // see the hitch at all: it fires late, or never if the game is paused.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(400, PlayerLoopTiming.Update, cts.Token)
                .Timeout(TimeSpan.FromSeconds(2));
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending,
                $"two 16ms frames do not spend a 2s budget (got {task.Status})");

            HostLoop.PumpHitch(realSeconds: 5f); // 5s of wall clock, 0.333s of scaled time
            Check(task.Status == NextTaskStatus.Faulted,
                $"a 5s hitch exhausts a 2s wall-clock budget (got {task.Status})");

            cts.Cancel();
            HostLoop.Pump(2);
        }

        // 31b. A paused game (Time.timeScale == 0) still exhausts a realtime budget.
        {
            using var cts = new CancellationTokenSource();
            NextTask paused;
            HostLoop.TimeScale = 0f;
            try
            {
                paused = NextTask.DelayFrame(400, PlayerLoopTiming.Update, cts.Token)
                    .Timeout(TimeSpan.FromMilliseconds(50));
                HostLoop.Pump(6);
            }
            finally
            {
                HostLoop.TimeScale = 1f;
            }

            Check(paused.Status == NextTaskStatus.Faulted,
                $"timeScale 0 still times out on the realtime clock (got {paused.Status})");

            cts.Cancel();
            HostLoop.Pump(2);
        }

        // 31c. A DelayType overload picks the clock explicitly.
        {
            NextTask gameTime;
            HostLoop.TimeScale = 0f;
            try
            {
                var realtime = NextTask.Delay(50, DelayType.Realtime);
                gameTime = NextTask.Delay(50, DelayType.DeltaTime);
                HostLoop.Pump(6);
                Check(realtime.Status == NextTaskStatus.Succeeded,
                    $"DelayType.Realtime advances while paused (got {realtime.Status})");
            }
            finally
            {
                HostLoop.TimeScale = 1f;
            }

            Check(gameTime.Status == NextTaskStatus.Pending,
                $"DelayType.DeltaTime waits for the scaled clock (got {gameTime.Status})");
            RunUntilComplete(gameTime); // succeeds once time resumes
        }

        // 31d. The same clock choice on Timeout: the overload exists and it actually picks the clock,
        //      not just the default. A game-time budget must NOT fire while the game is paused, which is
        //      exactly the opposite of the default, so this fails if the parameter is ignored.
        {
            using var cts = new CancellationTokenSource();
            NextTask gameTimeBudget;
            HostLoop.TimeScale = 0f;
            try
            {
                var realtime = NextTask.DelayFrame(400, PlayerLoopTiming.Update, cts.Token)
                    .Timeout(TimeSpan.FromMilliseconds(50), DelayType.Realtime);
                gameTimeBudget = NextTask.DelayFrame(400, PlayerLoopTiming.Update, cts.Token)
                    .Timeout(TimeSpan.FromMilliseconds(50), DelayType.DeltaTime);
                HostLoop.Pump(6);

                Check(realtime.Status == NextTaskStatus.Faulted,
                    $"Timeout(Realtime) fires while paused (got {realtime.Status})");
            }
            finally
            {
                HostLoop.TimeScale = 1f;
            }

            Check(gameTimeBudget.Status == NextTaskStatus.Pending,
                $"Timeout(DeltaTime) does not fire while paused (got {gameTimeBudget.Status})");

            // Resume the clock: the game-time budget is still unspent, so it must expire now.
            HostLoop.Pump(6);
            Check(gameTimeBudget.Status == NextTaskStatus.Faulted,
                $"Timeout(DeltaTime) fires once the scaled clock runs (got {gameTimeBudget.Status})");

            cts.Cancel();
            HostLoop.Pump(2);
        }

        // 31e. Creating a timeout on a worker must not read Unity clocks on that worker.
        {
            var task = System.Threading.Tasks.Task.Run(() =>
                NextTask.DelayFrame(3).Timeout(TimeSpan.FromSeconds(1))).GetAwaiter().GetResult();
            HostLoop.Pump(4);
            Check(task.Status == NextTaskStatus.Succeeded,
                $"a worker-created Timeout initializes on the player loop (got {task.Status})");
            task.GetAwaiter().GetResult();
        }

        return failures;
    }

    // ---- TimeoutWithoutException ----

    static int RunTimeoutWithoutException()
    {
#if NEXTTASK_TASK_TRACKING
        // RunWithCancellation/RunTimeout leave abandoned long delays in flight (and RunTimeout has no
        // final drain check), so adopt the current count as the baseline: this scenario is judged on
        // the promises it creates, not on that backlog.
        trackerBaseline = TaskTracker.Snapshot().Count;
#endif
        // 31m. A spent budget is a successful bool, not a fault, and the abandoned source is drained.
        {
            var task = NextTask.DelayFrame(50).TimeoutWithoutException(TimeSpan.FromSeconds(0.05));
            HostLoop.Pump(5);

            Check(task.Status == NextTaskStatus.Succeeded,
                $"TimeoutWithoutException succeeds on a spent budget (got {task.Status})");
            Check(task.GetAwaiter().GetResult(), "TimeoutWithoutException reports IsTimeout == true");

            HostLoop.Pump(60); // drain the abandoned source
            CheckTrackerDrained("TimeoutWithoutException: the abandoned source drains");
        }

        // 31n. Finishing inside the budget reports false; a fault is not turned into a timeout result.
        {
            var fast = NextTask.DelayFrame(2).TimeoutWithoutException(TimeSpan.FromSeconds(1));
            HostLoop.Pump(3);
            Check(fast.Status == NextTaskStatus.Succeeded, $"a fast source succeeds (got {fast.Status})");
            Check(!fast.GetAwaiter().GetResult(), "a fast source reports IsTimeout == false");

            var completed = NextTask.FromResult(7).TimeoutWithoutException(TimeSpan.FromSeconds(1));
            var (timedOut, value) = completed.GetAwaiter().GetResult();
            Check(!timedOut && value == 7, $"an already-completed source passes through (got {timedOut}, {value})");

            var faulted = NextTask.FromException<int>(new ApplicationException("boom"))
                .TimeoutWithoutException(TimeSpan.FromSeconds(1));
            Exception caught = null;
            try { faulted.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException, $"a fault is not suppressed (got {caught?.GetType().Name})");
        }

        // 31o. The generic timeout result carries a default value and the tuple shape.
        {
            var task = TypedDelay(50).TimeoutWithoutException(TimeSpan.FromSeconds(0.05));
            HostLoop.Pump(5);

            var (timedOut, value) = task.GetAwaiter().GetResult();
            Check(timedOut, "the generic overload reports IsTimeout == true");
            Check(value == 0, $"the timed-out result is default (got {value})");

            HostLoop.Pump(60);
            CheckTrackerDrained("TimeoutWithoutException<T>: the abandoned source drains");
        }

        return failures;
    }

    // ---- WaitWhile / WaitUntilCanceled / WaitUntilValueChanged ----

    sealed class Watched
    {
        public int Value;
        public bool Throw;
    }

    static int RunWaitHelpers()
    {
        // 32. WaitWhile is WaitUntil with the stop condition negated, and both overloads stop on false.
        {
            var counter = 0;
            var task = NextTask.WaitWhile(() => ++counter < 3);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending && counter == 2, "WaitWhile keeps polling while true");
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Succeeded && counter == 3, "WaitWhile completes when predicate false");
            task.GetAwaiter().GetResult();

            var state = new Watched();
            var typed = NextTask.WaitWhile(state, s => (s.Value += 1) < 2);
            HostLoop.Pump(2);
            Check(typed.Status == NextTaskStatus.Succeeded && state.Value == 2,
                $"WaitWhile<T> completes with its state (value {state.Value})");
            typed.GetAwaiter().GetResult();

            var faultedPredicate = NextTask.WaitUntil(() => throw new ApplicationException("predicate"));
            HostLoop.Pump(1);
            Exception caught = null;
            try { faultedPredicate.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException, "WaitUntil faults when the predicate throws");
        }

        // 33. WaitUntilCanceled completes successfully on cancellation; an already-canceled token is
        // immediate, and the awaited token is data rather than a cancellation source for the wrapper.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.WaitUntilCanceled(cts.Token);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending, "WaitUntilCanceled waits while the token is live");

            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Succeeded,
                $"WaitUntilCanceled completes successfully on cancel (got {task.Status})");
            task.GetAwaiter().GetResult();

            var already = NextTask.WaitUntilCanceled(new CancellationToken(canceled: true));
            Check(already.Status == NextTaskStatus.Succeeded, "an already-canceled token completes immediately");
            already.GetAwaiter().GetResult();
        }

        // 34. WaitUntilValueChanged samples at call time and delivers the new value once it differs.
        {
            var watched = new Watched { Value = 1 };
            var task = NextTask.WaitUntilValueChanged(watched, w => w.Value);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending, "an unchanged value keeps the wait pending");

            watched.Value = 5;
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Succeeded, $"a changed value completes (got {task.Status})");
            Check(task.GetAwaiter().GetResult() == 5, "the new value is delivered");

            // A change made synchronously before the first tick still differs from the call-time sample.
            var pre = new Watched { Value = 1 };
            var preTask = NextTask.WaitUntilValueChanged(pre, w => w.Value);
            pre.Value = 2;
            HostLoop.Pump(1);
            Check(preTask.Status == NextTaskStatus.Succeeded && preTask.GetAwaiter().GetResult() == 2,
                "a synchronous change is observed on the first tick");

            // A custom comparer decides what "changed" means.
            var tolerant = new Watched { Value = 10 };
            var withComparer = NextTask.WaitUntilValueChanged(tolerant, w => w.Value,
                equalityComparer: new ModuloComparer());
            tolerant.Value = 15; // same bucket as 10
            HostLoop.Pump(1);
            Check(withComparer.Status == NextTaskStatus.Pending, "the custom comparer suppresses an equivalent change");
            tolerant.Value = 20; // next bucket
            HostLoop.Pump(1);
            Check(withComparer.Status == NextTaskStatus.Succeeded && withComparer.GetAwaiter().GetResult() == 20,
                "the custom comparer accepts a real change");

            var thrower = new Watched();
            var throwing = NextTask.WaitUntilValueChanged(thrower, w => w.Throw ? throw new ApplicationException("monitor") : w.Value);
            thrower.Throw = true;
            HostLoop.Pump(1);
            Exception monitorError = null;
            try { throwing.GetAwaiter().GetResult(); } catch (Exception ex) { monitorError = ex; }
            Check(monitorError is ApplicationException, "a faulting monitor faults the task");
        }

        // 35. A destroyed Unity object cancels the wait instead of sampling it forever.
        {
            var go = new GameObject();
            var task = NextTask.WaitUntilValueChanged(go, g => g.activeSelf);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Pending, "a live Unity object keeps the wait pending");

            go.SimulateDestroy();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled,
                $"a destroyed Unity object cancels the wait (got {task.Status})");
            ConsumeCancelled(task);

            var dead = new GameObject();
            dead.SimulateDestroy();
            var immediate = NextTask.WaitUntilValueChanged(dead, g => g.activeSelf);
            Check(immediate.Status == NextTaskStatus.Canceled, "an already-destroyed Unity object cancels immediately");
            ConsumeCancelled(immediate);
        }

        HostLoop.Pump(2);
        CheckTrackerDrained("WaitWhile / WaitUntilCanceled / WaitUntilValueChanged drain");

        return failures;
    }

    static void ConsumeCancelled(NextTask task)
    {
        try { task.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
    }

    sealed class ModuloComparer : System.Collections.Generic.IEqualityComparer<int>
    {
        public bool Equals(int a, int b) => a / 10 == b / 10;
        public int GetHashCode(int value) => value / 10;
    }

    // ---- engine-clock timers: CancelAfterSlim / TimeoutController ----

    static int RunCancelAfterSlim()
    {
        // 31f. The deadline runs on the engine clock: it has not fired after two 16ms frames, and it
        //      has fired after the fifth. No BCL timer and no thread-pool callback is involved.
        {
            using var cts = new CancellationTokenSource();
            using var handle = cts.CancelAfterSlim(TimeSpan.FromSeconds(0.05));

            HostLoop.Pump(2);
            Check(!cts.IsCancellationRequested, "a 50ms schedule has not fired after 32ms");

            HostLoop.Pump(3);
            Check(cts.IsCancellationRequested, "a 50ms schedule fires once the engine clock passes it");
        }

        // 31g. Disposing before the deadline keeps the source alive, and the timer leaves the loop.
        {
            using var cts = new CancellationTokenSource();
            var handle = cts.CancelAfterSlim(TimeSpan.FromSeconds(0.05));
            handle.Dispose();
            handle.Dispose(); // idempotent

            HostLoop.Pump(10);
            Check(!cts.IsCancellationRequested, "a disposed schedule never cancels");
        }

        // 31h. A handle disposed after its timer fired must not disarm a later schedule that re-rented
        //      the same pooled instance. This is the aliasing bug a naive pooled handle would have.
        {
            using var first = new CancellationTokenSource();
            var stale = first.CancelAfterSlim(TimeSpan.FromSeconds(0.01));
            HostLoop.Pump(2);
            Check(first.IsCancellationRequested, "the short schedule fired");

            using var second = new CancellationTokenSource();
            using var live = second.CancelAfterSlim(TimeSpan.FromSeconds(0.05));
            stale.Dispose();

            HostLoop.Pump(5);
            Check(second.IsCancellationRequested, "a stale handle does not disarm a re-rented timer");
        }

        // 31i. The int overload and an already-past deadline both cancel on the next tick, and a
        //      source disposed by its owner turns the pending deadline into a no-op instead of a throw.
        {
            using var cts = new CancellationTokenSource();
            using var handle = cts.CancelAfterSlim(0);
            HostLoop.Pump(1);
            Check(cts.IsCancellationRequested, "a zero delay cancels on the next tick");

            var disposedSource = new CancellationTokenSource();
            disposedSource.CancelAfterSlim(TimeSpan.FromSeconds(0.01));
            disposedSource.Dispose();

            var threw = false;
            try { HostLoop.Pump(2); }
            catch (Exception ex) { threw = true; Console.WriteLine($"       threw {ex.GetType().Name}: {ex.Message}"); }
            Check(!threw, "a deadline whose source was disposed does not throw into the loop");
        }

        return failures;
    }

    static int RunTimeoutController()
    {
        // 31j. A controller created without a timeout never fires, and Reset restarts one token.
        {
            using var controller = TimeoutController.CreateWithoutTimeout();
            var token = controller.Token;

            HostLoop.Pump(20);
            Check(!token.IsCancellationRequested, "CreateWithoutTimeout never times out");

            controller.Reset(TimeSpan.FromSeconds(0.05));
            Check(controller.Token == token, "Reset keeps the token valid");

            HostLoop.Pump(2);
            Check(!token.IsCancellationRequested, "a reset budget is not spent by two frames");

            // Reset before the deadline extends it: the first deadline must not survive.
            controller.Reset(TimeSpan.FromSeconds(0.05));
            HostLoop.Pump(2);
            Check(!token.IsCancellationRequested, "a reset restarts the countdown instead of keeping the old one");

            HostLoop.Pump(2);
            Check(token.IsCancellationRequested, "the restarted countdown fires");
        }

        // 31k. Dispose cancels the token and stops the timer; a disposed controller is not reusable.
        {
            var controller = TimeoutController.CreateWithoutTimeout();
            var token = controller.Token;
            controller.Dispose();

            Check(token.IsCancellationRequested, "Dispose cancels the controller token");

            var threw = false;
            try { controller.Reset(TimeSpan.FromSeconds(1)); }
            catch (ObjectDisposedException) { threw = true; }
            Check(threw, "Reset after Dispose throws ObjectDisposedException");
        }

        // 31m. A controller that timed out cannot be reused: Reset on a canceled token would silently
        //      hand out an already-canceled token while the caller believes a new deadline is running.
        {
            using var controller = TimeoutController.CreateWithoutTimeout();
            controller.Reset(TimeSpan.FromSeconds(0.05));
            HostLoop.Pump(10);
            Check(controller.Token.IsCancellationRequested, "the controller timed out");

            var threw = false;
            try { controller.Reset(TimeSpan.FromSeconds(1)); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "Reset after a timeout throws InvalidOperationException instead of reviving a dead token");
        }

        // 31l. The hot loop is allocation-free: one controller, many reset/disarm cycles, 0 B/op.
        //      A reset and a tick belong together — a timer disarmed mid-frame returns to the pool on
        //      the next tick, which is the cadence a request loop actually has. Resetting hundreds of
        //      times without ever pumping would keep every disarmed timer queued; that burst is not
        //      the steady state this measures.
        {
            using var controller = TimeoutController.CreateWithoutTimeout();
            const int Iterations = 200;

            // Warm the pool and the JIT before measuring.
            for (var i = 0; i < 10; i++)
            {
                controller.Reset(TimeSpan.FromSeconds(10));
                HostLoop.Pump(1);
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                controller.Reset(TimeSpan.FromSeconds(10));
                HostLoop.Pump(1);
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocated == 0, $"TimeoutController.Reset is allocation-free (got {allocated} B for {Iterations} resets)");

            HostLoop.Pump(700); // let the last deadline expire so the pooled timer is released
        }

        return failures;
    }


    static int RunSuppressCancellationThrow()
    {
        // 32. Cancellation becomes data instead of an exception, for both arities.
        {
            var (genericCanceled, _) = NextTask.FromCanceled<int>(new CancellationToken(canceled: true))
                .SuppressCancellationThrow()
                .GetAwaiter().GetResult();
            Check(genericCanceled, "<T> reports IsCanceled == true instead of throwing");

            var plainCanceled = NextTask.FromCanceled(new CancellationToken(canceled: true))
                .SuppressCancellationThrow()
                .GetAwaiter().GetResult();
            Check(plainCanceled, "non-generic returns true for a canceled task");
        }

        // 33. Success is (false, value) / false, and the value is intact.
        {
            var (canceled, value) = NextTask.FromResult(7)
                .SuppressCancellationThrow()
                .GetAwaiter().GetResult();
            Check(!canceled && value == 7, $"<T> passes the value through (canceled={canceled}, value={value})");

            var plain = NextTask.CompletedTask.SuppressCancellationThrow().GetAwaiter().GetResult();
            Check(!plain, "non-generic returns false for success");
        }

        // 34. A fault still throws: suppression is about cancellation only.
        {
            var task = NextTask.FromException<int>(new ApplicationException("boom"))
                .SuppressCancellationThrow();
            Exception caught = null;
            try { task.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException,
                $"faults are not suppressed (got {caught?.GetType().Name})");
        }

        // 35. A still-pending source is polled, not synchronously consumed.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(2, PlayerLoopTiming.Update, cts.Token).SuppressCancellationThrow();
            Check(task.Status == NextTaskStatus.Pending, "a pending source is not consumed synchronously");
            cts.Cancel();
            HostLoop.Pump(1);
            var canceled = task.GetAwaiter().GetResult();
            Check(canceled, "cancellation is observed on the next tick and reported as data");
        }

        return failures;
    }

    // ---- D5: Unity cancellation bridges ----

    static int RunUnityBridges()
    {
        // 36. AsyncOperation honors the token while running, and completes normally otherwise.
        {
            using var cts = new CancellationTokenSource();
            var op = new AsyncOperation();
            var task = op.WithCancellation(cts.Token);
            Check(task.Status == NextTaskStatus.Pending, "a running AsyncOperation stays pending");

            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled, $"AsyncOperation cancellation is observed (got {task.Status})");
        }

        {
            var op = new AsyncOperation();
            var task = op.WithCancellation(CancellationToken.None);
            op.Complete();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Succeeded, "a completed AsyncOperation succeeds");
        }

        // 37. Canceling a UnityWebRequest request actually aborts it, so the request does not keep
        // running with nobody holding it.
        {
            using var cts = new CancellationTokenSource();
            var request = new UnityEngine.Networking.UnityWebRequest();
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };

            var task = op.WithCancellation(cts.Token);
            Check(!request.aborted, "the request is not aborted before cancellation");

            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled, $"web request cancellation is observed (got {task.Status})");
            Check(request.aborted, "canceling a web request aborts it");
        }

        {
            var request = new UnityEngine.Networking.UnityWebRequest();
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var task = op.WithCancellation(CancellationToken.None);
            op.Complete();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Succeeded, "a completed web request succeeds");
            Check(!request.aborted, "an uncanceled web request is not aborted");
            Check(task.GetAwaiter().GetResult() == request, "the web request awaiter returns the request");
        }

        // A completed request that failed must fault instead of masquerading as success. Every error
        // class counts, not just the connection one: reading only `isNetworkError` let HTTP 4xx/5xx
        // (ProtocolError) and handler failures (DataProcessingError) return as success, and the
        // `error` string was set the whole time.
        {
            var request = new UnityEngine.Networking.UnityWebRequest
            {
                error = "HTTP/1.1 500 Internal Server Error",
                responseCode = 500,
                result = UnityEngine.Networking.UnityWebRequest.Result.ProtocolError,
            };
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var task = op.WithCancellation(CancellationToken.None);
            op.Complete();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Faulted, "an HTTP error faults the cancellation bridge");
            Exception caught = null;
            try { task.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is UnityWebRequestException, "an HTTP error exposes UnityWebRequestException");
            Check(((UnityWebRequestException)caught).ResponseCode == 500, "the exception carries the HTTP status");
        }

        {
            var request = new UnityEngine.Networking.UnityWebRequest
            {
                error = "Cannot connect to destination host",
                result = UnityEngine.Networking.UnityWebRequest.Result.ConnectionError,
            };
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var awaiter = op.GetAwaiter();
            op.Complete();
            Exception caught = null;
            try { awaiter.GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is UnityWebRequestException, "the ordinary web request awaiter faults on a connection error");
        }

        {
            var request = new UnityEngine.Networking.UnityWebRequest
            {
                result = UnityEngine.Networking.UnityWebRequest.Result.DataProcessingError,
                error = "Unable to complete SSL connection",
            };
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var awaiter = op.GetAwaiter();
            op.Complete();
            Exception caught = null;
            try { awaiter.GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is UnityWebRequestException, "the ordinary web request awaiter faults on a data error");
        }

        // The negative half: a request that actually succeeded must not fault, even with a status
        // code on it. Without this the two error cases above are satisfied by "always throw".
        {
            var request = new UnityEngine.Networking.UnityWebRequest
            {
                responseCode = 200,
                result = UnityEngine.Networking.UnityWebRequest.Result.Success,
            };
            var op = new UnityEngine.Networking.UnityWebRequestAsyncOperation { webRequest = request };
            var awaiter = op.GetAwaiter();
            op.Complete();
            Check(awaiter.GetResult() == request, "a successful web request returns the request");
        }

        // 38. ResourceRequest passes the loaded asset through.
        {
            var asset = new UnityEngine.Object();
            var op = new ResourceRequest { asset = asset };
            var task = op.WithCancellation(CancellationToken.None);
            op.Complete();
            HostLoop.Pump(1);
            Check(task.GetAwaiter().GetResult() == asset, "ResourceRequest returns the asset");
        }

        // 39. Canceling an IEnumerator coroutine stops it and disposes it, so `finally` blocks run and
        // the enumerator cannot keep executing after the caller gave up.
        {
            var probe = new TrackedEnumerator(steps: 1000);
            using var cts = new CancellationTokenSource();

            var task = probe.WithCancellation(cts.Token);
            HostLoop.Pump(2);
            var stepsBefore = probe.Steps;

            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled, $"coroutine cancellation is observed (got {task.Status})");
            Check(probe.Disposed, "a canceled coroutine is disposed (finally blocks run)");

            HostLoop.Pump(5);
            Check(probe.Steps == stepsBefore, $"a canceled coroutine stops executing (advanced to {probe.Steps})");
        }

        // 40. A coroutine that finishes on its own is unaffected by a quiet token.
        {
            var probe = new TrackedEnumerator(steps: 2);
            var task = probe.WithCancellation(CancellationToken.None);
            HostLoop.Pump(6);
            Check(task.Status == NextTaskStatus.Succeeded, $"a finished coroutine succeeds (got {task.Status})");
        }

        return failures;
    }

    // Counts MoveNext calls and records Dispose, so a test can prove a canceled coroutine really stops.
    // Implements IDisposable because real compiler-generated coroutine enumerators do: `as IDisposable`
    // is how the bridge reaches the state machine's finally blocks.
    sealed class TrackedEnumerator : System.Collections.IEnumerator, IDisposable
    {
        readonly int total;
        public int Steps { get; private set; }
        public bool Disposed { get; private set; }

        public TrackedEnumerator(int steps) => total = steps;

        public object Current => null;
        public bool MoveNext()
        {
            if (Disposed) throw new InvalidOperationException("MoveNext after Dispose");
            Steps++;
            return Steps <= total;
        }
        public void Reset() => throw new NotSupportedException();

        // IEnumerator is not IDisposable, but the compiler-generated state machine implements it.
        public void Dispose() => Disposed = true;
    }
}
