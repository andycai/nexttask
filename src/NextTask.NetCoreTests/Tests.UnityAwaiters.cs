// Coroutine-bridge semantics (nested yields, yield instructions) and destroy-token behaviour.
// Frame counts are compared against what Unity itself does for the same body; the numbers below
// were measured in a real editor (2022.3, Time.captureDeltaTime = 1/60) and are recorded in
// docs/COMPATIBILITY.md so a future change cannot quietly re-break them.
#pragma warning disable CS1591

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    const int MaxPumps = 500;

    /// <summary>Drive a coroutine through the awaiter until it settles; one pump == one frame.</summary>
    static int PumpsUntilCompleted(IEnumerator enumerator)
    {
        var awaiter = enumerator.GetAwaiter();
        var pumps = 0;
        while (!awaiter.IsCompleted)
        {
            if (++pumps > MaxPumps) return -1;
            HostLoop.Pump();
        }
        awaiter.GetResult(); // consume: a completed-but-unconsumed task stays tracked by design
        return pumps;
    }

    /// <summary>Pump until the task settles; returns the number of pumps (one pump == one frame).</summary>
    static int PumpsToSettle(NextTask task)
    {
        var pumps = 0;
        while (task.Status == NextTaskStatus.Pending)
        {
            if (++pumps > MaxPumps) return -1;
            HostLoop.Pump();
        }
        return pumps;
    }

    /// <summary>Consume an awaiter without throwing, so a red assertion still prints the whole scenario.</summary>
    static Exception FaultOf(NextTask.Awaiter awaiter)
    {
        try { awaiter.GetResult(); return null; }
        catch (Exception ex) { return ex; }
    }

    static int RunUnityAwaiterSemantics()
    {
        // 40. The baseline offset: our first MoveNext runs on the frame after creation, Unity starts
        //     a coroutine inside the frame it is started, so every frame count here is Unity's + 1.
        //     Measuring the offset on a plain body keeps the nested assertions honest.
        var baseline = PumpsUntilCompleted(ThreeNulls());
        Check(baseline == 4, $"3x 'yield return null' takes 4 pumps (Unity: 3; got {baseline})");

        // 41. Nested coroutine: driven to completion, not collapsed into one frame.
        {
            var pumps = PumpsUntilCompleted(OuterWithNested());
            Check(pumps == 6, $"nested 'yield return Inner3()' waits for the child (Unity: 5; got {pumps})");
            Check(pumps - baseline == 2, $"nesting costs the same deltas as Unity (got {pumps - baseline}, Unity 2)");
        }

        // 42. Two levels of nesting: the whole stack is driven, and each level's nulls are honoured.
        {
            var pumps = PumpsUntilCompleted(OuterWithNestedMid());
            Check(pumps == 6, $"two-level nesting waits for the innermost (Unity: 5; got {pumps})");
        }

        // 43. WaitForSeconds must wait for the time, not one frame. 0.1s at a fixed 16ms tick means
        //     the deadline lands 8 pumps in (encounter tick + 7 ticks of clock).
        {
            var pumps = PumpsUntilCompleted(WaitOneTenth());
            Check(pumps == 8, $"WaitForSeconds(0.1) waits real time (Unity: 7; got {pumps})");
            Check(pumps != 2, "WaitForSeconds is not collapsed into a single frame");
        }

        // 44. WaitForSecondsRealtime is honoured too (it is a CustomYieldInstruction in Unity, so this
        //     also proves custom instructions are polled instead of skipped).
        {
            var pumps = PumpsUntilCompleted(WaitRealtimeTenth());
            Check(pumps == 8, $"WaitForSecondsRealtime(0.1) waits real time (got {pumps})");
        }

        // 45. A custom yield instruction is polled once per frame and blocks the coroutine while
        //     keepWaiting stays true.
        {
            var instruction = new PollCountedYield(truPolls: 2);
            var pumps = PumpsUntilCompleted(AwaitCustom(instruction));
            Check(pumps == 4, $"a custom yield instruction is polled each frame (got {pumps})");
            Check(instruction.Polls == 3, $"keepWaiting is polled once per frame while pending (got {instruction.Polls})");
        }

        // 46. An already-finished custom instruction still costs one frame, which is what Unity's
        //     WaitUntil(predicate already true) does (measured: 2 frames).
        {
            var pumps = PumpsUntilCompleted(AwaitCustom(new PollCountedYield(truPolls: 0)));
            Check(pumps == 2, $"a ready custom instruction resumes on the next frame (Unity: 2; got {pumps})");
            Check(pumps != 1, "a custom instruction is never evaluated in the frame it is yielded");
        }

        // 47. WaitForEndOfFrame is a phase marker too: it resumes at the end of the same frame, exactly
        //     where `await NextTask.WaitForEndOfFrame()` resumes. Parking one Update tick used to resume the
        //     coroutine a whole frame later than the await path.
        {
            var coroutinePhases = new List<HostLoop.Phase>();
            var coroutinePumps = PumpsUntilCompleted(EndOfFrameResumptions(coroutinePhases));

            var awaitPhases = new List<HostLoop.Phase>();
            var awaitTask = AwaitEndOfFrameResumptions(awaitPhases);
            var awaitPumps = PumpsToSettle(awaitTask);
            awaitTask.GetAwaiter().GetResult();

            Console.WriteLine($"       end of frame: coroutine pumps={coroutinePumps} phases=[{string.Join(", ", coroutinePhases)}],"
                + $" await pumps={awaitPumps} phases=[{string.Join(", ", awaitPhases)}]");
            Check(coroutinePhases.Count == 2 && coroutinePhases.TrueForAll(p => p == HostLoop.Phase.PostLateUpdate),
                $"end of frame: the coroutine resumes at the end of the frame (got [{string.Join(", ", coroutinePhases)}])");
            Check(coroutinePumps == awaitPumps && coroutinePhases.Count == awaitPhases.Count
                  && coroutinePhases.TrueForAll(p => awaitPhases.Contains(p)),
                $"end of frame: yielding it and awaiting it resume at the same point ({coroutinePumps} vs {awaitPumps} pumps)");

            var fixedPumps = PumpsUntilCompleted(AwaitFixedUpdate());
            Check(fixedPumps == 2, $"WaitForFixedUpdate waits at least one fixed tick (got {fixedPumps})");
        }

        // 47b. WaitForFixedUpdate is a phase marker, not a frame marker: Unity resumes the coroutine
        //      right after the fixed step, so the driver must run on the FixedUpdate runner. The old
        //      implementation parked one Update tick, which runs at frame rate (60/s at 60 fps) instead
        //      of the fixed rate (50/s) and skips steps when a frame contains several fixed updates.
        {
            var phases = new List<HostLoop.Phase>();
            var pumps = PumpsUntilCompleted(RecordFixedResumptions(3, phases));
            Check(phases.Count == 3 && phases.TrueForAll(p => p == HostLoop.Phase.FixedUpdate),
                $"fixed wait: every resumption runs in the FixedUpdate phase (got [{string.Join(", ", phases)}])");
            // Pins "not in the yielding frame", not the cadence: a frame-parked implementation also
            // needs four pumps. The phase assertion above is what discriminates.
            Check(pumps == 4, $"fixed wait: not in the yielding frame (got {pumps} pumps)");
        }
        {
            var phases = new List<string>();
            PumpsUntilCompleted(FixedThenNull(phases));
            Check(phases.Count == 2 && phases[0] == "after-fixed:FixedUpdate" && phases[1] == "after-null:Update",
                $"fixed wait: a following 'yield return null' resumes in Update (got [{string.Join(", ", phases)}])");
        }

        // 47c. Cancellation while parked on a fixed step is observed by the Update watchdog (47d), and
        //      the canceled coroutine never resumes.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            var phases = new List<HostLoop.Phase>();
            var task = ((IEnumerator)RecordFixedResumptions(100, phases)).WithCancellation(cts.Token);
            HostLoop.Pump(2);
            var beforeCancel = phases.Count;
            cts.Cancel();
            PumpsToSettle(task);
            Check(task.Status == NextTaskStatus.Canceled, $"fixed wait: cancellation is observed (got {task.Status})");
            HostLoop.Pump(3);
            Check(phases.Count == beforeCancel,
                $"fixed wait: a canceled coroutine does not resume again (got {phases.Count - beforeCancel} extra)");
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            CheckTrackerDrained("fixed wait: the canceled driver drains");
        }

        // 47d. Cancellation must not wait for a fixed step. While parked on a fixed wait the promise
        //      stays on the Update runner as a cancellation watchdog, so a paused game (timeScale 0, no
        //      FixedUpdate) can still cancel the coroutine and run its finally blocks.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            var log = new List<string>();
            var task = DisposableFixedWait(log).WithCancellation(cts.Token);
            HostLoop.Pump(1);                             // first step: parks on the fixed node
            HostLoop.PumpOnly(HostLoop.Phase.Update, 2);  // no fixed steps at all
            cts.Cancel();
            HostLoop.PumpOnly(HostLoop.Phase.Update, 2);
            Check(task.Status == NextTaskStatus.Canceled,
                $"fixed wait: cancellation does not need a fixed step (got {task.Status})");
            Check(log.Count == 1 && log[0] == "disposed",
                $"fixed wait: the parked finally runs without a fixed step (got [{string.Join(",", log)}])");
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            CheckTrackerDrained("fixed wait: the parked driver drains without a fixed step");
        }

        // 47e. A promise completed by the fixed node is still registered on the Update runner. Until that
        //      entry is consumed it must not be pooled: otherwise the next rental adds a second Update
        //      entry and the coroutine advances twice per frame.
        {
            MarkTrackerBaseline();
            fixedThenNullsSecond = default;
            FixedThenNullsAsync().Forget();
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);
            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);
            Check(fixedThenNullsSecond.Status == NextTaskStatus.Pending,
                "fixed wait: the chained coroutine starts pending");
            var pumps = PumpsToSettle(fixedThenNullsSecond);
            Check(pumps == 4, $"fixed wait: the chained coroutine has exactly one Update entry (got {pumps} pumps for 3 nulls)");
            fixedThenNullsSecond.GetAwaiter().GetResult();
            CheckTrackerDrained("fixed wait: the chained coroutine drains");
        }

        // 47f. The stale Update entry of a promise completed by the fixed node must not touch the pooled
        //      core: a stale canceled token used to write Canceled into it, so the next rental was born
        //      Canceled and ran on after its awaiter had already given up.
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            ConsumeThenCancelAsync(cts).Forget();
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);
            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);

            var next = ThreeNulls().WithCancellation(CancellationToken.None);
            Check(next.Status == NextTaskStatus.Pending,
                $"fixed wait: a stale entry must not poison the next rental (got {next.Status})");
            var pumps = PumpsToSettle(next);
            Check(pumps == 4, $"fixed wait: the next rental runs normally (got {pumps} pumps)");
            next.GetAwaiter().GetResult();
            CheckTrackerDrained("fixed wait: no pool poisoning and no tracker residue");
        }

        // 47g. The epoch guard's real target: a stale node from a canceled wait must not drive a *new*
        //      tenant that is parked on its own fixed wait. Without the epoch the stale node would resume
        //      the new coroutine one step early (two resumptions inside one fixed tick).
        {
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            var old = OneFixedTick().WithCancellation(cts.Token);
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);        // old parks, its node is queued
            cts.Cancel();
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);        // cancellation observed
            try { old.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }

            var phases = new List<HostLoop.Phase>();
            var next = RecordFixedResumptions(2, phases).WithCancellation(CancellationToken.None);
            Check(ReferenceEquals(old.SourceOrNull, next.SourceOrNull),
                "fixed wait: precondition - the canceled instance is re-rented");
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);        // next parks, its own node is queued
            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);   // stale node + current node both fire
            Check(phases.Count == 1 && phases[0] == HostLoop.Phase.FixedUpdate,
                $"fixed wait: a stale node must not resume the new tenant (got [{string.Join(", ", phases)}])");

            HostLoop.Pump(2);
            Check(phases.Count == 2, $"fixed wait: the new coroutine resumes once per fixed step (got {phases.Count})");
            next.GetAwaiter().GetResult();
            CheckTrackerDrained("fixed wait: the stale node and the new wait drain");
        }

        // 47h. A partial teardown that drops the fixed node (FixedUpdate cleared before its Run) must not
        //      strand the promise: the node returns to its pool and the wait degrades to the Update
        //      watchdog, so the coroutine resumes instead of hanging on a node that no longer exists.
        {
            MarkTrackerBaseline();
            var task = OneFixedTickForTeardown().WithCancellation(CancellationToken.None);
            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);          // parks on the fixed node

            var before = TaskPool.PooledCount;
            var dropped = PlayerLoopHelper.ClearTiming(PlayerLoopTiming.FixedUpdate);
            Check(dropped >= 1, $"fixed wait: the node is dropped by a partial clear (got {dropped})");
            Check(TaskPool.PooledCount == before + 1, "fixed wait: the dropped node returns to its pool");

            HostLoop.PumpOnly(HostLoop.Phase.Update, 1);          // the watchdog drives the degraded wait
            Check(task.Status == NextTaskStatus.Succeeded,
                $"fixed wait: a dropped node degrades to Update instead of hanging (got {task.Status})");
            task.GetAwaiter().GetResult();
            Check(TaskPool.PooledCount == before + 2, "fixed wait: the promise returns after the degraded resume");

            HostLoop.PumpOnly(HostLoop.Phase.FixedUpdate, 1);
            CheckTrackerDrained("fixed wait: the dropped node and the promise drain");
        }

        // 48. A yield instruction whose duration cannot be resolved fails loudly instead of silently
        //     mistiming: the coroutine faults with NotSupportedException.
        {
            var awaiter = AwaitUnknownInstruction().GetAwaiter();
            var pumps = 0;
            while (!awaiter.IsCompleted)
            {
                if (++pumps > MaxPumps) break;
                HostLoop.Pump();
            }
            Console.WriteLine($"       settled after {pumps} pump(s)");
            Exception fault = null;
            try { awaiter.GetResult(); }
            catch (Exception ex) { fault = ex; }
            Check(fault is NotSupportedException, $"an unresolvable yield instruction faults with NotSupportedException (got {fault?.GetType().Name ?? "none"})");
        }

        // 48b. `yield return` an AsyncOperation is a first-class coroutine yield in Unity, so the
        //      bridge has to drive it: ResourceRequest and UnityWebRequestAsyncOperation are the
        //      everyday async loads a migrated coroutine contains. It used to fall through to the
        //      "uninterpretable YieldInstruction" throw; the host could not see that because the stub
        //      derived AsyncOperation from Object instead of YieldInstruction.
        {
            var op = new AsyncOperation();
            var log = new List<string>();
            var awaiter = AwaitAsyncOperation(op, log).GetAwaiter();

            HostLoop.Pump(3);
            Check(!awaiter.IsCompleted && log.Count == 0,
                $"async op: waits while the operation runs (completed={awaiter.IsCompleted}, resumptions=[{string.Join(",", log)}])");

            op.Complete();
            HostLoop.Pump(1);
            Check(awaiter.IsCompleted, "async op: resumes on the tick after isDone");
            Check(log.Count == 1 && log[0] == "Update",
                $"async op: resumes once, in the Update phase (got [{string.Join(",", log)}])");
            Check(FaultOf(awaiter) == null,
                "async op: the coroutine succeeds instead of faulting with NotSupportedException");

            HostLoop.Pump(3);
            Check(log.Count == 1, $"async op: never resumes twice (got {log.Count} resumptions)");
        }
        {
            // An operation that is already done at yield time still costs one tick, like every other
            // yield instruction: the scheduler evaluates the yield at the next player-loop step.
            var op = new AsyncOperation { isDone = true };
            var log = new List<string>();
            var awaiter = AwaitAsyncOperation(op, log).GetAwaiter();
            var pumps = 0;
            while (!awaiter.IsCompleted && ++pumps <= MaxPumps) HostLoop.Pump();
            Check(pumps == 2 && log.Count == 1,
                $"async op: an already-finished operation costs one tick (got {pumps} pumps, {log.Count} resumptions)");
            Check(FaultOf(awaiter) == null, "async op: an already-finished operation does not fault");
        }
        {
            // ResourceRequest / UnityWebRequestAsyncOperation reach the same branch through their
            // AsyncOperation base; checking the subclass proves the discriminator is the base type.
            var request = new ResourceRequest { asset = new GameObject() };
            var log = new List<string>();
            var awaiter = AwaitAsyncOperation(request, log).GetAwaiter();
            HostLoop.Pump(2);
            Check(!awaiter.IsCompleted, "async op: a ResourceRequest is polled, not thrown at");
            request.Complete();
            HostLoop.Pump(1);
            Check(awaiter.IsCompleted && log.Count == 1, "async op: a ResourceRequest completes the coroutine");
            Check(FaultOf(awaiter) == null, "async op: the ResourceRequest coroutine succeeds");
        }
        {
            // The yield can appear inside a nested coroutine; the driver has to poll it there too.
            var op = new AsyncOperation();
            var resumptions = 0;
            var awaiter = NestedAsyncOperation(op, () => resumptions++).GetAwaiter();
            HostLoop.Pump(3);
            Check(!awaiter.IsCompleted && resumptions == 0, "async op: a nested yield waits too");
            op.Complete();
            HostLoop.Pump(1);
            Check(awaiter.IsCompleted && resumptions == 1,
                $"async op: a nested yield resumes exactly once (got {resumptions})");
            Check(FaultOf(awaiter) == null, "async op: the nested coroutine succeeds");
        }
        {
            // Cancellation while waiting on an operation ends the coroutine and runs its finally; the
            // operation itself belongs to the caller, so it is dropped, not aborted.
            MarkTrackerBaseline();
            using var cts = new CancellationTokenSource();
            var op = new AsyncOperation();
            var log = new List<string>();
            var task = AwaitAsyncOperationWithFinally(op, log).WithCancellation(cts.Token);
            HostLoop.Pump(2);
            cts.Cancel();
            PumpsToSettle(task);
            Check(task.Status == NextTaskStatus.Canceled, $"async op: cancellation while waiting (got {task.Status})");
            Check(log.Count == 1 && log[0] == "finally", "async op: cancellation runs the coroutine's finally");
            try { task.GetAwaiter().GetResult(); } catch (Exception) { }
            CheckTrackerDrained("async op: the canceled driver drains");
            op.Complete();
            HostLoop.Pump(2);
            Check(log.Count == 1, "async op: a canceled coroutine does not resume when the operation finishes");
        }

        // 49. Cancelling a nested coroutine unwinds the whole stack: every level is disposed, innermost
        //     first, so `finally` blocks run in the same order Unity runs them.
        {
            var log = new List<string>();
            var outer = new DisposableEnumerator("outer", 1, log, child: new DisposableEnumerator("inner", 100, log, child: null));
            using var cts = new CancellationTokenSource();
            var task = outer.WithCancellation(cts.Token);

            HostLoop.Pump(4); // let the stack push both levels
            Check(log.Count == 0, $"nothing is disposed while the coroutine runs (got {log.Count})");

            cts.Cancel();
            PumpsToSettle(task);
            Check(task.Status == NextTaskStatus.Canceled, $"a canceled nested coroutine is canceled (got {task.Status})");
            Check(log.Count == 2 && log[0] == "inner" && log[1] == "outer",
                $"the stack is disposed innermost first (got [{string.Join(", ", log)}])");
        }

        // 50. A nested coroutine that finishes on its own leaves no enumerator behind and succeeds.
        {
            var log = new List<string>();
            var outer = new DisposableEnumerator("outer", 2, log, child: new DisposableEnumerator("inner", 1, log, child: null));
            var task = outer.WithCancellation(CancellationToken.None);
            PumpsToSettle(task);
            Check(task.Status == NextTaskStatus.Succeeded, $"a nested coroutine that finishes succeeds (got {task.Status})");
            Check(log.Count == 0, "normal completion does not dispose the enumerators (only cancellation does)");
        }

        // 51. The stack is reset when the promise is reused from the pool: a later, unrelated coroutine
        //     must not inherit a previous tenant's pending wait.
        {
            for (var i = 0; i < 3; i++)
            {
                var first = PumpsUntilCompleted(WaitOneTenth());
                Check(first == 8, $"pooled reuse #{i} keeps the time wait (got {first})");
                var second = PumpsUntilCompleted(ThreeNulls());
                Check(second == 4, $"pooled reuse #{i} does not inherit a pending wait (got {second})");
            }
        }

        RunDestroyTokenSemantics();
        return failures;
    }

    // ---- destroy token ----

    static void RunDestroyTokenSemantics()
    {
        // 52. A token read from a live object is stable and active.
        {
            var go = new GameObject();
            var first = go.GetCancellationTokenOnDestroy();
            var second = go.GetCancellationTokenOnDestroy();
            Check(!first.IsCancellationRequested, "a live object's destroy token is active");
            Check(first == second, "the destroy token is stable across reads");
        }

        // 53. Reading the token *after* the object is destroyed must hand back a canceled token.
        //     Unity's fake-null makes `gameObject == null` true here, which used to throw
        //     ArgumentNullException — and a task started with the resurrected token then leaked.
        {
            var go = new GameObject();
            var token = go.GetCancellationTokenOnDestroy();
            go.SimulateDestroy();

            Check(token.IsCancellationRequested, "a token captured before destroy is canceled");

            var afterDestroy = default(CancellationToken);
            var threw = false;
            try { afterDestroy = go.GetCancellationTokenOnDestroy(); }
            catch (Exception ex) { threw = true; Console.WriteLine($"       threw {ex.GetType().Name}"); }
            Check(!threw, "reading the destroy token of a destroyed object does not throw");
            Check(afterDestroy.IsCancellationRequested, "the token read after destroy is already canceled");

            // A task started with it must not run: that is the leak this closes.
            var task = NextTask.DelayFrame(1, PlayerLoopTiming.Update, afterDestroy);
            PumpsToSettle(task);
            Check(task.Status == NextTaskStatus.Canceled, $"a task started after destroy is canceled (got {task.Status})");
        }

        // 54. Same for the Component overload, which must not touch `gameObject` on a dead component
        //     (the stub throws MissingReferenceException there, exactly like Unity).
        {
            var go = new GameObject();
            var behaviour = go.AddComponent<Behaviour>();
            var token = behaviour.GetCancellationTokenOnDestroy();
            Check(!token.IsCancellationRequested, "a live component's destroy token is active");

            go.SimulateDestroy();
            Check(token.IsCancellationRequested, "a component token is canceled when its object is destroyed");

            var threw = false;
            var afterDestroy = default(CancellationToken);
            try { afterDestroy = behaviour.GetCancellationTokenOnDestroy(); }
            catch (Exception ex) { threw = true; Console.WriteLine($"       threw {ex.GetType().Name}: {ex.Message}"); }
            Check(!threw, "reading a destroyed component's token does not throw");
            Check(afterDestroy.IsCancellationRequested, "the component token read after destroy is canceled");
        }

        // 55. A real null reference is still a programming error, not a silent canceled token.
        {
            var goThrew = false;
            try { ((GameObject)null).GetCancellationTokenOnDestroy(); }
            catch (ArgumentNullException) { goThrew = true; }
            Check(goThrew, "a null GameObject still throws ArgumentNullException");

            var componentThrew = false;
            try { ((Component)null).GetCancellationTokenOnDestroy(); }
            catch (ArgumentNullException) { componentThrew = true; }
            Check(componentThrew, "a null Component still throws ArgumentNullException");
        }

        // 56. Unity never calls Awake or OnDestroy on an object that was never activated. A token taken
        //     on such an object used to stay uncanceled forever: the destroy it waits for produces no
        //     callback. The loop must notice the fake-null transition and cancel through the same path.
        {
            var go = new GameObject();
            go.SetActive(false); // never activated: AddComponent will not call Awake
            var token = go.GetCancellationTokenOnDestroy();
            Check(!token.IsCancellationRequested, "a never-activated object's token starts active");

            go.SimulateDestroy();
            Check(!token.IsCancellationRequested,
                "destroy without OnDestroy does not cancel synchronously");

            HostLoop.Pump(1);
            Check(token.IsCancellationRequested,
                "the loop cancels the token after observing the fake null");

            var task = NextTask.DelayFrame(3, PlayerLoopTiming.Update, token);
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Canceled,
                $"a task started with the monitored token is canceled (got {task.Status})");
        }
    }

    // ---- bodies under test ----

    static IEnumerator ThreeNulls()
    {
        yield return null;
        yield return null;
        yield return null;
    }

    static IEnumerator OuterWithNested()
    {
        yield return null;
        yield return InnerThreeNulls();
        yield return null;
    }

    static IEnumerator OuterWithNestedMid()
    {
        yield return null;
        yield return MidLevel();
        yield return null;
    }

    static IEnumerator MidLevel()
    {
        yield return InnerThreeNulls();
    }

    static IEnumerator InnerThreeNulls()
    {
        yield return null;
        yield return null;
        yield return null;
    }

    static IEnumerator WaitOneTenth()
    {
        yield return new WaitForSeconds(0.1f);
    }

    static IEnumerator WaitRealtimeTenth()
    {
        yield return new WaitForSecondsRealtime(0.1f);
    }

    static IEnumerator AwaitCustom(CustomYieldInstruction instruction)
    {
        yield return instruction;
    }

    static IEnumerator RecordFixedResumptions(int steps, List<HostLoop.Phase> phases)
    {
        for (var i = 0; i < steps; i++)
        {
            yield return new WaitForFixedUpdate();
            phases.Add(HostLoop.CurrentPhase);
        }
    }

    static IEnumerator EndOfFrameResumptions(List<HostLoop.Phase> phases)
    {
        for (var i = 0; i < 2; i++)
        {
            yield return new WaitForEndOfFrame();
            phases.Add(HostLoop.CurrentPhase);
        }
    }

    /// <summary>The await half of the same instruction, driven from the same point in the frame.</summary>
    static async NextTask AwaitEndOfFrameResumptions(List<HostLoop.Phase> phases)
    {
        for (var i = 0; i < 2; i++)
        {
            await NextTask.WaitForEndOfFrame();
            phases.Add(HostLoop.CurrentPhase);
        }
    }

    static NextTask fixedThenNullsSecond;

    static async NextTaskVoid FixedThenNullsAsync()
    {
        await OneFixedTick();
        // Runs inline in the fixed phase; the previous promise is still registered on Update.
        fixedThenNullsSecond = ThreeNulls().WithCancellation(CancellationToken.None);
    }

    static async NextTaskVoid ConsumeThenCancelAsync(CancellationTokenSource cts)
    {
        await OneFixedTick().WithCancellation(cts.Token);
        cts.Cancel();
    }

    static IEnumerator OneFixedTick()
    {
        yield return new WaitForFixedUpdate();
    }

    static IEnumerator DisposableFixedWait(List<string> log)
    {
        try
        {
            yield return new WaitForFixedUpdate();
        }
        finally
        {
            log.Add("disposed");
        }
    }

    static IEnumerator FixedThenNull(List<string> phases)
    {
        yield return new WaitForFixedUpdate();
        phases.Add("after-fixed:" + HostLoop.CurrentPhase);
        yield return null;
        phases.Add("after-null:" + HostLoop.CurrentPhase);
    }

    static IEnumerator AwaitEndOfFrame()
    {
        yield return new WaitForEndOfFrame();
    }

    static IEnumerator AwaitFixedUpdate()
    {
        yield return new WaitForFixedUpdate();
    }

    static IEnumerator AwaitUnknownInstruction()
    {
        yield return new UnsupportedYieldInstruction();
    }

    static IEnumerator AwaitAsyncOperation(AsyncOperation operation, List<string> resumptions)
    {
        yield return operation;
        resumptions.Add(HostLoop.CurrentPhase.ToString());
    }

    static IEnumerator NestedAsyncOperation(AsyncOperation operation, Action onResumed)
    {
        yield return NestedAsyncOperationInner(operation, onResumed);
    }

    static IEnumerator NestedAsyncOperationInner(AsyncOperation operation, Action onResumed)
    {
        yield return operation;
        onResumed();
    }

    static IEnumerator AwaitAsyncOperationWithFinally(AsyncOperation operation, List<string> log)
    {
        try
        {
            yield return operation;
        }
        finally
        {
            log.Add("finally");
        }
    }

    /// <summary>Stand-in for an engine yield instruction we cannot interpret.</summary>
    sealed class UnsupportedYieldInstruction : YieldInstruction { }

    /// <summary>Custom instruction whose keepWaiting is true for the first <c>truPolls</c> polls.</summary>
    sealed class PollCountedYield : CustomYieldInstruction
    {
        readonly int truePolls;
        public int Polls { get; private set; }

        public PollCountedYield(int truPolls) => truePolls = truPolls;

        public override bool keepWaiting => ++Polls <= truePolls;
    }

    /// <summary>
    /// Coroutine double: runs its own frames, then its child's, and records Dispose order. Implements
    /// IDisposable because compiler-generated iterators do — that is how the bridge reaches `finally`.
    /// </summary>
    sealed class DisposableEnumerator : IEnumerator, IDisposable
    {
        readonly string name;
        readonly int frames;
        readonly List<string> log;
        readonly IEnumerator child;
        int step;
        bool childYielded;

        public DisposableEnumerator(string name, int frames, List<string> log, IEnumerator child)
        {
            this.name = name;
            this.frames = frames;
            this.log = log;
            this.child = child;
        }

        public object Current { get; private set; }

        // Runs its own `frames` null yields, then yields the child once, then finishes — the same shape
        // as a coroutine that awaits a nested coroutine.
        public bool MoveNext()
        {
            Current = null;
            if (step < frames) { step++; return true; }
            if (!childYielded && child != null) { childYielded = true; Current = child; return true; }
            return false;
        }

        public void Reset() { }

        public void Dispose() => log.Add(name);
    }
}
