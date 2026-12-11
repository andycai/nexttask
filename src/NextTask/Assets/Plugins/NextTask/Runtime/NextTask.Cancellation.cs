#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Threading;
#if !NEXTTASK_NETCORE
using UnityEngine;
#endif

namespace Next.Tasks
{
    // Takes over a task that nobody is going to await. Registering here (instead of letting the
    // GC finalizer notice) makes the outcome deterministic: the pooled source is returned now,
    // the tracker stops reporting it, and a fault is routed through NextTaskScheduler at a known
    // time instead of "whenever a GC happens".
    //
    // The NextTask/NextTask<T> members built on this type are declared in the same file, further
    // down, in their own `partial struct` blocks — the convention this project uses in
    // NextTask.Delay.cs and NextTask.WhenAll.cs.
    internal sealed class ForgetState : ITaskPoolNode<ForgetState>
    {
        static TaskPool<ForgetState> pool;
        static int poolRegistered;

        ForgetState nextNode;
        public ref ForgetState NextNode => ref nextNode;

        INextTaskSource source;
        int token;
        Action<Exception> exceptionHandler;

        static readonly Action<object> InvokeContinuation = Continuation;

        static void EnsurePoolRegistered()
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        public static void Register(INextTaskSource source, int token)
            => Register(source, token, null);

        public static void Register(INextTaskSource source, int token, Action<Exception> exceptionHandler)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var state))
            {
                state = new ForgetState();
            }

            state.source = source;
            state.token = token;
            state.exceptionHandler = exceptionHandler;
            // Throws on a stale token exactly like a double await would, so a second take-over of the
            // same task can never silently consume somebody else's rented instance. The rented
            // state still has to go back to its pool on that path — the throw is expected, a leak is not.
            try
            {
                source.OnCompleted(InvokeContinuation, state, token);
            }
            catch
            {
                state.source = null;
                state.token = 0;
                state.exceptionHandler = null;
                pool.TryPush(state);
                throw;
            }
        }

        static void Continuation(object state)
        {
            var self = (ForgetState)state;
            var source = self.source;
            var token = self.token;
            var handler = self.exceptionHandler;

            self.source = null;
            self.token = 0;
            self.exceptionHandler = null;
            pool.TryPush(self);

            Consume(source, token, handler);
        }

        public static void Consume(INextTaskSource source, int token)
            => Consume(source, token, null);

        static void Consume(INextTaskSource source, int token, Action<Exception> exceptionHandler)
        {
            try
            {
                source.GetResult(token);
            }
            catch (OperationCanceledException)
            {
                // Cancellation is control flow, not a fault: neither the handler nor the sink sees it.
            }
            catch (Exception ex)
            {
                if (exceptionHandler == null)
                {
                    // Same routing as an exception nobody looked at: UnobservedTaskException, with
                    // OperationCanceledException filtered out by default.
                    NextTaskScheduler.PublishUnobservedTaskException(ex);
                    return;
                }

                try
                {
                    exceptionHandler(ex);
                }
                catch (Exception handlerError)
                {
                    // A throwing handler must not turn a delivered fault into a lost one.
                    NextTaskScheduler.PublishUnobservedTaskException(handlerError);
                }
            }
        }
    }

    // Declared per-file like NextTask.Delay.cs / NextTask.WhenAll.cs: this project keeps each
    // feature's own `partial struct` next to the code that implements it.
    public readonly partial struct NextTask
    {
        /// <summary>
        /// Take over a task nobody will await. Stops reporting it as pending once it finishes and
        /// routes a fault to <see cref="NextTaskScheduler.UnobservedTaskException"/>.
        /// </summary>
        public void Forget()
        {
            if (source == null) return; // default/completed: nothing to take over
            ForgetState.Register(source, token);
        }

        /// <summary>
        /// Take over a task nobody will await and route a fault to <paramref name="exceptionHandler"/>
        /// instead of <see cref="NextTaskScheduler.UnobservedTaskException"/>. Cancellation does not call
        /// the handler. A throwing handler is reported to the unobserved sink.
        /// </summary>
        public void Forget(Action<Exception> exceptionHandler)
        {
            if (exceptionHandler == null) throw new ArgumentNullException(nameof(exceptionHandler));
            if (source == null) return;
            ForgetState.Register(source, token, exceptionHandler);
        }
    }

    public readonly partial struct NextTask<T>
    {
        /// <summary>
        /// Take over a task nobody will await, discarding its result. Faults go to
        /// <see cref="NextTaskScheduler.UnobservedTaskException"/>.
        /// </summary>
        public void Forget()
        {
            if (source == null) return;
            ForgetState.Register(source, token);
        }

        /// <summary>
        /// Take over a task nobody will await, discarding its result and routing a fault to
        /// <paramref name="exceptionHandler"/> instead of the unobserved sink. Cancellation does not call
        /// the handler.
        /// </summary>
        public void Forget(Action<Exception> exceptionHandler)
        {
            if (exceptionHandler == null) throw new ArgumentNullException(nameof(exceptionHandler));
            if (source == null) return;
            ForgetState.Register(source, token, exceptionHandler);
        }
    }

    // Shared implementation for "wait for a source, but give up when a condition fires".
    // WithCancellation / Timeout / SuppressCancellationThrow are three configurations of the same
    // race, so they share one MoveNextCore: the semantics cannot drift apart.
    //
    // Ordering is deliberate and is the library's unified cancellation rule:
    //   1. an already-available result wins (never throw away data the source produced);
    //   2. otherwise the single abort condition decides — each flavour has exactly one (a token for
    //      WithCancellation, a deadline for Timeout), so "token before deadline" is not an ordering
    //      this code chooses; both are simply consulted in the order the fields exist.
    //
    // The inner source is kept as the non-generic INextTaskSource so the AsyncUnit flavours need no
    // adapter object: TResult alone decides the result shape.
    internal abstract class RacePromise<TSelf, TResult> : LoopPromise<TSelf, TResult>
        where TSelf : RacePromise<TSelf, TResult>, new()
    {
        protected INextTaskSource inner;
        protected int innerToken;
        protected CancellationToken abortToken;
        protected float timeoutSeconds = -1f; // < 0 == no deadline
        protected double timeoutDeadline;
        protected DelayType timeoutType;
        bool timeoutDeadlineInitialized;

        protected static TSelf RentRace()
        {
            var result = Rent();
            result.inner = null;
            result.innerToken = 0;
            result.abortToken = default;
            result.timeoutSeconds = -1f;
            result.timeoutDeadline = 0d;
            result.timeoutType = DelayType.Realtime;
            result.timeoutDeadlineInitialized = false;
            return result;
        }

        // Single entry point so every race flavour schedules and initialises identically.
        public static TSelf Create(INextTaskSource inner, int innerToken,
            CancellationToken abortToken, float timeoutSeconds, DelayType timeoutType,
            PlayerLoopTiming timing, out int token)
        {
            // Validate before renting. GetStatus throws "Token version mismatch" for a token whose
            // source has been consumed; doing that after RentRace() leaked the rented promise —
            // it was already tracked, and the throw escaped before any completion path existed.
            var innerStatus = inner.GetStatus(innerToken);

            var promise = RentRace();
            promise.inner = inner;
            promise.innerToken = innerToken;
            promise.abortToken = abortToken;
            promise.timeoutSeconds = timeoutSeconds;
            promise.timeoutType = timeoutType;
            // On the main thread the deadline is fixed at creation. A worker-created race initializes
            // it on the first PlayerLoop tick, because Unity clocks are main-thread APIs. Summing
            // Time.deltaTime would under-count a hitch and would never spend the budget while paused.
            if (timeoutSeconds >= 0f && NextTaskClock.CanReadNow)
            {
                promise.timeoutDeadline = NextTaskClock.Now(timeoutType) + timeoutSeconds;
                promise.timeoutDeadlineInitialized = true;
            }

            // An inner that is already finished completes the race right here. Scheduling it for the
            // next tick would hand the caller a Pending wrapper for a result it can already have.
            if (innerStatus == NextTaskStatus.Pending)
            {
                try
                {
                    PlayerLoopHelper.AddAction(timing, promise);
                }
                catch
                {
                    // AddAction validates loop ownership after the promise is rented and tracked.
                    // Return the untouched pending promise before surfacing the initialization error;
                    // otherwise a failed Timeout/WithCancellation leaks one tracker entry and one
                    // pooled object on every call made before PlayerLoopHelper.Initialize.
                    promise.ReturnToPool(promise.core.Version);
                    throw;
                }
            }
            else
            {
                promise.MoveNextCore();
            }

            token = promise.core.Version;
            return promise;
        }

        // Consumes the inner source (returning it to its pool) and shapes the result.
        protected abstract TResult FromInner(INextTaskSource source, int token);

        protected virtual void OnInnerCanceled(OperationCanceledException exception) =>
            core.TrySetCanceled(exception.CancellationToken);

        protected virtual void OnTokenCanceled() => core.TrySetCanceled(abortToken);

        protected virtual void OnTimedOut() =>
            core.TrySetException(new TimeoutException(
                $"The operation did not complete within {TimeSpan.FromSeconds(timeoutSeconds)}."));

        protected override bool MoveNextCore()
        {
            try
            {
                return StepRace();
            }
            catch (Exception ex)
            {
                // Reaching a source that has already been consumed (two races over one task) throws
                // "Token version mismatch". Left uncaught it escapes the runner and the wrapper stays
                // Pending forever — an await with no diagnostic at all. Surface it instead.
                // Do not abandon: the source now belongs to whoever consumed it.
                inner = null;
                core.TrySetException(ex);
                return false;
            }
        }

        bool StepRace()
        {
            // 1. the source already produced something: deliver it, whatever else is pending.
            if (inner != null)
            {
                var status = inner.GetStatus(innerToken);
                if (status != NextTaskStatus.Pending)
                {
                    FinishFromInner();
                    return false;
                }
            }

            // Unity clocks may only be read on the main thread. A race created from a worker starts
            // its timeout budget on the first PlayerLoop tick instead. This stays after the result
            // check so a completed inner can still win without touching Unity from a worker.
            if (timeoutSeconds >= 0f && !timeoutDeadlineInitialized)
            {
                timeoutDeadline = NextTaskClock.Now(timeoutType) + timeoutSeconds;
                timeoutDeadlineInitialized = true;
            }

            // 2. deadline on the configured clock (Realtime by default: a guard that stops ticking
            // while the game is paused is not a guard).
            if (timeoutSeconds >= 0f)
            {
                if (NextTaskClock.Now(timeoutType) >= timeoutDeadline)
                {
                    AbandonInner();
                    OnTimedOut();
                    return false;
                }
            }

            // 3. external cancellation.
            if (abortToken.IsCancellationRequested)
            {
                AbandonInner();
                OnTokenCanceled();
                return false;
            }

            return true;
        }

        void FinishFromInner()
        {
            var source = inner;
            var token = innerToken;
            inner = null; // consumed exactly once

            try
            {
                core.TrySetResult(FromInner(source, token));
            }
            catch (OperationCanceledException canceled)
            {
                OnInnerCanceled(canceled);
            }
            catch (Exception ex)
            {
                core.TrySetException(ex);
            }
        }

        // The inner task is still running and nobody will await it through this wrapper any more.
        // Hand it to the fire-and-forget path so it drains from the tracker and a later fault is
        // reported instead of silently disappearing.
        protected void AbandonInner()
        {
            var source = inner;
            var token = innerToken;
            inner = null;
            if (source != null) ForgetState.Register(source, token);
        }

        protected override void ResetState()
        {
            inner = null;
            innerToken = 0;
            abortToken = default;
            timeoutSeconds = -1f;
            timeoutDeadline = 0d;
            timeoutType = DelayType.Realtime;
            timeoutDeadlineInitialized = false;
            // Cleared for the same reason RaceToken is on the Unity promises: a rented instance must
            // never inherit the previous tenant's token.
            cancellationToken = default;
        }
    }

    internal sealed class CancellationPromise<T> : RacePromise<CancellationPromise<T>, T>
    {
        protected override T FromInner(INextTaskSource source, int token)
        {
            if (source is INextTaskSource<T> typed) return typed.GetResult(token);
            source.GetResult(token); // defensive: shape unknown, still consume
            return default;
        }
    }

    internal sealed class CancellationPromise : RacePromise<CancellationPromise, AsyncUnit>
    {
        protected override AsyncUnit FromInner(INextTaskSource source, int token)
        {
            source.GetResult(token);
            return AsyncUnit.Default;
        }
    }

    internal sealed class TimeoutPromise<T> : RacePromise<TimeoutPromise<T>, T>
    {
        protected override T FromInner(INextTaskSource source, int token)
        {
            if (source is INextTaskSource<T> typed) return typed.GetResult(token);
            source.GetResult(token);
            return default;
        }
    }

    internal sealed class TimeoutPromise : RacePromise<TimeoutPromise, AsyncUnit>
    {
        protected override AsyncUnit FromInner(INextTaskSource source, int token)
        {
            source.GetResult(token);
            return AsyncUnit.Default;
        }
    }

    internal sealed class SuppressCancellationPromise<T>
        : RacePromise<SuppressCancellationPromise<T>, (bool, T)>
    {
        protected override (bool, T) FromInner(INextTaskSource source, int token)
        {
            var typed = (INextTaskSource<T>)source;
            return (false, typed.GetResult(token));
        }

        protected override void OnInnerCanceled(OperationCanceledException exception) =>
            core.TrySetResult((true, default));

        protected override void OnTokenCanceled() => core.TrySetResult((true, default));
    }

    internal sealed class SuppressCancellationPromise
        : RacePromise<SuppressCancellationPromise, bool>
    {
        protected override bool FromInner(INextTaskSource source, int token)
        {
            source.GetResult(token);
            return false;
        }

        protected override void OnInnerCanceled(OperationCanceledException exception) =>
            core.TrySetResult(true);

        protected override void OnTokenCanceled() => core.TrySetResult(true);
    }

    internal sealed class TimeoutWithoutExceptionPromise<T>
        : RacePromise<TimeoutWithoutExceptionPromise<T>, (bool IsTimeout, T Result)>
    {
        protected override (bool, T) FromInner(INextTaskSource source, int token)
        {
            if (source is INextTaskSource<T> typed) return (false, typed.GetResult(token));
            source.GetResult(token); // defensive: shape unknown, still consume
            return (false, default);
        }

        // A timeout is a result, not a fault; the source is still abandoned by StepRace.
        protected override void OnTimedOut() => core.TrySetResult((true, default));
    }

    internal sealed class TimeoutWithoutExceptionPromise
        : RacePromise<TimeoutWithoutExceptionPromise, bool>
    {
        protected override bool FromInner(INextTaskSource source, int token)
        {
            source.GetResult(token);
            return false;
        }

        protected override void OnTimedOut() => core.TrySetResult(true);
    }

    // ---- public surface (D2/D3/D4) ----

    public readonly partial struct NextTask
    {
        /// <summary>
        /// Races this task against <paramref name="cancellationToken"/>. The returned task is canceled
        /// when the token fires; the source itself keeps running and is abandoned, not stopped.
        /// </summary>
        public NextTask WithCancellation(CancellationToken cancellationToken,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => WithCancellationCore(cancellationToken, timing);

        /// <summary>
        /// Alias of <see cref="WithCancellation(CancellationToken, PlayerLoopTiming)"/>. The name exists
        /// because a codebase migrating from UniTask spells it this way, and a rename per call site is a
        /// mechanical risk with no semantic payoff.
        /// </summary>
        public NextTask AttachExternalCancellation(CancellationToken cancellationToken,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => WithCancellationCore(cancellationToken, timing);

        NextTask WithCancellationCore(CancellationToken cancellationToken, PlayerLoopTiming timing)
        {
            if (source == null) return this; // already completed

            // No synchronous short-circuit for an already-canceled token, and no "not cancelable"
            // short-circuit either. Both were tried and removed, for reasons the suite pins down:
            //
            //   * a canceled token must not discard a source that already has a deliverable result
            //     (result-first ordering; Tests.Cancellation.cs "a finished source beats a pre-canceled token");
            //   * the wrapper is what registers the take-over of an abandoned source, so dropping it
            //     leaks the pooled instance until GC (test 41);
            //   * each race consumes its source, so two wrappers over one task is a misuse that has to
            //     fault rather than alias (test 43). Returning `this` for a non-cancelable token made
            //     exactly that mistake — both wrappers became the same task and both succeeded.
            //
            // The cost of going through Create is one rented promise and one player-loop tick per
            // cancellation wrap. That is a recorded finding, not something to fix by re-introducing a
            // fast path that the tests deliberately forbid.
            var promise = RacePromise<CancellationPromise, AsyncUnit>.Create(
                source, token, cancellationToken, -1f, DelayType.Realtime, timing, out var newToken);
            return new NextTask(promise, newToken);
        }

        /// <summary>
        /// Faults with <see cref="TimeoutException"/> when the task outlives <paramref name="timeout"/>.
        /// Measured on the realtime clock, so a paused game (or a hitch Unity clamps out of
        /// <c>Time.deltaTime</c>) still spends the budget; pass a <see cref="DelayType"/> to choose
        /// otherwise.
        /// </summary>
        public NextTask Timeout(TimeSpan timeout, PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(timeout, DelayType.Realtime, timing);

        public NextTask Timeout(TimeSpan timeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (timeout.TotalSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timeout));
            if (source == null) return this;

            var promise = RacePromise<TimeoutPromise, AsyncUnit>.Create(
                source, token, default, (float)timeout.TotalSeconds, delayType, timing, out var newToken);
            return new NextTask(promise, newToken);
        }

        public NextTask Timeout(int millisecondsTimeout, PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(TimeSpan.FromMilliseconds(millisecondsTimeout), DelayType.Realtime, timing);

        public NextTask Timeout(int millisecondsTimeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(TimeSpan.FromMilliseconds(millisecondsTimeout), delayType, timing);

        /// <summary>
        /// Like <see cref="Timeout(TimeSpan, PlayerLoopTiming)"/>, but a spent budget is data: the task
        /// succeeds with <c>true</c> instead of faulting with <see cref="TimeoutException"/>. The
        /// abandoned source is still drained. Faults and cancellation are not suppressed.
        /// </summary>
        public NextTask<bool> TimeoutWithoutException(TimeSpan timeout,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(timeout, DelayType.Realtime, timing);

        public NextTask<bool> TimeoutWithoutException(TimeSpan timeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (timeout.TotalSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timeout));
            if (source == null) return new NextTask<bool>(false);

            var promise = RacePromise<TimeoutWithoutExceptionPromise, bool>.Create(
                source, token, default, (float)timeout.TotalSeconds, delayType, timing, out var newToken);
            return new NextTask<bool>(promise, newToken);
        }

        public NextTask<bool> TimeoutWithoutException(int millisecondsTimeout,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(TimeSpan.FromMilliseconds(millisecondsTimeout), DelayType.Realtime, timing);

        public NextTask<bool> TimeoutWithoutException(int millisecondsTimeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(TimeSpan.FromMilliseconds(millisecondsTimeout), delayType, timing);

        /// <summary>
        /// Turns cancellation into a bool result (<c>true</c> == canceled) instead of an exception.
        /// Faults are not suppressed.
        /// </summary>
        public NextTask<bool> SuppressCancellationThrow(PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (source == null) return new NextTask<bool>(false);

            var promise = RacePromise<SuppressCancellationPromise, bool>.Create(
                source, token, default, -1f, DelayType.Realtime, timing, out var newToken);
            return new NextTask<bool>(promise, newToken);
        }
    }

    public readonly partial struct NextTask<T>
    {
        /// <summary>
        /// Races this task against <paramref name="cancellationToken"/>. The returned task is canceled
        /// when the token fires; the source itself keeps running and is abandoned, not stopped.
        /// </summary>
        public NextTask<T> WithCancellation(CancellationToken cancellationToken,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => WithCancellationCore(cancellationToken, timing);

        /// <summary>Alias of <see cref="WithCancellation(CancellationToken, PlayerLoopTiming)"/>.</summary>
        public NextTask<T> AttachExternalCancellation(CancellationToken cancellationToken,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => WithCancellationCore(cancellationToken, timing);

        NextTask<T> WithCancellationCore(CancellationToken cancellationToken, PlayerLoopTiming timing)
        {
            if (source == null) return this; // already completed

            // Same terms as the non-generic overload: no short-circuit, one ordering rule. See the
            // comment there for the three tests that forbid the fast path.
            var promise = RacePromise<CancellationPromise<T>, T>.Create(
                source, token, cancellationToken, -1f, DelayType.Realtime, timing, out var newToken);
            return new NextTask<T>(promise, newToken);
        }

        /// <summary>
        /// Faults with <see cref="TimeoutException"/> when the task outlives <paramref name="timeout"/>.
        /// Measured on the realtime clock; see the non-generic overload.
        /// </summary>
        public NextTask<T> Timeout(TimeSpan timeout, PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(timeout, DelayType.Realtime, timing);

        public NextTask<T> Timeout(TimeSpan timeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (timeout.TotalSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timeout));
            if (source == null) return this;

            var promise = RacePromise<TimeoutPromise<T>, T>.Create(
                source, token, default, (float)timeout.TotalSeconds, delayType, timing, out var newToken);
            return new NextTask<T>(promise, newToken);
        }

        public NextTask<T> Timeout(int millisecondsTimeout, PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(TimeSpan.FromMilliseconds(millisecondsTimeout), DelayType.Realtime, timing);

        public NextTask<T> Timeout(int millisecondsTimeout, DelayType delayType,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Timeout(TimeSpan.FromMilliseconds(millisecondsTimeout), delayType, timing);

        /// <summary>
        /// Like <see cref="Timeout(TimeSpan, PlayerLoopTiming)"/>, but a spent budget is data:
        /// <c>IsTimeout == true</c> with a default result, instead of a <see cref="TimeoutException"/>.
        /// </summary>
        public NextTask<(bool IsTimeout, T Result)> TimeoutWithoutException(TimeSpan timeout,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(timeout, DelayType.Realtime, timing);

        public NextTask<(bool IsTimeout, T Result)> TimeoutWithoutException(TimeSpan timeout,
            DelayType delayType, PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (timeout.TotalSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timeout));
            if (source == null) return new NextTask<(bool, T)>((false, result));

            var promise = RacePromise<TimeoutWithoutExceptionPromise<T>, (bool, T)>.Create(
                source, token, default, (float)timeout.TotalSeconds, delayType, timing, out var newToken);
            return new NextTask<(bool, T)>(promise, newToken);
        }

        public NextTask<(bool IsTimeout, T Result)> TimeoutWithoutException(int millisecondsTimeout,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(TimeSpan.FromMilliseconds(millisecondsTimeout), DelayType.Realtime, timing);

        public NextTask<(bool IsTimeout, T Result)> TimeoutWithoutException(int millisecondsTimeout,
            DelayType delayType, PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => TimeoutWithoutException(TimeSpan.FromMilliseconds(millisecondsTimeout), delayType, timing);

        /// <summary>
        /// Turns cancellation into <c>(IsCanceled, Result)</c> instead of an exception.
        /// Faults are not suppressed.
        /// </summary>
        public NextTask<(bool IsCanceled, T Result)> SuppressCancellationThrow(
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (source == null) return new NextTask<(bool, T)>((false, result));

            var promise = RacePromise<SuppressCancellationPromise<T>, (bool, T)>.Create(
                source, token, default, -1f, DelayType.Realtime, timing, out var newToken);
            return new NextTask<(bool, T)>(promise, newToken);
        }
    }


}
