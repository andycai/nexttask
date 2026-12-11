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
            var completed = false;
            var abandoned = false;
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
                    if (Volatile.Read(ref abandoned))
                    {
                        // StepCoroutine's StopCoroutine disposes the enumerator, so there is no host left
                        // to rethrow to. Dropping the exception here is the one outcome a caller cannot
                        // detect; route it to the same sink an unawaited task would use.
                        NextTaskScheduler.PublishUnobservedTaskException(ex);
                    }
                    else
                    {
                        error = ExceptionDispatchInfo.Capture(ex);
                    }
                }
                completed = true;
            });

            try
            {
                while (!completed) yield return null;
                if (error != null)
                {
                    // Take it before throwing so the finally below does not also publish it.
                    var pending = error;
                    error = null;
                    pending.Throw();
                }
            }
            finally
            {
                Volatile.Write(ref abandoned, true);
                if (error != null)
                {
                    // Stopped after the fault arrived but before the coroutine resumed: the host that
                    // would have rethrown is gone, so report it instead of dropping it.
                    NextTaskScheduler.PublishUnobservedTaskException(error.SourceException);
                }
            }
        }
    }
}
