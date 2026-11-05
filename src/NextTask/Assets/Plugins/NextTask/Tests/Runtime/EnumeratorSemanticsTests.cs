#pragma warning disable CS1591

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Tasks.Tests
{
    /// <summary>
    /// Semantics of the coroutine bridge, checked against the engine rather than against our own
    /// expectations: each test measures what Unity's own coroutine does with the same body and
    /// compares. Frame counts are pinned with Time.captureDeltaTime so a batchmode run (where the
    /// per-frame delta is microseconds) cannot turn a time assertion into a frame-count lottery.
    /// </summary>
    public class EnumeratorSemanticsTests
    {
        const float FixedDelta = 1f / 60f;

        /// <summary>Our promise starts its first MoveNext on the tick after creation, while Unity starts a
        /// coroutine inside the frame it is started. Every comparison carries that one-frame offset.</summary>
        const int StartOffset = 1;

        [SetUp]
        public void PinDelta() => Time.captureDeltaTime = FixedDelta;

        [TearDown]
        public void RestoreDelta() => Time.captureDeltaTime = 0f;

        [UnityTest]
        public IEnumerator NestedCoroutine_IsDrivenToCompletion()
        {
            var unityFrames = -1;
            yield return MeasureUnityFrames(NestedBody(), f => unityFrames = f);

            var ourFrames = -1;
            yield return MeasureOurFrames(NestedBody(), f => ourFrames = f);

            Debug.Log($"MEASURED nested: unity={unityFrames} ours={ourFrames}");
            Assert.Greater(unityFrames, 3, "the body is genuinely more than three frames long");
            Assert.Greater(ourFrames, 3, "a nested coroutine must not be collapsed into a frame");
            Assert.AreEqual(unityFrames + StartOffset, ourFrames,
                $"nested coroutine frames: ours {ourFrames}, Unity {unityFrames}");
        }

        [UnityTest]
        public IEnumerator WaitForSeconds_WaitsForItsDuration()
        {
            // Proves the private m_Seconds reflection path works against the real type.
            var unityFrames = -1;
            yield return MeasureUnityFrames(WaitSecondsBody(), f => unityFrames = f);

            var ourFrames = -1;
            yield return MeasureOurFrames(WaitSecondsBody(), f => ourFrames = f);

            Debug.Log($"MEASURED waitforseconds(0.1): unity={unityFrames} ours={ourFrames}");
            Assert.Greater(unityFrames, 2, "the body is genuinely longer than three frames");
            Assert.Greater(ourFrames, 2, "a WaitForSeconds must not become a single frame");
            Assert.AreEqual(unityFrames + StartOffset, ourFrames,
                $"WaitForSeconds(0.1) frames: ours {ourFrames}, Unity {unityFrames}");
        }

        [UnityTest]
        public IEnumerator CustomYieldInstruction_IsPolledWhileKeepWaiting()
        {
            var polls = 0;
            var frames = -1;
            yield return MeasureOurFrames(WaitUntilBody(() => ++polls >= 3), f => frames = f);

            Assert.AreEqual(3, polls, "keepWaiting is polled once per frame until it turns false");
            Assert.GreaterOrEqual(frames, 3, "the coroutine waits for the instruction, not one frame");
        }

        [UnityTest]
        public IEnumerator WaitForEndOfFrame_ResumesWhereTheAwaitPathResumes()
        {
            // Unity's own coroutine never resumes from WaitForEndOfFrame in batchmode (no presentation), so
            // the reference is the other half of this library: `await NextTask.WaitForEndOfFrame()` is
            // defined as LastPostLateUpdate, i.e. later in the same frame. The bridge used to park one
            // Update tick for the same instruction, which resumed the coroutine a whole frame later — a
            // migrated screenshot coroutine captured a different frame than its await replacement.
            //
            // Measured from inside each body, from its own yield/await point: the question is exactly "does
            // the code after it run in the same frame", so the library's one-frame StartOffset (the
            // coroutine's first step is a tick later than an await registered inline) must not be counted.
            var coroutineFrames = -1;
            yield return MeasureOurFrames(EndOfFrameBodyAt(f => coroutineFrames = f), _ => { });

            var awaitFrames = -1;
            yield return MeasureAwaitFrames(EndOfFrameAwaitBody, f => awaitFrames = f);

            Debug.Log($"MEASURED end of frame: coroutine resumes after {coroutineFrames} frame(s),"
                + $" await path after {awaitFrames}");
            Assert.AreEqual(0, coroutineFrames,
                "yield return new WaitForEndOfFrame() must resume in the frame that yielded it");
            Assert.AreEqual(awaitFrames, coroutineFrames,
                $"the coroutine and the await path must resume at the same point ({coroutineFrames} vs {awaitFrames})");
        }

        [UnityTest]
        public IEnumerator PhaseMarkers_DoNotHangWithoutRendering()
        {
            // WaitForEndOfFrame never completes inside a batchmode coroutine; the bridge treats the
            // markers as "next tick", which must work with and without a renderer.
            var outer = -1;
            yield return MeasureOurFrames(EndOfFrameBody(), f => outer = f);
            Assert.GreaterOrEqual(outer, 1, "WaitForEndOfFrame resumes on a later frame");

            var fixedUpdate = -1;
            yield return MeasureOurFrames(FixedUpdateBody(), f => fixedUpdate = f);
            Assert.GreaterOrEqual(fixedUpdate, 1, "WaitForFixedUpdate resumes on a later frame");
        }

        [UnityTest]
        public IEnumerator WaitForFixedUpdate_FollowsTheFixedStepCadence()
        {
            // The same body through Unity's StartCoroutine and through our await must resume the same
            // number of times, once per fixed step (not once per rendered frame). The absolute fixed
            // times differ because the two runs start on different frames, so compare the cadence:
            // every consecutive resumption advances by exactly one fixed step.
            var unityTimes = new List<double>();
            yield return MeasureFixedTimes(unity: true, 6, unityTimes);

            var ourTimes = new List<double>();
            yield return MeasureFixedTimes(unity: false, 6, ourTimes);

            Debug.Log($"MEASURED fixed steps: unity={unityTimes.Count} ours={ourTimes.Count} " +
                      $"fixedDelta={Time.fixedDeltaTime}");
            Assert.AreEqual(6, unityTimes.Count, "Unity's coroutine resumed six times");
            Assert.AreEqual(unityTimes.Count, ourTimes.Count,
                "our coroutine must resume once per fixed step, not once per frame");
            // Without this the test could be non-discriminating: if frame delta and fixed delta were
            // equal, a frame-driven implementation would also produce six resumes one "step" apart.
            Assert.Greater(Math.Abs(Time.fixedDeltaTime - FixedDelta), 1e-6,
                "the test needs the frame delta and the fixed delta to differ");

            for (var i = 1; i < ourTimes.Count; i++)
            {
                var delta = ourTimes[i] - ourTimes[i - 1];
                var unityDelta = unityTimes[i] - unityTimes[i - 1];
                Assert.Greater(delta, 0.0, $"step {i} did not wait for a fixed update (delta {delta})");
                Assert.AreEqual(unityDelta, delta, 0.0005,
                    $"step {i} advanced {delta}, Unity advanced {unityDelta}");
            }
        }

        [UnityTest]
        public IEnumerator AwaitingCodeAfterAFixedEnd_ContinuesInTheFixedPhase()
        {
            // A coroutine that ends on a fixed wait completes in the FixedUpdate phase, so the awaiting
            // method continues there too (Unity's nested-coroutine behaviour). Time.inFixedTimeStep is
            // the engine's own answer to "am I in the fixed phase", so the assertion does not depend on
            // our ordering assumptions.
            var inFixed = -1;
            var task = EndsOnFixedAsync(() => inFixed = Time.inFixedTimeStep ? 1 : 0);
            yield return SettleOrFail(task, "fixed-end coroutine");
            task.GetAwaiter().GetResult();

            Debug.Log($"MEASURED await-after-fixed inFixedTimeStep={inFixed}");
            Assert.AreEqual(1, inFixed,
                "code after awaiting a coroutine that ends on a fixed wait runs in the fixed phase");
        }

        [UnityTest]
        public IEnumerator Cancellation_UnwindsTheNestedStack()
        {
            var log = new List<string>();
            var body = OuterWithFinally(log);
            using var cts = new CancellationTokenSource();
            var task = body.WithCancellation(cts.Token);

            for (var i = 0; i < 3; i++) yield return null;
            Assert.AreEqual(0, log.Count, "nothing is disposed while the coroutine runs");

            cts.Cancel();
            yield return SettleOrFail(task, "canceled nested coroutine");

            Assert.AreEqual(NextTaskStatus.Canceled, task.Status);
            CollectionAssert.AreEqual(new[] { "inner", "outer" }, log,
                "every level's finally runs, innermost first");
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

        [UnityTest]
        public IEnumerator CompletedCoroutine_RunsFinallyBlocks()
        {
            var log = new List<string>();
            var task = CompletedBody(log).WithCancellation(CancellationToken.None);
            yield return SettleOrFail(task, "completed coroutine");

            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status);
            Assert.AreEqual("done", string.Join(",", log), "a coroutine that ends still runs its finally block");
            task.GetAwaiter().GetResult();
        }

        [UnityTest]
        public IEnumerator AsyncOperation_YieldIsDrivenToCompletion()
        {
            // A migrated coroutine is full of `yield return Resources.LoadAsync(...)` /
            // `yield return request.SendWebRequest()`. Those are real AsyncOperations, and the bridge
            // used to throw NotSupportedException for them; this test runs the same body through the
            // bridge and pins the contract: wait for isDone, resume exactly once, after completion.
            var request = Resources.LoadAsync<TextAsset>("nexttask-async-probe");
            var resumptions = 0;
            var doneAtResume = false;
            var pendingAtYield = false;
            var frames = -1;

            yield return MeasureOurFrames(
                AsyncOperationBody(request, () => { resumptions++; doneAtResume = request.isDone; },
                    () => pendingAtYield = !request.isDone),
                f => frames = f);

            // A 13-byte TextAsset is often already loaded by the time our first MoveNext runs (one frame
            // after the request), so this run usually exercises the "already done" branch, not polling.
            // It therefore asserts only what holds for both branches; a frame-count branch here would be
            // flaky (isDone can flip between our first MoveNext and the next tick, which is a correct
            // implementation resuming one frame later). The continuous-polling branch is pinned
            // deterministically by the host suite, where the stub keeps the operation pending.
            Debug.Log($"MEASURED async operation: frames={frames} resumptions={resumptions} pendingAtYield={pendingAtYield}");
            Assert.AreEqual(1, resumptions, "yielding an AsyncOperation must resume exactly once");
            Assert.IsTrue(doneAtResume, "the coroutine resumes only after the operation reports isDone");
            Assert.GreaterOrEqual(frames, 2, "an AsyncOperation yield is not the yielding frame");
            Assert.IsNotNull(request.asset, "the loaded asset is available after the yield");
        }

        [UnityTest]
        public IEnumerator AsyncOperation_CancellationUnwindsTheCoroutine()
        {
            var request = Resources.LoadAsync<TextAsset>("nexttask-async-probe");
            var log = new List<string>();
            using var cts = new CancellationTokenSource();
            var task = AsyncOperationWithFinally(request, log).WithCancellation(cts.Token);

            // One frame first: a compiler iterator that has not started has no live try block, so
            // disposing it would (correctly) skip the finally. The coroutine must be parked on the
            // operation for this to test what it claims.
            yield return null;
            cts.Cancel();
            yield return SettleOrFail(task, "canceled async-operation coroutine");

            Assert.AreEqual(NextTaskStatus.Canceled, task.Status,
                "cancelling while parked on an AsyncOperation must still cancel the coroutine");
            CollectionAssert.AreEqual(new[] { "finally" }, log,
                "cancellation runs the coroutine's finally; the operation itself is the caller's");
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

        // ---- measurement helpers ----

        // Budget in real time, not frames: a 50 ms game-time delay can take far more than a few hundred
        // batchmode frames (each frame advances deltaTime by microseconds), so a frame-only budget fails
        // a legitimate wait on a fast, non-rendering loop. A real hang still fails within seconds.
        const int SettleFrameBudget = 100000;
        const double SettleSecondsBudget = 5.0;

        /// <summary>Wait for a task, but fail the test instead of hanging the whole run if it never settles.</summary>
        static IEnumerator SettleOrFail(NextTask task, string what)
        {
            var deadline = Time.realtimeSinceStartupAsDouble + SettleSecondsBudget;
            for (var frame = 0; frame < SettleFrameBudget; frame++)
            {
                if (task.Status != NextTaskStatus.Pending) yield break;
                if (Time.realtimeSinceStartupAsDouble > deadline)
                    Assert.Fail($"{what} stayed pending for {SettleSecondsBudget}s ({frame} frames)");
                yield return null;
            }
            Assert.Fail($"{what} stayed pending for {SettleFrameBudget} frames");
        }

        static IEnumerator MeasureUnityFrames(IEnumerator body, Action<int> report)
        {
            var host = new GameObject("coroutine-measure");
            try
            {
                var runner = host.AddComponent<CoroutineHost>();
                yield return null;
                var start = Time.frameCount;
                yield return runner.StartCoroutine(body);
                report(Time.frameCount - start);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        static IEnumerator MeasureOurFrames(IEnumerator body, Action<int> report)
        {
            yield return null;
            var start = Time.frameCount;
            var task = body.WithCancellation(CancellationToken.None);
            yield return SettleOrFail(task, "coroutine");
            report(Time.frameCount - start);
            task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Same start convention as <see cref="MeasureOurFrames"/>, for a body that is itself an await: the
        /// body measures its own frame distance, so both paths count from the frame the work was started in.
        /// </summary>
        static IEnumerator MeasureAwaitFrames(Func<Action<int>, NextTask> body, Action<int> report)
        {
            yield return null;
            var task = body(report);
            yield return SettleOrFail(task, "await");
            task.GetAwaiter().GetResult();
        }

        static IEnumerator MeasureFixedTimes(bool unity, int steps, List<double> times)
        {
            var body = FixedStepBody(steps, times);
            if (unity)
            {
                var host = new GameObject("fixed-step-measure");
                try
                {
                    var runner = host.AddComponent<CoroutineHost>();
                    yield return null;
                    yield return runner.StartCoroutine(body);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(host);
                }
            }
            else
            {
                yield return null;
                var task = body.WithCancellation(CancellationToken.None);
                yield return SettleOrFail(task, "fixed-step coroutine");
                task.GetAwaiter().GetResult();
            }
        }

        static async NextTask EndsOnFixedAsync(Action report)
        {
            await OneFixedStepBody();
            report();
        }

        static IEnumerator OneFixedStepBody()
        {
            yield return new WaitForFixedUpdate();
        }

        static IEnumerator FixedStepBody(int steps, List<double> times)
        {
            for (var i = 0; i < steps; i++)
            {
                yield return new WaitForFixedUpdate();
                times.Add(Time.fixedTimeAsDouble);
            }
        }

        /// <summary>Needs a MonoBehaviour: StartCoroutine lives on it, not on the test fixture.</summary>
        sealed class CoroutineHost : MonoBehaviour { }

        // ---- bodies ----

        static IEnumerator NestedBody()
        {
            yield return null;
            yield return InnerThreeFrames();
            yield return null;
        }

        static IEnumerator InnerThreeFrames()
        {
            yield return null;
            yield return null;
            yield return null;
        }

        static IEnumerator WaitSecondsBody()
        {
            yield return new WaitForSeconds(0.1f);
        }

        static IEnumerator WaitUntilBody(Func<bool> until)
        {
            yield return new WaitUntil(until);
        }

        static IEnumerator EndOfFrameBody()
        {
            yield return new WaitForEndOfFrame();
        }

        /// <summary>Reports how many frames passed between the yield and the resumption.</summary>
        static IEnumerator EndOfFrameBodyAt(Action<int> report)
        {
            var start = Time.frameCount;
            yield return new WaitForEndOfFrame();
            report(Time.frameCount - start);
        }

        /// <summary>The await half of the same Unity instruction; reports the frame it resumed on.</summary>
        static async NextTask EndOfFrameAwaitBody(Action<int> report)
        {
            var start = Time.frameCount;
            await NextTask.WaitForEndOfFrame();
            report(Time.frameCount - start);
        }

        static IEnumerator FixedUpdateBody()
        {
            yield return new WaitForFixedUpdate();
        }

        static IEnumerator AsyncOperationBody(AsyncOperation operation, Action onResumed, Action onYield)
        {
            onYield();
            yield return operation;
            onResumed();
        }

        static IEnumerator AsyncOperationWithFinally(AsyncOperation operation, List<string> log)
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

        static IEnumerator OuterWithFinally(List<string> log)
        {
            try
            {
                yield return InnerWithFinally(log);
            }
            finally
            {
                log.Add("outer");
            }
        }

        static IEnumerator InnerWithFinally(List<string> log)
        {
            try
            {
                while (true) yield return null;
            }
            finally
            {
                log.Add("inner");
            }
        }

        static IEnumerator CompletedBody(List<string> log)
        {
            try
            {
                yield return InnerThreeFrames();
            }
            finally
            {
                log.Add("done");
            }
        }
    }
}
