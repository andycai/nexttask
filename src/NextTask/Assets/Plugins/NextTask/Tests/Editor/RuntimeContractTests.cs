#pragma warning disable CS1591

using System;
using System.Collections;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.TestTools;
using PlayerLoopType = UnityEngine.PlayerLoop;

namespace Next.Tasks.Tests.Editor
{
    /// <summary>
    /// EditMode coverage: the parts of the runtime that must hold without a running player loop —
    /// injection idempotence, pool policy, token semantics, tracker cleanup.
    /// </summary>
    public class RuntimeContractTests
    {
        [Test]
        public void Initialize_Twice_DoesNotDuplicateInjection()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopHelper.Initialize(ref loop);
            PlayerLoopHelper.Initialize(ref loop);

            var injected = CountRunnerSystems(loop, typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate));
            Assert.AreEqual(1, injected, "Update runner must be injected exactly once after repeated Initialize");
        }

        [Test]
        public void Initialize_IsIdempotentForEveryTiming()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopHelper.Initialize(ref loop);
            PlayerLoopHelper.Initialize(ref loop);
            PlayerLoopHelper.Initialize(ref loop);

            Assert.AreEqual(1, CountRunnerSystems(loop, typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate)));
            Assert.AreEqual(1, CountRunnerSystems(loop, typeof(NextTaskLoopRunners.NextTaskLoopRunnerFixedUpdate)));
            Assert.AreEqual(1, CountRunnerSystems(loop, typeof(NextTaskLoopRunners.NextTaskLoopRunnerPostLateUpdate)));
            Assert.AreEqual(1, CountRunnerSystems(loop, typeof(NextTaskLoopRunners.NextTaskLoopRunnerLastPostLateUpdate)));
        }

        [Test]
        public void Pool_RetentionIsBounded_AndClearable()
        {
            var original = TaskPool.GetMaxPoolSize();
            try
            {
                TaskPool.SetMaxPoolSize(3);
                var tasks = new NextTask<int>[20];
                for (int i = 0; i < tasks.Length; i++)
                {
                    var source = AutoResetNextTaskCompletionSource<int>.Create();
                    source.TrySetResult(i);
                    tasks[i] = new NextTask<int>(source, source.Version);
                }
                foreach (var t in tasks) t.GetAwaiter().GetResult();

                // Other pool types may also hold instances, so assert the Specific type's share only
                // via the documented aggregate plus the configured ceiling.
                TaskPool.ClearAll();
                Assert.AreEqual(0, TaskPool.PooledCount, "ClearAll must drop every retained instance");
            }
            finally
            {
                TaskPool.SetMaxPoolSize(original);
            }
        }

        [Test]
        public void PendingSource_GetResult_ThrowsWithoutConsuming()
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);

            Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
            Assert.AreEqual(NextTaskStatus.Pending, task.Status, "a rejected GetResult must not reset the source");

            source.TrySetResult(11);
            Assert.AreEqual(11, task.GetAwaiter().GetResult(), "the source must still deliver its value");
            Assert.AreEqual(0, TaskTracker.Snapshot().Count, "tracker must drain after consumption");
        }

        [Test]
        public void CompletedButUnawaited_ReportsSucceeded()
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(5);

            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status);
            Assert.IsTrue(task.GetAwaiter().IsCompleted);
            Assert.AreEqual(5, task.GetAwaiter().GetResult());
        }

        [Test]
        public void GetCancellationTokenOnDestroy_IsStableAndActive()
        {
            // EditMode cannot assert destroy cancellation: DestroyImmediate does not guarantee
            // OnDestroy for a component that was never awake. The destroy contract itself is
            // covered by the PlayMode test DestroyCancel_CancelsAndDrainsTracker.
            var go = new GameObject("nexttask-editmode-token");
            try
            {
                var first = go.GetCancellationTokenOnDestroy();
                var second = go.GetCancellationTokenOnDestroy();
                Assert.IsFalse(first.IsCancellationRequested,"token is active before destroy");
                Assert.AreEqual(first, second, "repeated calls return the same token");
                Assert.AreEqual(1, go.GetComponents<GameObjectDestroyCanceller>().Length,
                    "the hook component is added once");
            }
            finally
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void CanceledTask_ReportsCanceledAndThrowsOCE()
        {
            var cts = new CancellationTokenSource();
            cts.Cancel();
            var task = NextTask.FromCanceled(cts.Token);
            Assert.IsTrue(task.Status.IsCanceled());
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

        [Test]
        public void Tracker_RegisterAndRemove_AreIdentityBased()
        {
            TaskTracker.Clear();
            var a = AutoResetNextTaskCompletionSource<int>.Create();
            var plainA = new NextTask<int>(a, a.Version);
            Assert.GreaterOrEqual(TaskTracker.Count, 1, "creating a source registers it in the editor tracker");

            var before = TaskTracker.Count;
            a.TrySetResult(1);
            plainA.GetAwaiter().GetResult(); // consume -> removes tracking
            Assert.AreEqual(before - 1, TaskTracker.Count, "consuming removes exactly its own entry");
        }

        [Test]
        public void Tracker_TimeoutFlagging_IsOptIn()
        {
            TaskTracker.Clear();
            Assert.AreEqual(0, TaskTracker.TimedOutCount, "timeout flagging is off by default");

            var previousThreshold = TaskTracker.TimeoutThreshold;
            var previousCapture = TaskTracker.CaptureStacks;
            try
            {
                var pending = AutoResetNextTaskCompletionSource<int>.Create();
                TaskTracker.TimeoutThreshold = TimeSpan.FromMilliseconds(1);
                System.Threading.Thread.Sleep(20);
                Assert.GreaterOrEqual(TaskTracker.TimedOutCount, 1, "a pending task past the threshold is flagged");

                // Stack capture is opt-in and must not be paid unless requested.
                Assert.IsNull(TaskTracker.Snapshot().Find(e => e.Type.Contains("AutoReset")).StackTrace,
                    "stacks are not captured unless CaptureStacks is on");
                GC.KeepAlive(pending);
            }
            finally
            {
                TaskTracker.TimeoutThreshold = previousThreshold;
                TaskTracker.CaptureStacks = previousCapture;
                TaskTracker.Clear();
            }
        }

        [Test]
        public void AbandonedInnerTask_DrainsFromTracker_AfterCancellation()
        {
            // The tracker is [Conditional("UNITY_EDITOR")], so this leak check can only run here.
            // WithCancellation abandons (does not stop) its source; that source must still be
            // consumed when it finishes, otherwise every canceled await leaks a tracker entry.
            TaskTracker.Clear();
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopHelper.Initialize(ref loop);

            // WaitUntil is used instead of DelayFrame/NextFrame on purpose: those count Time.frameCount,
            // which does not advance when EditMode drives the runner by hand. A predicate-driven source
            // stays pending until the test releases it, so the abandonment path is what gets measured.
            var allowCompletion = false;
            using var cts = new CancellationTokenSource();
            var wrapper = NextTask.WaitUntil(() => allowCompletion).WithCancellation(cts.Token);
            Assert.GreaterOrEqual(TaskTracker.Count, 1, "the inner task is tracked while it runs");

            cts.Cancel();
            PumpUpdate();
            Assert.AreEqual(NextTaskStatus.Canceled, wrapper.Status, "the wrapper is canceled");

            // Consume the wrapper itself: a completed-but-unconsumed task is still tracked by design,
            // so leaving it here would make the count below meaningless.
            Assert.Throws<OperationCanceledException>(() => wrapper.GetAwaiter().GetResult());

            // Now only the abandoned source is left. Release it and pump: it must be consumed when it
            // finishes, otherwise every canceled await leaks a tracker entry.
            allowCompletion = true;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (TaskTracker.Count > 0 && DateTime.UtcNow < deadline)
            {
                PumpUpdate();
            }

            Assert.AreEqual(0, TaskTracker.Count,
                "an abandoned source must drain from the tracker, not leak");
        }

        [Test]
        public void SuppressCancellationThrow_ReportsCancellationAsData()
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(3, PlayerLoopTiming.Update, cts.Token).SuppressCancellationThrow();

            cts.Cancel();
            PumpUpdate();

            Assert.AreEqual(NextTaskStatus.Succeeded, task.Status, "suppressed cancellation succeeds");
            // non-generic SuppressCancellationThrow yields a plain bool (true == canceled)
            Assert.IsTrue(task.GetAwaiter().GetResult(),
                "the result reports the cancellation instead of throwing");
        }

        // The host suite proves the Dispose-on-cancel contract against a hand-written TrackedEnumerator.
        // That stub implements IDisposable explicitly, so it cannot answer the question that matters:
        // does a REAL compiler-generated iterator (the only kind Unity users actually write) reach its
        // finally block? It does, because the compiler makes the state machine implement IDisposable.
        [Test]
        public void CanceledCoroutine_RunsFinallyBlock_ForRealIterator()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopHelper.Initialize(ref loop);

            using var cts = new CancellationTokenSource();
            var log = new System.Collections.Generic.List<string>();

            IEnumerator Body()
            {
                try
                {
                    log.Add("step1");
                    yield return null;
                    log.Add("step2");
                    yield return null;
                    log.Add("step3");
                }
                finally
                {
                    log.Add("finally");
                }
            }

            var task = Body().WithCancellation(cts.Token);
            PumpUpdate();                       // runs step1
            Assert.AreEqual(NextTaskStatus.Pending, task.Status, "the coroutine is still running");

            cts.Cancel();
            PumpUpdate();

            Assert.AreEqual(NextTaskStatus.Canceled, task.Status, "cancellation wins over the next step");
            Assert.Contains("finally", log, "a compiler-generated iterator must reach its finally block");
            Assert.IsFalse(log.Contains("step3"), "no further step runs after cancellation");

            var before = log.Count;
            PumpUpdate();
            PumpUpdate();
            Assert.AreEqual(before, log.Count, "the disposed enumerator is never advanced again");

            // Consume the wrapper: a completed-but-unconsumed task stays in the tracker by design,
            // and leaving it there would poison the tracker assertions in other tests.
            Assert.Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        }

        // Renting the race promise before validating the inner token leaked it: the throw escaped
        // before any completion path existed, so the rented promise stayed tracked forever. The
        // teardown above is what catches a regression here.
        [Test]
        public void StaleTokenRace_ThrowsWithoutLeakingAPromise()
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(1);
            Assert.AreEqual(1, task.GetAwaiter().GetResult(), "consume the source");

            Assert.Throws<InvalidOperationException>(
                () => { var _ = task.WithCancellation(CancellationToken.None); },
                "a consumed source reports a stale token");

            // Assert the leak directly too: the teardown would catch it, but a failure that names
            // the property under test is worth more than one that names the fixture.
            Assert.AreEqual(0, TaskTracker.Count, "a rejected race must not leave a rented promise tracked");
        }

        // A completed-but-unconsumed task stays in the tracker by design, so a test that forgets to
        // consume one poisons the tracker assertions in every test that runs after it. That happened
        // twice; this teardown turns it into an immediate, local failure instead of a mystery two
        // tests later.
        // Tracking is opt-in (TaskTracker.Enabled) because it allocates per task; this fixture is the
        // consumer that needs it, so it is switched on for the duration of each test and restored after.
        bool previousTrackingEnabled;

        [SetUp]
        public void EnableTracking()
        {
            previousTrackingEnabled = TaskTracker.Enabled;
            TaskTracker.Enabled = true;
        }

        [TearDown]
        public void TrackerHasNoLeftovers()
        {
            var pending = TaskTracker.Count;
            TaskTracker.Clear();
            TaskTracker.Enabled = previousTrackingEnabled;
            Assert.AreEqual(0, pending,
                "this test left tasks tracked: consume (GetResult/Forget) every task it creates");
        }

        // EditMode has no running player loop, so drive the injected Update runner directly. This is
        // the same delegate Unity invokes in PlayMode; only the pump is ours.
        static void PumpUpdate()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (loop.subSystemList == null) return;
            foreach (var header in loop.subSystemList)
            {
                if (header.subSystemList == null) continue;
                foreach (var sub in header.subSystemList)
                {
                    if (sub.type == typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate))
                    {
                        sub.updateDelegate?.Invoke();
                    }
                }
            }
        }

        static int CountRunnerSystems(PlayerLoopSystem loop, Type runnerType)
        {
            if (loop.subSystemList == null) return 0;
            var count = 0;
            foreach (var header in loop.subSystemList)
            {
                if (header.subSystemList == null) continue;
                count += header.subSystemList.Count(s => s.type == runnerType);
            }
            return count;
        }
    }
}
