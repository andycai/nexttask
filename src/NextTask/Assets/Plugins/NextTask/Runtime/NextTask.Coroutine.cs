#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Next.Tasks
{
    // Bridge for callers that live in coroutine land: [UnityTest] bodies and legacy StartCoroutine
    // code. The coroutine yields null until the task's continuation flips the flag; the continuation
    // runs on the player loop, which is the thread that resumes the coroutine.
    public readonly partial struct NextTask
    {
        /// <summary>
        /// Drives this task from a Unity coroutine. Exceptions are rethrown when the coroutine resumes,
        /// where Unity's coroutine machinery reports them. Stopping the coroutine early does not cancel
        /// the task; a fault that arrives after the stop cannot be rethrown, so it is published to
        /// <see cref="NextTaskScheduler.UnobservedTaskException"/> instead of being swallowed.
        /// (<see cref="Forget()"/> cannot observe the same instance: the coroutine already took over it.)
        /// </summary>
        public IEnumerator ToCoroutine() => CoroutineRunner.Run(this);
    }

    public readonly partial struct NextTask<T>
    {
        /// <summary>Drives this task from a Unity coroutine and discards its result (see <see cref="NextTask.ToCoroutine"/>).</summary>
        public IEnumerator ToCoroutine()
        {
            // AsNextTask() runs inside MoveNext, not at the call site, so a fault surfaces through the
            // coroutine host that is already running this enumerator.
            var inner = CoroutineRunner.Run(AsNextTask());
            while (inner.MoveNext()) yield return inner.Current;
        }
    }

    static class CoroutineRunner
    {
        public static IEnumerator Run(NextTask task)
        {
            // Completed now: GetResult runs inside the coroutine's first MoveNext, so a fault surfaces
            // through StartCoroutine instead of at the ToCoroutine() call site.
            return task.Status != NextTaskStatus.Pending ? Completed(task) : Wait(task);
        }

        static IEnumerator Completed(NextTask task)
        {
            task.GetAwaiter().GetResult();
            yield break;
        }

        static IEnumerator Wait(NextTask task)
        {
            var awaiter = task.GetAwaiter();
            ExceptionDispatchInfo error = null;
            var completed = 0;   // written only by the continuation, read by the coroutine
            var abandoned = 0;   // written by Dispose (or the coroutine ending), read by both

            awaiter.UnsafeOnCompleted(() =>
            {
                try
                {
                    awaiter.GetResult();
                }
                catch (OperationCanceledException)
                {
                    // Cancellation is not a fault; nothing to report even after a stop.
                }
                catch (Exception ex)
                {
                    // Claim the single delivery slot. A stop may already have taken it (abandoned, or
                    // the finally ran first), in which case no host is left to rethrow to.
                    var captured = ExceptionDispatchInfo.Capture(ex);
                    var stoppedBeforeClaim = Volatile.Read(ref abandoned) != 0;
#if NEXTTASK_TESTING
                    NextTaskCoroutineSeam.Run(NextTaskCoroutineSeam.BeforeClaim);
                    stoppedBeforeClaim = Volatile.Read(ref abandoned) != 0;
#endif
                    if (stoppedBeforeClaim)
                    {
                        NextTaskScheduler.PublishUnobservedTaskException(ex);
                    }
                    else if (Interlocked.CompareExchange(ref error, captured, null) != null)
                    {
                        NextTaskScheduler.PublishUnobservedTaskException(ex);
                    }
                    else
                    {
                        var stoppedAfterClaim = Volatile.Read(ref abandoned) != 0;
#if NEXTTASK_TESTING
                        NextTaskCoroutineSeam.Run(NextTaskCoroutineSeam.AfterClaim);
                        stoppedAfterClaim = Volatile.Read(ref abandoned) != 0;
#endif
                        if (stoppedAfterClaim &&
                            ReferenceEquals(Interlocked.Exchange(ref error, null), captured))
                        {
                            // The stop's finally ran between the first read and the store, so its
                            // exchange saw an empty slot. Take the captured fault back and report it here.
                            NextTaskScheduler.PublishUnobservedTaskException(ex);
                        }
                    }
                }

#if NEXTTASK_TESTING
                NextTaskCoroutineSeam.Run(NextTaskCoroutineSeam.BeforeDelivery);
#endif
                Volatile.Write(ref completed, 1);
            });

            try
            {
                while (Volatile.Read(ref completed) == 0) yield return null;
                var pending = Interlocked.Exchange(ref error, null);
                pending?.Throw();
            }
            finally
            {
                // The host disposes the enumerator on StopCoroutine. From here on the fault has no
                // rethrow target, so whichever side loses the race publishes it instead of dropping it.
                Volatile.Write(ref abandoned, 1);
#if NEXTTASK_TESTING
                NextTaskCoroutineSeam.Run(NextTaskCoroutineSeam.InStopBeforeExchange);
#endif
                var pending = Interlocked.Exchange(ref error, null);
                if (pending != null) NextTaskScheduler.PublishUnobservedTaskException(pending.SourceException);
            }
        }
    }
}

#if NEXTTASK_TESTING
    /// <summary>
    /// Test-only interleaving points for the stop/fault race in <see cref="CoroutineRunner"/>. A test
    /// parks here and disposes the enumerator (or lets the continuation run) on a single thread, so the
    /// window is exercised deterministically instead of by timing luck. Compiled out of shipping builds.
    /// Hooks are wrapped: a throwing hook must not be able to corrupt the delivery state it observes.
    /// </summary>
    static class NextTaskCoroutineSeam
    {
        /// <summary>Runs after the fault is captured and the first abandoned read, before the claim.</summary>
        internal static Action BeforeClaim;

        /// <summary>Runs after the claim succeeded, before the abandoned re-check.</summary>
        internal static Action AfterClaim;

        /// <summary>Runs after the delivery decision, before the completion flag is written.</summary>
        internal static Action BeforeDelivery;

        /// <summary>
        /// Runs in the stop path after the abandoned flag is set, before the fault slot is taken. A
        /// stop parked here lets the continuation take its fault back, which is the only way into that
        /// branch: a single-threaded stop always completes before the continuation re-checks.
        /// </summary>
        internal static Action InStopBeforeExchange;

        /// <summary>How many hooks threw. A hook that throws is swallowed, so without this a broken
        /// hook would silently stop observing the window it was installed for.</summary>
        internal static int Failures;

        internal static void Run(Action hook)
        {
            if (hook == null) return;
            try
            {
                hook.Invoke();
            }
            catch (Exception)
            {
                Failures++;
            }
        }
    }
#endif
