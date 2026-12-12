#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Next.Tasks
{
    public enum NextTaskStatus
    {
        Pending = 0,
        Succeeded = 1,
        Faulted = 2,
        Canceled = 3
    }

    public static class NextTaskStatusExtensions
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsCompleted(this NextTaskStatus status) => status != NextTaskStatus.Pending;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsCompletedSuccessfully(this NextTaskStatus status) => status == NextTaskStatus.Succeeded;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsCanceled(this NextTaskStatus status) => status == NextTaskStatus.Canceled;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFaulted(this NextTaskStatus status) => status == NextTaskStatus.Faulted;
    }

    // IValueTaskSource pattern: source carries an int version token; every await goes
    // through the token so double-await / stale-await throws instead of reading dirty state.
    public interface INextTaskSource
    {
        NextTaskStatus GetStatus(int token);
        NextTaskStatus UnsafeGetStatus();
        void OnCompleted(Action<object> continuation, object state, int token);
        void GetResult(int token);
    }

    public interface INextTaskSource<out T> : INextTaskSource
    {
        new T GetResult(int token);
    }

    internal static class AwaiterActions
    {
        internal static readonly Action<object> InvokeContinuationDelegate = Continuation;

        [DebuggerHidden]
        static void Continuation(object state)
        {
            ((Action)state).Invoke();
        }
    }

    public readonly struct AsyncUnit
    {
        public static readonly AsyncUnit Default = default;
    }

    internal sealed class ExceptionHolder
    {
        ExceptionDispatchInfo exception;
        bool calledGet;

        public ExceptionHolder(ExceptionDispatchInfo exception)
        {
            this.exception = exception;
        }

        public ExceptionDispatchInfo GetException()
        {
            if (!calledGet)
            {
                calledGet = true;
                GC.SuppressFinalize(this);
            }
            return exception;
        }

        ~ExceptionHolder()
        {
            if (!calledGet)
            {
                NextTaskScheduler.PublishUnobservedTaskException(exception.SourceException);
            }
        }
    }

    /// <summary>
    /// What a combination does with a child that faults (or is canceled) after the aggregate has
    /// already settled and nobody is left to await it. `Ignore` keeps the historical behaviour: no
    /// counting, no queueing, no allocation (the consumption itself already costs one extra
    /// <c>GetStatus</c> so that a stale handle stays silent); `Count` only maintains counters;
    /// `Publish` also routes the fault to <see cref="NextTaskScheduler.UnobservedTaskException"/>.
    /// </summary>
    public enum LoserFaultPolicy
    {
        /// <summary>Drop it: no counters, no queue, no allocation. The default (historical behaviour).</summary>
        Ignore = 0,
        /// <summary>Count it (and its type); never publish.</summary>
        Count = 1,
        /// <summary>Count it and publish it through the unobserved-exception hub.</summary>
        Publish = 2,
    }

    // No TaskScheduler; only handles unobserved exceptions.
    public static class NextTaskScheduler
    {
        public static event Action<Exception> UnobservedTaskException;

        public static bool PropagateOperationCanceledException = false;

        static int loserFaultPolicy;

        /// <summary>
        /// How a settled combination treats a child that fails afterwards (a losing <c>WhenAny</c>
        /// branch, a sibling of a faulted <c>WhenAll</c>). Default <see cref="LoserFaultPolicy.Ignore"/>,
        /// which keeps the historical silence.
        /// </summary>
        /// <remarks>
        /// Read on whichever thread completes the child, so it is stored volatile. Set it once during
        /// startup (main thread); changing it mid-flight is allowed but visible with a delay.
        /// </remarks>
        public static LoserFaultPolicy LoserFaultPolicy
        {
            get => (LoserFaultPolicy)Volatile.Read(ref loserFaultPolicy);
            set => Volatile.Write(ref loserFaultPolicy, (int)value);
        }

        static long loserFaults;
        static long loserCancellations;

        /// <summary>Children whose fault was observed after settlement. Zero unless the policy counts.</summary>
        public static long LoserFaultCount => Interlocked.Read(ref loserFaults);

        /// <summary>Losers whose cancellation was observed after settlement. Zero unless the policy counts.</summary>
        public static long LoserCancellationCount => Interlocked.Read(ref loserCancellations);

        static Type lastLoserFaultType;

        /// <summary>
        /// Type of the most recent loser fault, or null. Set only when the policy counts. Volatile for
        /// the same reason as the policy: the completion may run on a background thread.
        /// </summary>
        public static Type LastLoserFaultType => Volatile.Read(ref lastLoserFaultType);

        /// <summary>Reset the loser counters (telemetry snapshots, tests).</summary>
        public static void ResetLoserCounters()
        {
            Interlocked.Exchange(ref loserFaults, 0);
            Interlocked.Exchange(ref loserCancellations, 0);
            Volatile.Write(ref lastLoserFaultType, null);
        }

        /// <summary>
        /// Called by a combination for a child that faulted after nobody was left to await it. The
        /// exception is already the child's terminal state; ignoring it here does not lose it from the
        /// child's own accounting, only from the aggregate's.
        /// </summary>
        internal static void ReportCombineLoserFault(Exception ex)
        {
            var policy = LoserFaultPolicy;
            if (policy == LoserFaultPolicy.Ignore || ex == null) return;

            Interlocked.Increment(ref loserFaults);
            Volatile.Write(ref lastLoserFaultType, ex.GetType());
            if (policy == LoserFaultPolicy.Publish) PublishUnobservedTaskException(ex);
        }

        internal static void ReportCombineLoserCancellation(Exception ex)
        {
            if (LoserFaultPolicy == LoserFaultPolicy.Ignore || ex == null) return;
            Interlocked.Increment(ref loserCancellations);
        }

        // Unobserved exceptions surface from the finalizer thread, where neither Unity API nor user
        // handlers are safe to run. The publish is therefore queued and drained on the player loop.
        const int MaxPendingUnobserved = 1024;
        static readonly System.Collections.Concurrent.ConcurrentQueue<Exception> pendingUnobserved =
            new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        static int pendingUnobservedCount;
        static long droppedUnobserved;
        static int drainScheduled;

        internal static void PublishUnobservedTaskException(Exception ex)
        {
            if (ex == null) return;
            if (!PropagateOperationCanceledException && ex is OperationCanceledException) return;

            // Keep the oldest failures when the player loop is unavailable. Dropping newest entries
            // preserves the first causal error and is observable through the overflow counter.
            if (Interlocked.Increment(ref pendingUnobservedCount) > MaxPendingUnobserved)
            {
                Interlocked.Decrement(ref pendingUnobservedCount);
                Interlocked.Increment(ref droppedUnobserved);
                return;
            }
            pendingUnobserved.Enqueue(ex);
            ScheduleDrain();
        }

        static void ScheduleDrain()
        {
            if (Interlocked.Exchange(ref drainScheduled, 1) != 0) return;
            try
            {
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, Drain);
            }
            catch
            {
                // No player loop (not initialized): keep the exception queued. A later publish retries.
                Volatile.Write(ref drainScheduled, 0);
            }
        }

        /// <summary>
        /// Re-arm the drain. A publish made while no player loop was installed schedules nothing and
        /// would otherwise wait for the next unrelated publish, i.e. possibly forever.
        /// </summary>
        internal static void RetryPendingUnobserved()
        {
            // Clear the latch first: the scheduled drain item can be dropped without ever running
            // (PlayerLoopRunner.Clear), which leaves `drainScheduled` at 1 and silently blocks every
            // later publish. Retrying must therefore be able to recover from that state, not just
            // call ScheduleDrain, which would see the stale 1 and do nothing.
            Volatile.Write(ref drainScheduled, 0);
            ScheduleDrain();
        }

        static void Drain()
        {
            Volatile.Write(ref drainScheduled, 0);
            while (pendingUnobserved.TryDequeue(out var ex))
            {
                Interlocked.Decrement(ref pendingUnobservedCount);
                // A handler that throws must not strand the rest of the queue: the next publish would
                // have to wait for an unrelated failure to re-arm the drain, and a repository of
                // pending exceptions is exactly the state this queue exists to avoid.
                try
                {
                    Publish(ex);
                }
                catch (Exception handlerFailure)
                {
                    Interlocked.Increment(ref unobservedHandlerFailures);
                    try { NextTaskLog.Error(handlerFailure); } catch { }
                }
            }
        }

        static long unobservedHandlerFailures;

        /// <summary>
        /// Handlers that threw while an exception was being published. They are counted rather than
        /// rethrown: the handler is user code, and one broken subscriber must not silence the others.
        /// </summary>
        public static long UnobservedHandlerFailureCount => Interlocked.Read(ref unobservedHandlerFailures);

        /// <summary>Test-only entry point for the publish queue (the host suite is a separate assembly).</summary>
        internal static void PublishUnobservedForTest(Exception ex) => PublishUnobservedTaskException(ex);

        /// <summary>Number of unobserved exceptions waiting for the player loop to publish them.</summary>
        public static int PendingUnobservedCount => pendingUnobserved.Count;

        /// <summary>Exceptions discarded after the pending queue reached its safety cap.</summary>
        public static long DroppedUnobservedCount => Interlocked.Read(ref droppedUnobserved);

        static void Publish(Exception ex)
        {
            var handler = UnobservedTaskException;
            if (handler == null)
            {
                NextTaskLog.Error(ex);
                return;
            }

            // Invoke the invocation list one subscriber at a time. A multicast `Invoke` stops at the
            // first handler that throws, so one broken subscriber would silence every subscriber after
            // it in the same list — and the queue drain would then keep failing on the same handler.
            var invocationList = handler.GetInvocationList();
            for (var i = 0; i < invocationList.Length; i++)
            {
                try
                {
                    ((Action<Exception>)invocationList[i]).Invoke(ex);
                }
                catch (Exception handlerFailure)
                {
                    Interlocked.Increment(ref unobservedHandlerFailures);
                    try { NextTaskLog.Error(handlerFailure); } catch { }
                }
            }
        }
    }

#if NEXTTASK_TESTING
    /// <summary>
    /// Test-only seam: widens the window between "this consumer owns the return" and the reset/push,
    /// so the two-thread interleaving that used to double-push a pooled instance can be replayed
    /// deterministically instead of hoped for in a stress loop. Compiled out of shipping builds.
    /// </summary>
    internal static class NextTaskReturnSeam
    {
        internal static Action<object> BeforeReset;

        /// <summary>Runs in TryCompleteReturn right after the return is announced, before the callback
        /// count is read. The other half of the handoff is <see cref="BeforeBailExit"/>.</summary>
        internal static Action<object> AfterReturnClaim;

        /// <summary>Runs in a combining callback that found the return announced, before it leaves.</summary>
        internal static Action<object> BeforeBailExit;

        internal static void Enter(object instance)
        {
            var hook = BeforeReset;
            if (hook != null) hook(instance);
        }

        internal static void EnterClaim(object instance)
        {
            var hook = AfterReturnClaim;
            if (hook != null) hook(instance);
        }

        internal static void EnterBail(object instance)
        {
            var hook = BeforeBailExit;
            if (hook != null) hook(instance);
        }
    }
#endif

    internal static class NextTaskCompletionSourceShared // separated out of generic to avoid duplication
    {
        internal static readonly Action<object> s_sentinel = CompletionSentinel;

        [DebuggerHidden]
        static void CompletionSentinel(object _)
        {
            throw new InvalidOperationException("The sentinel delegate should never be invoked.");
        }
    }

    // The heart: single-consumer promise core, same contract as .NET's IValueTaskSource backing core.
    [StructLayout(LayoutKind.Auto)]
    internal struct NextTaskCompletionSourceCore<TResult>
    {
        TResult result;
        object error; // ExceptionHolder or OperationCanceledException
        // Bit 0 is the return claim, the rest is the version token. One word, so "my token is
        // still current and nobody has claimed the return" is a single compare-and-swap: with a
        // separate claim flag a consumer could read the old version, lose the race to Reset(), and
        // still win the claim on the cleared flag, which pushed the same instance twice.
        int claimAndVersion;
        bool hasUnhandledError;
        int completedCount; // 0 == not completed
        Action<object> continuation;
        object continuationState;

        [DebuggerHidden]
        public void Reset()
        {
            ReportUnhandledError();
            completedCount = 0;
            result = default;
            error = null;
            hasUnhandledError = false;
            continuation = null;
            continuationState = null;
            // Handed to the next tenant: the new completion starts unclaimed, and the version moves
            // in the same store so a stale token can never win a claim against the new word.
            Volatile.Write(ref claimAndVersion, unchecked((Version + 1) << 1));
        }

        /// <summary>
        /// Claims the exclusive right to reset and pool this completion.
        ///
        /// The token check and the claim have to be one atomic step. Checking `token != version` and
        /// then resetting left a window where two consumers of the same completed promise both passed
        /// the check before either reset, so each one Reset() and each one pushed the instance: the pool
        /// then held one object twice and handed it to two tenants, which overwrote each other's state.
        /// </summary>
        [DebuggerHidden]
        public bool TryClaimReturn(int token)
        {
            while (true)
            {
                var observed = Volatile.Read(ref claimAndVersion);
                if ((observed >> 1) != token) return false;
                if ((observed & 1) != 0) return false;
                if (Interlocked.CompareExchange(ref claimAndVersion, observed | 1, observed) == observed) return true;
            }
        }

        /// <summary>Gives the claim back when the return cannot be completed after claiming it.</summary>
        [DebuggerHidden]
        public void ReleaseReturnClaim()
        {
            while (true)
            {
                var observed = Volatile.Read(ref claimAndVersion);
                if (Interlocked.CompareExchange(ref claimAndVersion, observed & ~1, observed) == observed) return;
            }
        }

        [DebuggerHidden]
        void ReportUnhandledError()
        {
            if (hasUnhandledError)
            {
                try
                {
                    if (error is OperationCanceledException oc)
                    {
                        NextTaskScheduler.PublishUnobservedTaskException(oc);
                    }
                    else if (error is ExceptionHolder e)
                    {
                        NextTaskScheduler.PublishUnobservedTaskException(e.GetException().SourceException);
                    }
                }
                catch { }
            }
        }

        [DebuggerHidden]
        public bool TrySetResult(TResult result)
        {
            if (Interlocked.Increment(ref completedCount) == 1)
            {
                this.result = result;
                InvokeContinuation();
                return true;
            }
            return false;
        }

        [DebuggerHidden]
        public bool TrySetException(Exception error)
        {
            if (error == null) throw new ArgumentNullException(nameof(error));
            if (Interlocked.Increment(ref completedCount) == 1)
            {
                hasUnhandledError = true;
                this.error = (error is OperationCanceledException) ? error : (object)new ExceptionHolder(ExceptionDispatchInfo.Capture(error));
                InvokeContinuation();
                return true;
            }
            return false;
        }

        [DebuggerHidden]
        public bool TrySetCanceled(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref completedCount) == 1)
            {
                hasUnhandledError = true;
                this.error = new OperationCanceledException(cancellationToken);
                InvokeContinuation();
                return true;
            }
            return false;
        }

        [DebuggerHidden]
        void InvokeContinuation()
        {
            if (continuation != null || Interlocked.CompareExchange(ref this.continuation, NextTaskCompletionSourceShared.s_sentinel, null) != null)
            {
                continuation(continuationState);
            }
        }

        public int Version => Volatile.Read(ref claimAndVersion) >> 1;

        // Completion state that does not require a token: used by callers that decide whether
        // consuming a source is even legal before they touch the pool.
        public bool IsCompleted => completedCount != 0;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTaskStatus GetStatus(int token)
        {
            ValidateToken(token);
            return (continuation == null || completedCount == 0) ? NextTaskStatus.Pending
                 : (error == null) ? NextTaskStatus.Succeeded
                 : (error is OperationCanceledException) ? NextTaskStatus.Canceled
                 : NextTaskStatus.Faulted;
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTaskStatus UnsafeGetStatus()
        {
            return (continuation == null || completedCount == 0) ? NextTaskStatus.Pending
                 : (error == null) ? NextTaskStatus.Succeeded
                 : (error is OperationCanceledException) ? NextTaskStatus.Canceled
                 : NextTaskStatus.Faulted;
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TResult GetResult(int token)
        {
            ValidateToken(token);
            if (completedCount == 0)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
            if (error != null)
            {
                hasUnhandledError = false;
                if (error is OperationCanceledException oce)
                {
                    throw oce;
                }
                else if (error is ExceptionHolder eh)
                {
                    eh.GetException().Throw();
                }
                throw new InvalidOperationException("Critical: invalid exception type was held.");
            }
            return result;
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OnCompleted(Action<object> continuation, object state, int token)
        {
            if (continuation == null) throw new ArgumentNullException(nameof(continuation));
            ValidateToken(token);

            // PatternA: GetStatus=Pending => OnCompleted => TrySet*** => GetResult
            // PatternB: TrySet*** => GetStatus=!Pending => GetResult
            // PatternC: race OnCompleted vs TrySet; loser is handled via sentinel.
            object oldContinuation = this.continuation;
            if (oldContinuation == null)
            {
                continuationState = state;
                oldContinuation = Interlocked.CompareExchange(ref this.continuation, continuation, null);
            }

            if (oldContinuation != null)
            {
                if (!ReferenceEquals(oldContinuation, NextTaskCompletionSourceShared.s_sentinel))
                {
                    throw new InvalidOperationException("Already continuation registered, can not await twice.");
                }
                continuation(state);
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void ValidateToken(int token)
        {
            if (token != Version)
            {
                throw new InvalidOperationException("Token version mismatch, can not await twice or use after completion.");
            }
        }
    }

    // Shared plumbing for pooled, player-loop-driven promises: version-token checked
    // pooling (never double-push on stale token), cancellation polling, and core result handling.
    internal abstract class LoopPromise<TSelf, TResult> : INextTaskSource<TResult>, IPlayerLoopItem, ITaskPoolNode<TSelf>
        where TSelf : LoopPromise<TSelf, TResult>, new()
    {
        static TaskPool<TSelf> pool;

        TSelf nextNode;
        public ref TSelf NextNode => ref nextNode;

        protected NextTaskCompletionSourceCore<TResult> core;
        protected CancellationToken cancellationToken;

        // subclass contract
        protected abstract bool MoveNextCore();
        protected abstract void ResetState();

        static int poolRegistered;

        // Registered once per promise type so TaskPool.ClearAll() can reach this pool.
        static void EnsurePoolRegistered() =>
            PoolRegistration.EnsureOnce(ref poolRegistered, () => pool.Size, () => pool.Clear());

        protected static TSelf Rent()
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var result))
            {
                result = new TSelf();
            }
            TaskTracker.TrackActiveTask(result, 3);
            return result;
        }

        public bool MoveNext()
        {
            try
            {
                if (BeforeMoveNext()) return false;

                if (cancellationToken.IsCancellationRequested)
                {
                    // Teardown runs user code (an enumerator's Dispose/finally). It must not be able to
                    // prevent the terminal state: the task is canceled first-class, and a cleanup failure is
                    // reported through the unobserved sink instead of leaving the awaiter pending forever.
                    try
                    {
                        OnCancellationRequested();
                    }
                    catch (Exception cleanupError)
                    {
                        NextTaskScheduler.PublishUnobservedTaskException(cleanupError);
                    }
                    core.TrySetCanceled(cancellationToken);
                    return false;
                }

                var keep = MoveNextCore();
                if (keep) AfterKeep();
                return keep;
            }
            catch (Exception ex)
            {
                // The base class owns the terminal state, so a subclass that forgets a try/catch cannot
                // strand a task. Without this the runner drops the item and the awaiter waits forever:
                // the one failure mode the API has no way to surface. Publishing the exception here is a
                // last resort, not the normal path — subclasses that can attribute a failure to user
                // code still catch it themselves (the coroutine bridge does, to release its stack).
                //
                // TrySet* is first-completion-wins: if this step already completed the core (a
                // TrySetResult followed by a throwing AfterKeep, say), the exception would otherwise be
                // dropped on the floor — neither delivered nor reported. Hand it to the unobserved sink
                // instead, which is where "nobody will ever see this" belongs.
                if (!core.TrySetException(ex))
                {
                    NextTaskScheduler.PublishUnobservedTaskException(ex);
                }
                return false;
            }
        }

        // Hook for promises whose source needs active teardown on cancel (e.g. stop + dispose an
        // IEnumerator). Cancellation is deliberately observed before MoveNextCore: once the caller
        // gave up we must not run another step of user code.
        protected virtual void OnCancellationRequested() { }

        /// <summary>
        /// Runs before the cancellation check. Return true to drop this loop entry without moving the
        /// task. A promise that was completed by another runner can use this to drain the return that
        /// must wait for the runner to release it.
        /// </summary>
        protected virtual bool BeforeMoveNext() => false;

        /// <summary>Called when the runner keeps this item for another tick.</summary>
        protected virtual void AfterKeep() { }

        /// <summary>Return true to keep the promise out of the pool until its loop entries are gone.</summary>
        protected virtual bool DeferReturn(int token) => false;

        public void GetResult(int token)
        {
            // A pending source is still owned by its real consumer. Throwing here without entering
            // the return path keeps the promise alive: resetting it would invalidate that token and
            // leave the still-scheduled loop item able to overwrite a freshly rented instance.
            ThrowIfNotCompleted(token);
            try
            {
                core.GetResult(token);
            }
            finally
            {
                TryReturn(token);
            }
        }

        TResult INextTaskSource<TResult>.GetResult(int token)
        {
            ThrowIfNotCompleted(token);
            try
            {
                return core.GetResult(token);
            }
            finally
            {
                TryReturn(token);
            }
        }

        void ThrowIfNotCompleted(int token)
        {
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
        }

        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, int token) => core.OnCompleted(continuation, state, token);

        bool TryReturn(int token)
        {
            // One consumer owns the return, and the ownership is claimed atomically with the token
            // check (see TryClaimReturn). A racing second consumer gets false instead of resetting and
            // pushing the same instance a second time.
            if (!core.TryClaimReturn(token)) return false;
#if NEXTTASK_TESTING
            NextTaskReturnSeam.Enter(this);
#endif
            if (DeferReturn(token)) return false;
            return ReturnToPool(token);
        }

        /// <summary>
        /// Reset and push. Also used by a deferred return once the runner has released the promise; the
        /// pool must never contain an instance that is still registered on a runner. Callers reached
        /// from <see cref="TryReturn"/> already hold the return claim; the rollback paths that call this
        /// directly never consumed the promise, so there is no claim to hold.
        /// </summary>
        protected bool ReturnToPool(int token)
        {
            if (token != core.Version)
            {
                core.ReleaseReturnClaim();
                return false;
            }
            TaskTracker.RemoveTracking(this);
            core.Reset();
            ResetState();
            return pool.TryPush((TSelf)(object)this);
        }
    }

    public class AutoResetNextTaskCompletionSource<T> : INextTaskSource<T>, ITaskPoolNode<AutoResetNextTaskCompletionSource<T>>
    {
        static TaskPool<AutoResetNextTaskCompletionSource<T>> pool;
        AutoResetNextTaskCompletionSource<T> nextNode;
        public ref AutoResetNextTaskCompletionSource<T> NextNode => ref nextNode;

        NextTaskCompletionSourceCore<T> core;

        // Lease token of the current rental. The instance is pooled, so a caller that keeps a reference
        // to a source it already consumed (an event handler that was never unsubscribed is the common
        // case) would otherwise be able to complete whichever task rents the instance next. Every
        // producer entry point validates the lease, exactly like the consumer side validates its token.
        int lease;

        // Pooled sources are the fast path for tasks that are created and consumed in the same flow.
        // A source whose producer handle can outlive the task (event handlers, SDK callbacks) must use
        // CreateUnpooled: a raw reference to a pooled instance is indistinguishable from the next tenant.
        bool pooled;

#if NEXTTASK_TESTING
        /// <summary>
        /// Test-only: a pooled instance must never be pushed twice. The rent-based check in the test
        /// suite only sees the damage when the pool happens to hand the same object out twice, which
        /// made a real double push look like a flake; this counts the push itself.
        /// </summary>
        internal static int DoublePushCount;
        bool pushed;
#endif

        AutoResetNextTaskCompletionSource() { }

        static int poolRegistered;

        static void EnsurePoolRegistered() =>
            PoolRegistration.EnsureOnce(ref poolRegistered, () => pool.Size, () => pool.Clear());

        [DebuggerHidden]
        public static AutoResetNextTaskCompletionSource<T> Create()
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var result))
            {
                result = new AutoResetNextTaskCompletionSource<T>();
            }
            TaskTracker.TrackActiveTask(result, 3);
            result.lease = result.core.Version;
            result.pooled = true;
#if NEXTTASK_TESTING
            result.pushed = false;
#endif
            return result;
        }

        /// <summary>
        /// A source that is never returned to a pool. Use this when the producer callback can outlive the
        /// task (an event handler that stays subscribed): a stale reference to a pooled source would
        /// otherwise be able to complete whichever task rents that instance next.
        /// </summary>
        [DebuggerHidden]
        public static AutoResetNextTaskCompletionSource<T> CreateUnpooled()
        {
            var result = new AutoResetNextTaskCompletionSource<T>();
            TaskTracker.TrackActiveTask(result, 3);
            result.lease = result.core.Version;
            result.pooled = false;
            return result;
        }

        [DebuggerHidden]
        public static INextTaskSource<T> CreateFromCanceled(CancellationToken cancellationToken, out int token)
        {
            var source = Create();
            source.core.TrySetCanceled(cancellationToken);
            token = source.lease;
            return source;
        }

        // Producers are guarded by the lease: a stale reference returns false instead of completing the
        // task that currently owns this pooled instance.
        public bool TrySetResult(T result) => lease == core.Version && core.TrySetResult(result);

        public bool TrySetException(Exception exception) => lease == core.Version && core.TrySetException(exception);

        public bool TrySetCanceled(CancellationToken cancellationToken = default) =>
            lease == core.Version && core.TrySetCanceled(cancellationToken);

        /// <summary>Token of the current rental; it stops matching once the task has been consumed.</summary>
        public int Version => lease;

        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, int token) => core.OnCompleted(continuation, state, token);

        public T GetResult(int token)
        {
            // See LoopPromise.GetResult: never return a source that has not completed yet.
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
            try
            {
                return core.GetResult(token);
            }
            finally
            {
                TryReturn(token);
            }
        }

        void INextTaskSource.GetResult(int token) => GetResult(token);

        bool TryReturn(int token)
        {
            // Atomic ownership of the return: see NextTaskCompletionSourceCore.TryClaimReturn.
            if (!core.TryClaimReturn(token)) return false;
#if NEXTTASK_TESTING
            NextTaskReturnSeam.Enter(this);
#endif
            TaskTracker.RemoveTracking(this);
            core.Reset();
            if (!pooled) return false;
#if NEXTTASK_TESTING
            if (pushed) Interlocked.Increment(ref DoublePushCount);
            pushed = true;
#endif
            return pool.TryPush(this);
        }
    }

    public static class TaskPool
    {
        // Bounded retention per pool type: a one-off burst must not pin rented instances forever.
        // 65536 keeps realistic in-frame bursts reusing instances (a 1000-per-frame game still fits),
        // while giving every pool type a hard memory ceiling. Lower it if a project prefers that.
        internal static int MaxPoolSize = 65536;

        public static void SetMaxPoolSize(int maxPoolSize)
        {
            if (maxPoolSize < 0) throw new ArgumentOutOfRangeException(nameof(maxPoolSize));
            var previous = MaxPoolSize;
            MaxPoolSize = maxPoolSize;
            // Lowering the cap must take effect for objects already retained, not only future returns.
            if (maxPoolSize < previous) ClearAll();
        }

        public static int GetMaxPoolSize() => MaxPoolSize;

        // Each pool type registers itself once, so statistics and clearing need no per-instance hook
        // in the rent/return hot path.
        sealed class PoolHandle
        {
            public readonly Func<int> Size;
            public readonly Func<int> Clear;

            public PoolHandle(Func<int> size, Func<int> clear)
            {
                Size = size;
                Clear = clear;
            }
        }

        static readonly object registryGate = new object();
        static readonly System.Collections.Generic.List<PoolHandle> handles =
            new System.Collections.Generic.List<PoolHandle>();

        /// <summary>Instances currently retained across all pool types (live rented ones excluded).</summary>
        public static int PooledCount
        {
            get
            {
                lock (registryGate)
                {
                    var total = 0;
                    for (int i = 0; i < handles.Count; i++) total += handles[i].Size();
                    return total;
                }
            }
        }

        /// <summary>Number of pool types that have been used (and can therefore be cleared).</summary>
        public static int PoolTypeCount
        {
            get { lock (registryGate) return handles.Count; }
        }

        /// <summary>Drop every retained instance. Live (rented) instances are unaffected.</summary>
        public static void ClearAll()
        {
            PoolHandle[] copy;
            lock (registryGate)
            {
                copy = handles.ToArray();
            }
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i].Clear();
            }
        }

        internal static void RegisterPool(Func<int> size, Func<int> clear)
        {
            lock (registryGate)
            {
                handles.Add(new PoolHandle(size, clear));
            }
        }

    }

    /// <summary>
    /// Register a static pool with the diagnostic registry exactly once per closed generic type.
    /// The accessors close over the caller's static field on purpose: handing
    /// <see cref="TaskPool{T}"/> over by value would let <c>Clear()</c> and <c>Size</c> run on a copy,
    /// so <c>TaskPool.ClearAll()</c> would quietly clear nothing.
    /// </summary>
    internal static class PoolRegistration
    {
        public static void EnsureOnce(ref int registered, Func<int> size, Func<int> clear)
        {
            if (Interlocked.CompareExchange(ref registered, 1, 0) != 0) return;
            TaskPool.RegisterPool(size, clear);
        }
    }

    public interface ITaskPoolNode<T>
    {
        ref T NextNode { get; }
    }

    // mutable struct, don't mark readonly.
    [StructLayout(LayoutKind.Auto)]
    public struct TaskPool<T>
        where T : class, ITaskPoolNode<T>
    {
        int gate;
        int size;
        T root;

        public int Size => size;

        /// <summary>Drop every retained instance of this pool type. Live (rented) instances are unaffected.</summary>
        public int Clear()
        {
            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0) return 0;

            var removed = size;
            root = null;
            size = 0;
            Volatile.Write(ref gate, 0);
            return removed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPop(out T result)
        {
            if (Interlocked.CompareExchange(ref gate, 1, 0) == 0)
            {
                var v = root;
                if (!(v is null))
                {
                    ref var nextNode = ref v.NextNode;
                    root = nextNode;
                    nextNode = null;
                    size--;
                    result = v;
                    Volatile.Write(ref gate, 0);
                    return true;
                }
                Volatile.Write(ref gate, 0);
            }
            result = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPush(T item)
        {
            if (Interlocked.CompareExchange(ref gate, 1, 0) == 0)
            {
                if (size < TaskPool.MaxPoolSize)
                {
                    item.NextNode = root;
                    root = item;
                    size++;
                    Volatile.Write(ref gate, 0);
                    return true;
                }
                Volatile.Write(ref gate, 0);
            }
            return false;
        }
    }
}
