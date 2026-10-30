#pragma warning disable CS1591

using System.Collections;
using System.Threading;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Tasks.Tests
{
    /// <summary>
    /// The two places where code leaves the main thread: SwitchToThreadPool / RunOnThreadPool, and the
    /// hop back through SwitchToMainThread. The host suite pins the same behaviour; this run proves the
    /// player loop (not a stub) drives the return hop.
    /// </summary>
    public class ThreadingTests
    {
        static int workerThread;
        static int continuationThread;
        static int poolThread;
        static int backThread;
        static bool roundTripDone;

        static async NextTaskVoid WorkerAsync()
        {
            workerThread = Thread.CurrentThread.ManagedThreadId;
            await NextTask.SwitchToMainThread();
            continuationThread = Thread.CurrentThread.ManagedThreadId;
        }

        static async NextTaskVoid RoundTripAsync()
        {
            await NextTask.SwitchToThreadPool();
            poolThread = Thread.CurrentThread.ManagedThreadId;
            await NextTask.SwitchToMainThread();
            backThread = Thread.CurrentThread.ManagedThreadId;
            roundTripDone = true;
        }

        /// <summary>
        /// Yield until <paramref name="condition"/> holds, bounded by <b>real time</b> rather than a frame
        /// count. Batch mode runs frames with no vsync, so 300 frames can elapse in a few milliseconds —
        /// far less time than a thread-pool hop needs. Measured before this helper: the round-trip case
        /// failed about half the runs (1 of 2, then 1 of 2) under -batchmode -nographics while passing in
        /// the editor. The bound has to be the thing the wait actually depends on.
        /// </summary>
        static IEnumerator YieldUntil(System.Func<bool> condition, float seconds = 15f)
        {
            var deadline = Time.realtimeSinceStartup + seconds;
            while (!condition() && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator SwitchToMainThread_FromAWorker_ResumesOnTheMainThread()
        {
            workerThread = continuationThread = -1;
            var worker = new Thread(() => WorkerAsync().Forget());
            worker.Start();
            worker.Join();

            Assert.AreNotEqual(PlayerLoopHelper.MainThreadId, workerThread,
                "the async method starts on the worker thread");
            yield return YieldUntil(() => continuationThread >= 0);

            Assert.AreEqual(PlayerLoopHelper.MainThreadId, continuationThread,
                "SwitchToMainThread resumes on the Unity main thread");
        }

        [UnityTest]
        public IEnumerator SwitchToThreadPool_AndBack_KeepsBothHops()
        {
            poolThread = backThread = -1;
            roundTripDone = false;
            RoundTripAsync().Forget();

            yield return YieldUntil(() => roundTripDone);

            Assert.IsTrue(roundTripDone, "the round trip completed");
            Assert.AreNotEqual(PlayerLoopHelper.MainThreadId, poolThread,
                "SwitchToThreadPool continues off the main thread");
            Assert.AreEqual(PlayerLoopHelper.MainThreadId, backThread,
                "SwitchToMainThread brings it back to the main thread");
        }
    }
}
