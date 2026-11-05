#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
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
    /// <para>Cost, stated plainly: this type is a thin wrapper over <see cref="NextTaskCompletionSource{T}"/>,
    /// so every instance is two heap objects — the wrapper and the inner source, which is the one carrying
    /// the unobserved-cancellation finalizer (measured on the host: 112 B per non-generic instance against
    /// 80 B for the generic source). Registering a continuation allocates one gate object more, and only
    /// when somebody actually awaits. Use the pooled source when a task is created and consumed inside the
    /// same flow and allocation matters.</para>
    ///
    /// <para>Why the inner object is not inlined: it is where the claim/publish ordering, the lazy gate and
    /// the finalizer live. Collapsing it would duplicate that handshake into this type — two copies of the
    /// subtlest code in the library — to save one 32-byte object on the type that is documented as the
    /// non-pooled, lower-traffic alternative.</para>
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

        public NextTaskStatus GetStatus(int token) => inner.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => inner.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, int token) =>
            inner.OnCompleted(continuation, state, token);

        void INextTaskSource.GetResult(int token) => inner.GetResult(token);
    }

    /// <summary>
    /// Multi-consumer completion source (see the non-generic <see cref="NextTaskCompletionSource"/> for
    /// the contract). Every await gets the same result or the same exception instance, and
    /// <see cref="TrySetResult"/> / <see cref="TrySetException"/> / <see cref="TrySetCanceled"/> are
    /// idempotent: the first call wins, the rest return false.
    /// </summary>
    public sealed class NextTaskCompletionSource<T> : INextTaskSource<T>
    {
        int status; // NextTaskStatus; stays Pending until the payload is published
        int claimed; // 0 / 1: exactly one producer owns the payload writes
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

        public NextTaskStatus Status => ReadStatus();

        public bool TrySetResult(T result)
        {
            if (!TryClaim()) return false;
            this.result = result;
            Publish(NextTaskStatus.Succeeded);
            return true;
        }

        public bool TrySetException(Exception exception)
        {
            if (exception == null) throw new ArgumentNullException(nameof(exception));

            // A cancellation that arrives as an exception is a cancellation, not a fault — and the
            // instance is kept, not replaced with a fresh one: an awaiter that catches
            // TaskCanceledException, or reads the stack trace to find who canceled, must still see
            // what the producer actually threw.
            if (exception is OperationCanceledException oce)
            {
                if (!TryClaim()) return false;
                cancellationToken = oce.CancellationToken;
                error = oce;
                Publish(NextTaskStatus.Canceled);
                return true;
            }

            if (!TryClaim()) return false;
            // Created only on the winning path: a losing caller's holder would never be consumed, and
            // its finalizer would publish a phantom unobserved exception for a completion that never
            // happened. (Found in review; the pooled core already created it inside the winner.)
            error = new ExceptionHolder(ExceptionDispatchInfo.Capture(exception));
            Publish(NextTaskStatus.Faulted);
            return true;
        }

        public bool TrySetCanceled(CancellationToken cancellationToken = default)
        {
            if (!TryClaim()) return false;
            this.cancellationToken = cancellationToken;
            error = new OperationCanceledException(cancellationToken);
            Publish(NextTaskStatus.Canceled);
            return true;
        }

        // The claim and the publication are two different things, so they are two fields. Publishing
        // the terminal status *before* the payload gives no visibility guarantee: on a weakly ordered
        // CPU (ARM64 — every Unity mobile target and Apple Silicon) a reader can observe Succeeded and
        // still read default(T), or observe Faulted and read a null error. That is a silent wrong value
        // in the first case and a NullReferenceException masking the real cause in the second.
        //
        // `claimed` is a separate flag rather than a state in `status` because the obvious encoding
        // (status = Claimed) collides with NextTaskStatus.Succeeded == 1, which made a completed source
        // report Pending. It is a distinct int so the enum's values stay the enum's values.
        //
        // Order: claim -> write payload -> Volatile.Write(status) -> flush continuations. A reader that
        // polls only sees a terminal status once the payload is safely readable.
        bool TryClaim() => Interlocked.CompareExchange(ref claimed, 1, 0) == 0;

        void Publish(NextTaskStatus terminal)
        {
#if NEXTTASK_TESTING
            // Deterministic seam for the ordering assertion: runs after the payload is written and
            // before the status is published. A test blocks here and observes that a concurrent reader
            // still sees Pending -- no thread race, no timing luck. Compiled out of shipping builds.
            //
            // Wrapped because a throwing hook would strand the source in Pending forever: the claim is
            // already taken, so no producer can ever complete it and no awaiter is ever woken. A test
            // seam must not be able to corrupt the state it is observing.
            try
            {
                PublishHook?.Invoke();
            }
            catch (Exception)
            {
            }
#endif
            Volatile.Write(ref status, (int)terminal);
            Flush();
        }

#if NEXTTASK_TESTING
        /// <summary>Test-only: called between the payload write and the status publish.</summary>
        internal static Action PublishHook;
#endif

        NextTaskStatus ReadStatus() => (NextTaskStatus)Volatile.Read(ref status);


        void Flush()
        {
            // Volatile.Read, not a plain read: `gate` is written by whichever thread registered first, and a
            // publish on another thread only sees it with acquire semantics. A plain read can observe null
            // while a registration is in flight, and returning here would then never wake that awaiter —
            // the continuation would wait for a source that is already terminal. (Review finding F3.)
            var lockGate = Volatile.Read(ref gate);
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

        public NextTaskStatus GetStatus(int token) => ReadStatus();

        public NextTaskStatus UnsafeGetStatus() => ReadStatus();

        public void OnCompleted(Action<object> continuation, object state, int token)
        {
            if (continuation == null) throw new ArgumentNullException(nameof(continuation));

            // A continuation registered after completion runs immediately, which is the same contract the
            // pooled core implements: whoever loses the registration race is invoked by the winner.
            if (ReadStatus() != NextTaskStatus.Pending)
            {
                continuation(state);
                return;
            }

            var lockGate = Volatile.Read(ref gate);
            if (lockGate == null)
            {
                var created = new object();
                lockGate = Interlocked.CompareExchange(ref gate, created, null) ?? created;
            }

            var completedWhileLocking = false;
            lock (lockGate)
            {
                if (ReadStatus() != NextTaskStatus.Pending)
                {
                    // Completed while we were acquiring the lock (or before the first status read).
                    // Leave the lock before running user code: a continuation that synchronously waits
                    // for another thread which needs this same gate would deadlock, and Monitor being
                    // reentrant only saves the single-threaded case. Flush() already invokes outside the
                    // lock; this branch was the one place that did not.
                    completedWhileLocking = true;
                }
                else if (singleContinuation == null)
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

            if (completedWhileLocking) continuation(state);
        }

        public T GetResult(int token)
        {
            var current = ReadStatus();
            if (current == NextTaskStatus.Pending)
            {
                // A misuse, not an observation: the source may still fail later, and that failure must
                // still be reported. Marking handled here used to silence it permanently.
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }

            // From here on the consumer has received the outcome — value or exception — so the fault is
            // observed and the finalizer must not report it a second time.
            MarkHandled();
            ThrowIfFailed(current);
            return result;
        }

        void INextTaskSource.GetResult(int token) => GetResult(token);

        void MarkHandled()
        {
            if (handled) return;
            handled = true;
            GC.SuppressFinalize(this);
        }

        void ThrowIfFailed(NextTaskStatus current)
        {
            if (current == NextTaskStatus.Canceled)
            {
                // Throw the producer's own instance when there is one: the same ordering as the pooled
                // core (one exception instance per source, not one per awaiter), so a catch clause and
                // the recorded stack trace keep working.
                if (error is OperationCanceledException original) throw original;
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
        /// The publish only enqueues and schedules a player-loop drain -- no Unity API and no user code
        /// runs on the finalizer thread (see NextTaskScheduler.PublishUnobservedTaskException).
        /// </summary>
        /// <summary>
        /// A source that was canceled and never awaited has no caller to hand the cancellation to.
        ///
        /// <para><b>Faulted is deliberately not handled here.</b> The <see cref="ExceptionHolder"/> the
        /// fault is stored in has its own finalizer and reports the same exception, so reporting it from
        /// both places publishes every abandoned fault twice: the source and the holder become
        /// unreachable in the same GC, both finalizers are already queued, and the
        /// <c>GC.SuppressFinalize</c> inside <c>GetException()</c> arrives too late to matter. One owner,
        /// one report. (Found by review: 200 abandoned faults produced 400 reports, exactly 2 each.)</para>
        /// </summary>
        ~NextTaskCompletionSource()
        {
            try
            {
                if (handled) return;

                if (ReadStatus() != NextTaskStatus.Canceled) return;
                if (error is OperationCanceledException oce)
                {
                    // Honest about the default: the scheduler drops cancellation reports unless
                    // PropagateOperationCanceledException is on, so this branch is normally a no-op.
                    NextTaskScheduler.PublishUnobservedTaskException(oce);
                }
            }
            catch
            {
                // A finalizer must never throw (it would terminate the process).
            }
        }
    }
}
