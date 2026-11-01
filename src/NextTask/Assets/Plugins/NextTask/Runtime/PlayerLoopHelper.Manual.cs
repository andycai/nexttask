#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

#if NEXTTASK_NETCORE
using System;
using System.Threading;

namespace Next.Tasks
{
    // The manual build exists because a server has no Unity player loop: nothing calls into the library
    // once per frame unless the caller does. These two entry points are that contract - initialize once,
    // then pump from the thread that owns game state.
    public static partial class PlayerLoopHelper
    {
        /// <summary>
        /// Installs the four runners without a Unity player loop. Call once at startup, before creating
        /// any task; the first caller becomes the world thread (<see cref="IsMainThread"/> is true only
        /// there). Idempotent, and safe against two threads racing it: the first published array wins.
        /// </summary>
        public static void InitializeManual()
        {
            if (Volatile.Read(ref mainThreadId) == 0)
            {
                Interlocked.CompareExchange(ref mainThreadId, Thread.CurrentThread.ManagedThreadId, 0);
            }

            if (Volatile.Read(ref runners) != null) return;

            var created = new PlayerLoopRunner[RunnerCount];
            for (var i = 0; i < created.Length; i++)
            {
                created[i] = new PlayerLoopRunner((PlayerLoopTiming)i);
            }

            // Losing the race is benign: the winning array is already published, and nothing was queued
            // into this one (AddAction reads the field, so it could not see `created` before publication).
            if (Interlocked.CompareExchange(ref runners, created, null) != null) return;

            // Exceptions published before the runners existed were queued with a failed drain schedule.
            NextTaskScheduler.RetryPendingUnobserved();
        }

        /// <summary>
        /// Runs every timing once (Update, FixedUpdate, PostLateUpdate, LastPostLateUpdate) and then
        /// advances the frame number by one. One call is one frame: a task created before this pump does
        /// not complete in it, exactly like a task created during a Unity frame.
        /// </summary>
        public static void Pump()
        {
            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null) ThrowNotInitialized();

            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i]?.Run();
            }

            NextTaskClock.AdvanceFrame();
        }

        /// <summary>
        /// Runs one timing's queue without advancing the frame number. A caller that models FixedUpdate
        /// separately (a fixed-step tick inside a slower render tick) uses this; the frame-numbered waits
        /// (<c>NextFrame</c>, <c>DelayFrame</c>) only advance through <see cref="Pump()"/>.
        /// </summary>
        public static void Pump(PlayerLoopTiming timing)
        {
            var index = (int)timing;
            if (index < 0 || index >= RunnerCount) throw new ArgumentOutOfRangeException(nameof(timing));

            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null) ThrowNotInitialized();

            var runner = snapshot[index];
            if (runner == null) ThrowInvalidLoopTiming(timing);
            runner.Run();
        }

        /// <summary>One runner per <see cref="PlayerLoopTiming"/> value; also the array length.</summary>
        const int RunnerCount = 4;
    }
}
#endif
