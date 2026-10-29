#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Next.Tasks
{
    /// <summary>
    /// A completion source the producer holds: the task may be awaited more than once, and the status
    /// stays readable after the first await. This is the shape a callback-based API needs (submit, then
    /// hand the task to whoever is interested), and it is deliberately the opposite trade from
    /// <see cref="AutoResetNextTaskCompletionSource{T}"/>: that one is pooled and single-consume, this one
    /// is a plain object that is never reset and never returned to a pool.
    ///
    /// <para>Why a separate type instead of a flag on the pooled one: a pooled source hands the same
    /// instance to the next tenant, so a stale reference to it — an event handler that was never
    /// unsubscribed, a UI button that fires twice — can complete whichever task rents it next. Here the
    /// instance is owned by the caller for its whole lifetime, so that class of aliasing cannot happen.</para>
    ///
    /// <para>Cost, stated plainly: registering a continuation allocates one gate object per source (only
    /// when somebody actually awaits), exactly like the reference behavior. Use the pooled source when a
    /// task is created and consumed inside the same flow and allocation matters.</para>
    /// </summary>
    public sealed class NextTaskCompletionSource : INextTaskSource
    {
        readonly NextTaskCompletionSource<AsyncUnit> inner = new NextTaskCompletionSource<AsyncUnit>();

        // 0 is the token every task from this source carries: the state is never reset, so there is
        // nothing for a version to protect against. See NextTaskCompletionSource<T>.GetStatus.
        public NextTask Task => new NextTask(inner, 0);

        public bool TrySetResult() => inner.TrySetResult(AsyncUnit.Default);

        /// <summary>An <see cref="OperationCanceledException"/> argument completes as Canceled, not Faulted.</summary>
        public bool TrySetException(Exception exception) => inner.TrySetException(exception);

        public bool TrySetCanceled(CancellationToken cancellationToken = default) =>
            inner.TrySetCanceled(cancellationToken);

        /// <summary>The current status. Readable before, during and after completion, any number of times.</summary>
        public NextTaskStatus Status => inner.Status;

        public NextTaskStatus GetStatus(short token) => inner.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => inner.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, short token) =>
            inner.OnCompleted(continuation, state, token);

        void INextTaskSource.GetResult(short token) => inner.GetResult(token);
    }

    /// <summary>
    /// Multi-consumer completion source (see the non-generic <see cref="NextTaskCompletionSource"/> for
    /// the contract). Every await gets the same result or the same exception instance, and
    /// <see cref="TrySetResult"/> / <see cref="TrySetException"/> / <see cref="TrySetCanceled"/> are
    /// idempotent: the first call wins, the rest return false.
    /// </summary>
    public sealed class NextTaskCompletionSource<T> : INextTaskSource<T>
    {
        int status; // (int)NextTaskStatus; 0 == Pending
        object error; // OperationCanceledException or ExceptionHolder
        CancellationToken cancellationToken;
        T result;

        // Consumed at least once. Guards the finalizer's "nobody ever looked at this failure" report,
        // which is the only thing that can turn an abandoned fault into something visible.
        bool handled;

        // Registration is the cold path of this type (a listener appears once per awaiter), and a
        // correct lock-free multi-registrant handshake is not worth the risk here. The gate is created
        // lazily so a source that completes before anyone awaits allocates nothing.
        object gate;
        Action<object> singleContinuation;
        object singleState;
        List<KeyValuePair<Action<object>, object>> extraContinuations;

        public NextTask<T> Task => new NextTask<T>(this, 0);

        public NextTaskStatus Status => (NextTaskStatus)Volatile.Read(ref status);

        public bool TrySetResult(T result)
        {
            var completed = TryClaim(NextTaskStatus.Succeeded);
            if (!completed) return false;
            this.result = result;
            Flush();
            return true;
        }

        public bool TrySetException(Exception exception)
        {
            if (exception == null) throw new ArgumentNullException(nameof(exception));

            // Same rule as NextTask.FromException and the reference implementation: a cancellation that
            // arrives as an exception is a cancellation, not a fault. Two shapes of "canceled" would
            // otherwise reach the caller depending on how the producer phrased it.
            if (exception is OperationCanceledException oce) return TrySetCanceled(oce.CancellationToken);

            var holder = new ExceptionHolder(ExceptionDispatchInfo.Capture(exception));
            if (!TryClaim(NextTaskStatus.Faulted)) return false;
            error = holder;
            Flush();
            return true;
        }

        public bool TrySetCanceled(CancellationToken cancellationToken = default)
        {
            if (!TryClaim(NextTaskStatus.Canceled)) return false;
            this.cancellationToken = cancellationToken;
            error = new OperationCanceledException(cancellationToken);
            Flush();
            return true;
        }

        // The claim has to be published before the payload for a polling consumer to be safe, but the
        // payload must be visible to a continuation that is flushed after it. Order: publish status,
        // write payload, then flush. A consumer reaching GetStatus concurrently may see Canceled before
        // the token field is written; it then blocks on the gate in GetResult, which is what Flush
        // releases. (Reported by the threading review as the visible-write concern.)
        bool TryClaim(NextTaskStatus target) =>
            Interlocked.CompareExchange(ref status, (int)target, (int)NextTaskStatus.Pending) ==
            (int)NextTaskStatus.Pending;

        void Flush()
        {
            var lockGate = gate;
            if (lockGate == null)
            {
                // Nobody ever registered: nothing to invoke.
                return;
            }

            Action<object> first;
            object firstState;
            List<KeyValuePair<Action<object>, object>> rest;

            lock (lockGate)
            {
                // Take the registrations out of the instance before invoking anything: a continuation is
                // allowed to touch this source again (await the same Task, read Status), and a
                // re-entrant registration must land on the completed fast path, not back in the list.
                first = singleContinuation;
                firstState = singleState;
                rest = extraContinuations;

                singleContinuation = null;
                singleState = null;
                extraContinuations = null;
            }

            if (first != null) Invoke(first, firstState);
            if (rest != null)
            {
                for (var i = 0; i < rest.Count; i++) Invoke(rest[i].Key, rest[i].Value);
            }
        }

        static void Invoke(Action<object> continuation, object state)
        {
            // A throwing continuation must not strand the other awaiters, and must not escape into the
            // producer's TrySet* call: the producer's job is to report completion, not to run user code.
            try
            {
                continuation(state);
            }
            catch (Exception ex)
            {
                NextTaskScheduler.PublishUnobservedTaskException(ex);
            }
        }

        public NextTaskStatus GetStatus(short token) => (NextTaskStatus)Volatile.Read(ref status);

        public NextTaskStatus UnsafeGetStatus() => (NextTaskStatus)Volatile.Read(ref status);

        public void OnCompleted(Action<object> continuation, object state, short token)
        {
            if (continuation == null) throw new ArgumentNullException(nameof(continuation));

            // A continuation registered after completion runs immediately, which is the same contract the
            // pooled core implements: whoever loses the registration race is invoked by the winner.
            if (Volatile.Read(ref status) != (int)NextTaskStatus.Pending)
            {
                continuation(state);
                return;
            }

            var lockGate = gate;
            if (lockGate == null)
            {
                var created = new object();
                lockGate = Interlocked.CompareExchange(ref gate, created, null) ?? created;
            }

            lock (lockGate)
            {
                if (status != (int)NextTaskStatus.Pending)
                {
                    // Completed while we were acquiring the lock (or before the first status read).
                    continuation(state);
                    return;
                }

                if (singleContinuation == null)
                {
                    singleContinuation = continuation;
                    singleState = state;
                }
                else
                {
                    if (extraContinuations == null)
                    {
                        extraContinuations = new List<KeyValuePair<Action<object>, object>>(2);
                    }
                    extraContinuations.Add(new KeyValuePair<Action<object>, object>(continuation, state));
                }
            }
        }

        public T GetResult(short token)
        {
            MarkHandled();
            ThrowIfFailed();
            return result;
        }

        void INextTaskSource.GetResult(short token) => GetResult(token);

        void MarkHandled()
        {
            if (handled) return;
            handled = true;
            // A fault that somebody consumed is not unobserved.
            GC.SuppressFinalize(this);
        }

        void ThrowIfFailed()
        {
            var current = (NextTaskStatus)Volatile.Read(ref status);
            if (current == NextTaskStatus.Pending)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
            if (current == NextTaskStatus.Canceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            if (current == NextTaskStatus.Faulted)
            {
                ((ExceptionHolder)error).GetException().Throw();
            }
        }

        /// <summary>
        /// A source that faulted or was canceled and was never awaited has no caller to hand the failure
        /// to. Publishing it is the difference between "a load silently never finished" and a log line;
        /// the pooled sources get the same treatment through their own pool-return path.
        /// </summary>
        ~NextTaskCompletionSource()
        {
            if (handled) return;

            var current = (NextTaskStatus)Volatile.Read(ref status);
            if (current == NextTaskStatus.Faulted && error is ExceptionHolder holder)
            {
                NextTaskScheduler.PublishUnobservedTaskException(holder.GetException().SourceException);
            }
            else if (current == NextTaskStatus.Canceled && error is OperationCanceledException oce)
            {
                NextTaskScheduler.PublishUnobservedTaskException(oce);
            }
        }
    }
}
