#pragma warning disable CS1591

using System;
using System.Collections;
using System.Threading;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Tasks.Tests
{
    /// <summary>
    /// Real-PlayerLoop tests. These deliberately run inside a Unity player loop (not a host stub),
    /// because the behaviour under test *is* the timing of the injected loop.
    /// </summary>
    public class PlayerLoopTimingTests
    {
        [UnityTest]
        public IEnumerator Yield_ContinuesOnNextUpdateNotSynchronously()
        {
            var before = Time.frameCount;
            var atAwait = -1;
            var after = -1;

            yield return RunAsync(async () =>
            {
                var task = AsyncProbe(f => atAwait = f);
                // Not completed on the frame it was created.
                Assert.AreEqual(NextTaskStatus.Pending, task.Status, "Yield must not complete synchronously");
                await task;
                after = Time.frameCount;
            });

            Assert.GreaterOrEqual(atAwait, before + 1, "continuation must run on a later frame");
            Assert.GreaterOrEqual(after, atAwait, "await must resume on or after the continuation frame");
        }

        [UnityTest]
        public IEnumerator NextFrame_RunsOncePerFrame()
        {
            var frames = 0;
            yield return RunAsync(async () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    await NextTask.NextFrame();
                    frames++;
                }
            });
            Assert.AreEqual(3, frames);
        }

        [UnityTest]
        public IEnumerator DelayFrame_RespectsFrameCount()
        {
            var start = Time.frameCount;
            var done = -1;
            yield return RunAsync(async () =>
            {
                await NextTask.DelayFrame(3);
                done = Time.frameCount;
            });
            Assert.GreaterOrEqual(done - start, 3, "DelayFrame(3) must span at least 3 frames");
        }

        [UnityTest]
        public IEnumerator Delay_RespectsGameTime()
        {
            // Delay accumulates Time.unscaledDeltaTime (game time), not wall-clock time. In batchmode
            // the loop runs far faster than realtime, so asserting on realtimeSinceStartup would be
            // asserting on the runner's frame pacing, not on the delay contract.
            float before = Time.unscaledTime;
            float elapsed = -1;
            yield return RunAsync(async () =>
            {
                await NextTask.Delay(TimeSpan.FromMilliseconds(50), ignoreTimeScale: true);
                elapsed = (Time.unscaledTime - before) * 1000f;
            });
            Assert.GreaterOrEqual(elapsed, 50f, $"Delay(50ms) must accumulate at least 50ms of game time (got {elapsed}ms)");
        }

        [UnityTest]
        public IEnumerator WaitForFixedUpdate_RunsInFixedUpdatePhase()
        {
            var phase = FixedUpdateProbe.MoveNextPhase;
            yield return RunAsync(async () =>
            {
                await NextTask.WaitForFixedUpdate();
                phase = FixedUpdateProbe.MoveNextPhase;
            });
            Assert.AreEqual(FixedUpdateProbe.Phase.FixedUpdate, phase,
                "WaitForFixedUpdate must resume inside FixedUpdate");
        }

        [UnityTest]
        public IEnumerator WaitForEndOfFrame_ResumesAfterUpdate()
        {
            // Documents the real behaviour of LastPostLateUpdate rather than asserting equivalence
            // with Unity's WaitForEndOfFrame; see docs/COMPATIBILITY.md for that open question.
            var resumed = false;
            yield return RunAsync(async () =>
            {
                await NextTask.WaitForEndOfFrame();
                resumed = true;
            });
            Assert.IsTrue(resumed, "WaitForEndOfFrame must resume");
        }

        [UnityTest]
        public IEnumerator DestroyCancel_CancelsAndDrainsTracker()
        {
            var go = new GameObject("nexttask-destroy");
            var token = go.GetCancellationTokenOnDestroy();
            var task = NextTask.DelayFrame(1000, PlayerLoopTiming.Update, token);

            UnityEngine.Object.Destroy(go);
            yield return null;

            CheckCanceled(task);
            yield return null;
            Assert.AreEqual(0, TaskTracker.Snapshot().Count, "tracker must be empty after destroy-cancel");

            // Reading the token again after destroy must keep reporting canceled, not hand back a
            // fresh active source. Asserted here because only PlayMode runs OnDestroy reliably.
            Assert.IsTrue(token.IsCancellationRequested, "re-reading the destroy token stays canceled");
        }

        [UnityTest]
        public IEnumerator DestroyToken_ReadAfterDestroyIsCanceledNotThrown()
        {
            // Unity's fake null makes `gameObject == null` true for a destroyed-but-referenced object.
            // Throwing ArgumentNullException there is what used to leak every task started after a
            // destroy; UniTask hands back an already-canceled token instead, and so do we.
            var go = new GameObject("nexttask-destroy-token");
            Assert.IsFalse(go.GetCancellationTokenOnDestroy().IsCancellationRequested, "token starts active");

            UnityEngine.Object.Destroy(go);
            yield return null;
            Assert.IsTrue(go == null, "Unity reports the destroyed object as null (fake null)");

            CancellationToken afterDestroy = default;
            Assert.DoesNotThrow(() => afterDestroy = go.GetCancellationTokenOnDestroy(),
                "reading the destroy token of a destroyed object must not throw");
            Assert.IsTrue(afterDestroy.IsCancellationRequested, "the token read after destroy is already canceled");

            var task = NextTask.DelayFrame(1, PlayerLoopTiming.Update, afterDestroy);
            yield return SettleOrFail(task, "destroy-canceled task");
            CheckCanceled(task);
        }

        [UnityTest]
        public IEnumerator Pooled_Reuse_KeepsValuesIsolated()
        {
            int first = -1, second = -1;
            yield return RunAsync(async () =>
            {
                first = await TypedDelay(1);
                second = await TypedDelay(2);
            });
            Assert.AreEqual(1, first);
            Assert.AreEqual(2, second);
        }

        [UnityTest]
        public IEnumerator WhenAll_FourAry_CompletesAndReturnsTuple()
        {
            var sum = -1;
            yield return RunAsync(async () =>
            {
                var (a, b, c, d) = await NextTask.WhenAll(TypedDelay(1), TypedDelay(2), TypedDelay(3), TypedDelay(4));
                sum = a + b + c + d;
            });
            Assert.AreEqual(10, sum);
        }

        [UnityTest]
        public IEnumerator PendingGetResult_DoesNotCorruptTheLiveTask()
        {
            var task = NextTask.DelayFrame(2);
            Assert.AreEqual(NextTaskStatus.Pending, task.Status, "fresh task is pending");

            // The pending GetResult must throw without consuming the task.
            Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult(),
                "GetResult on a pending task must throw");

            // Reading Status after the rejected GetResult must still work: the task is alive.
            Assert.AreEqual(NextTaskStatus.Pending, task.Status,
                "a rejected GetResult must not reset or pool the live promise");

            // Let the player loop complete it (still without consuming), then assert the terminal
            // Status is visible. Consuming happens afterwards, so the token is still valid here.
            yield return SettleOrFail(task, "pending-GetResult task");
            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status, "the task must still complete");

            // Consume exactly once. After this the source returns to the pool, so the old token is
            // intentionally stale — reading Status afterwards is expected to throw.
            yield return RunAsync(async () => await task);
            Assert.Throws<InvalidOperationException>(() => { var _ = task.Status; },
                "a consumed source reports a stale token");
        }

        // The AsyncOperation bridge was verified in the host suite against a stub whose isDone is a
        // plain field. This test uses a real UnityEngine.AsyncOperation (Resources.LoadAsync), because
        // the thing being tested is the polling of Unity's own completion flag.
        [UnityTest]
        public IEnumerator RealAsyncOperation_DeliversResult_EvenIfTokenFiresAfterCompletion()
        {
            using var cts = new CancellationTokenSource();
            var op = Resources.LoadAsync<Texture2D>("nexttask-tests/missing-texture");
            Assert.IsNotNull(op, "Resources.LoadAsync must return an operation for a missing path");

            var task = op.WithCancellation(cts.Token);

            var deadline = Time.realtimeSinceStartupAsDouble + SettleSecondsBudget;
            while (!op.isDone)
            {
                if (Time.realtimeSinceStartupAsDouble > deadline)
                    Assert.Fail($"Resources.LoadAsync stayed pending for {SettleSecondsBudget}s");
                yield return null;
            }
            cts.Cancel();                 // fires one tick after the operation finished
            yield return null;
            yield return null;

            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status,
                "a finished operation delivers its result instead of being canceled");
            Assert.IsNull(task.GetAwaiter().GetResult(),
                "the missing asset is reported as null, not as a cancellation");
        }

        // Cancelling a *still-running* real AsyncOperation is NOT covered here: this project has no
        // reliably slow asset to load under the test runner. The detach-and-tear-down path is covered
        // by the host stub only, and docs/COMPATIBILITY.md records that gap.
        [UnityTest]
        public IEnumerator RealCoroutine_DisposesOnCancel()
        {
            using var cts = new CancellationTokenSource();
            var ran = 0;
            var finallyRan = false;

            IEnumerator Body()
            {
                try
                {
                    for (var i = 0; i < 100; i++)
                    {
                        ran++;
                        yield return null;
                    }
                }
                finally
                {
                    finallyRan = true;
                }
            }

            var task = Body().WithCancellation(cts.Token);
            yield return null;
            yield return null;
            cts.Cancel();

            var deadline = Time.realtimeSinceStartup + 2f;
            while (task.Status == NextTaskStatus.Pending && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }

            Assert.AreEqual(NextTaskStatus.Canceled, task.Status, "the coroutine is canceled");
            Assert.IsTrue(finallyRan, "a compiler-generated iterator runs its finally block when disposed");
            var stepsAtCancel = ran;
            yield return null;
            yield return null;
            Assert.AreEqual(stepsAtCancel, ran, "a canceled coroutine is never advanced again");

            // Consume it: a completed-but-unconsumed task stays tracked by design.
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

        // Tracking is opt-in (TaskTracker.Enabled) because it allocates per task; this fixture is the
        // consumer that needs it. Without enabling it here the guard below would count zero forever.
        bool previousTrackingEnabled;

        [SetUp]
        public void EnableTracking()
        {
            previousTrackingEnabled = Next.Tasks.TaskTracker.Enabled;
            Next.Tasks.TaskTracker.Enabled = true;
        }

        // Same guard as the EditMode fixture: a test that leaves tasks tracked should name itself,
        // not break the test that happens to run next.
        [TearDown]
        public void TrackerHasNoLeftovers()
        {
            var pending = Next.Tasks.TaskTracker.Count;
            Next.Tasks.TaskTracker.Clear();
            Next.Tasks.TaskTracker.Enabled = previousTrackingEnabled;
            Assert.AreEqual(0, pending,
                "this test left tasks tracked: consume (GetResult/Forget) every task it creates");
        }

        // ---- helpers ----

        static async NextTask AsyncProbe(Action<int> onContinue)
        {
            await NextTask.Yield();
            onContinue(Time.frameCount);
        }

        static async NextTask<int> TypedDelay(int frames)
        {
            await NextTask.DelayFrame(frames);
            return frames;
        }

        static void CheckCanceled(NextTask task)
        {
            Assert.AreEqual(NextTaskStatus.Canceled, task.Status, "destroyed game object must cancel the task");
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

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

        /// <summary>Drives a NextTask to completion from inside a UnityTest coroutine.</summary>
        static IEnumerator RunAsync(Func<NextTask> body)
        {
            var task = body();
            yield return SettleOrFail(task, "task");
            task.GetAwaiter().GetResult();
        }

        /// <summary>Records which player-loop phase it last ran in.</summary>
        public static class FixedUpdateProbe
        {
            public enum Phase { None, FixedUpdate, Update }

            public static Phase MoveNextPhase;

            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
            static void Install()
            {
                var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
                var subs = loop.subSystemList;
                for (int i = 0; i < subs.Length; i++)
                {
                    if (subs[i].type == typeof(UnityEngine.PlayerLoop.FixedUpdate))
                    {
                        var inner = subs[i].subSystemList;
                        var tag = new UnityEngine.LowLevel.PlayerLoopSystem
                        {
                            type = typeof(FixedUpdateProbe),
                            updateDelegate = () => MoveNextPhase = Phase.FixedUpdate
                        };
                        var grown = new UnityEngine.LowLevel.PlayerLoopSystem[inner.Length + 1];
                        Array.Copy(inner, grown, inner.Length);
                        grown[inner.Length] = tag;
                        subs[i].subSystemList = grown;
                        loop.subSystemList = subs;
                        UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(loop);
                        return;
                    }
                }
            }
        }
    }
}
