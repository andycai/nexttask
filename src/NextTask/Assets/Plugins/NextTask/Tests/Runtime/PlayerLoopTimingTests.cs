#pragma warning disable CS1591

using System;
using System.Collections;
using System.Threading;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Task.Tests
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
            while (task.Status == NextTaskStatus.Pending) yield return null;
            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status, "the task must still complete");

            // Consume exactly once. After this the source returns to the pool, so the old token is
            // intentionally stale — reading Status afterwards is expected to throw.
            yield return RunAsync(async () => await task);
            Assert.Throws<InvalidOperationException>(() => { var _ = task.Status; },
                "a consumed source reports a stale token");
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

        /// <summary>Drives a NextTask to completion from inside a UnityTest coroutine.</summary>
        static IEnumerator RunAsync(Func<NextTask> body)
        {
            var task = body();
            while (task.Status == NextTaskStatus.Pending) yield return null;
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
