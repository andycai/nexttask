#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Threading;

namespace Next.Tasks
{
    // Pooled combiners for the array/vector overloads and the fixed-arity WhenAny fast paths.
    //
    // These replace the old CombineCorePromise / WhenAnyCorePromise engines, which allocated a promise, an
    // object[] for the results and one boxed (this, awaiter, index) tuple per child, then ran the outcome
    // through a second async state machine to cast the values back out. Measured before/after on the host:
    // typed array 304 -> 40 B/op (that 40 is the int[3] the caller asked for), void array 264 -> 0, three
    // pending children 480 -> 0, WhenAny array 168 -> 0, WhenAny 2/3/4-ary 96 -> 0.
    //
    // Each subclass writes its own subscribe loop on purpose: routing the "already finished child" case
    // through a delegate would allocate one per call and undo the point of the exercise.
    //
    // Two invariants this class exists to keep:
    //   * a losing WhenAny child is still CONSUMED when it finishes, or every loser leaks its pooled
    //     instance and its tracker entry;
    //   * a callback from a previous tenant of a pooled instance (stale generation) is dropped, but its child
    //     is still consumed.
    internal abstract class CombinePromiseBase<TSelf, TResult> : ICombineSink, INextTaskSource<TResult>, ITaskPoolNode<TSelf>
        where TSelf : CombinePromiseBase<TSelf, TResult>, new()
    {
        static TaskPool<TSelf> pool;
        static int poolRegistered;

        TSelf nextNode;
        public ref TSelf NextNode => ref nextNode;

        protected NextTaskCompletionSourceCore<TResult> core;
        protected int count;
        protected int completed;  // Interlocked: children can finish on different threads
        protected int settled;    // 0/1, claimed with Interlocked.Exchange

        // Staleness guard, deliberately NOT core.Version: a fresh instance starts at version 0 and Return
        // resets it to 0, so "sitting in the pool" and "the very first tenant" would share a value. A stale
        // node then passed the guard and wrote its result into the pooled instance's already-reset core,
        // which the next tenant observed as its own result. This counter is monotonic and never issued as 0.
        static long generationCounter;
        protected long generation;

        // A finished combination can run user code synchronously (the awaiting state machine's MoveNext).
        // That user code may consume the result and create another combination, which rents the same
        // pooled instance. The callback that delivered the result is still on the stack and must not then
        // write into the new tenant, so the ordinary "return to the pool" is deferred until the last
        // callback leaves. finalizing is the announcement (1) and then the claim (2): it is set before the
        // active count is checked, so a callback that starts in that window bails out and only consumes
        // its child, and it is never cleared by the announcer — the callback that drains the count back to
        // zero runs the same TryCompleteReturn, so the last one out is the one that returns the instance.
        int activeCallbacks;
        int returnRequested;
        int finalizing;

        static long NextGeneration() => Interlocked.Increment(ref generationCounter);

        protected static TSelf Rent(int count)
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var result))
            {
                result = new TSelf();
            }
            TaskTracker.TrackActiveTask(result, 3);
            result.count = count;
            result.completed = 0;
            result.settled = 0;
            result.generation = NextGeneration();
            result.activeCallbacks = 0;
            result.returnRequested = 0;
            result.finalizing = 0;
            return result;
        }

        public NextTask<TResult> Task => new NextTask<TResult>(this, core.Version);

        /// <summary>Called once per child, whether it was already finished or completed later.</summary>
        public void OnSourceCompleted(INextTaskSource source, int token, int index, long subscribedGeneration)
        {
            if (!EnterCallback())
            {
                ConsumeQuietly(source, token);
                return;
            }
            try
            {
                OnSourceCompletedCore(source, token, index, subscribedGeneration);
            }
            finally
            {
                LeaveCallback();
            }
        }

        public void OnSourceCompletedFailure(Exception exception, long subscribedGeneration)
        {
            if (!EnterCallback()) return;
            try
            {
                OnSourceCompletedFailureCore(exception, subscribedGeneration);
            }
            finally
            {
                LeaveCallback();
            }
        }

        void OnSourceCompletedCore(INextTaskSource source, int token, int index, long subscribedGeneration)
        {
            // A stale callback belongs to a previous tenant of this pooled instance: consume the child
            // (it still owns a pooled instance) but never touch the new tenant's state.
            if (subscribedGeneration != generation)
            {
                ConsumeQuietly(source, token);
                return;
            }

            // WhenAny: after settlement the remaining children are still running and still have to be
            // consumed when they finish, otherwise every loser leaks.
            if (IsSettled)
            {
                ConsumeQuietly(source, token);
                return;
            }

            Exception error = null;
            try
            {
                OnOneCompleted(source, token, index);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            if (error != null)
            {
                SettleWithFault(error);
                return;
            }

            Bump();
        }

        void OnSourceCompletedFailureCore(Exception exception, long subscribedGeneration)
        {
            // Same staleness rule as above: a failure that belongs to a previous tenant is not this
            // tenant's problem. (This guard previously compared the field with itself and never fired.)
            if (subscribedGeneration != generation) return;
            SettleWithFault(exception);
        }

        bool EnterCallback()
        {
            Interlocked.Increment(ref activeCallbacks);
            if (Volatile.Read(ref finalizing) != 0)
            {
                // The consumer has announced a return: this callback only consumes its child. Leaving is
                // the same "last one out" path as a normal exit, so the return is still completed if this
                // is the callback that drained the count.
#if NEXTTASK_TESTING
                NextTaskReturnSeam.EnterBail(this);
#endif
                LeaveCallback();
                return false;
            }
            return true;
        }

        /// <summary>
        /// This callback is done with the instance. The one that takes the count to zero runs the return
        /// check: leaving that to the consumer alone lost the return whenever a callback outlived it (the
        /// consumer saw a non-zero count and backed off, the callback bailed, and both assumed the other
        /// would finish).
        /// </summary>
        void LeaveCallback()
        {
            if (Interlocked.Decrement(ref activeCallbacks) == 0)
            {
                TryCompleteReturn();
            }
        }

        protected bool IsSettled => Volatile.Read(ref settled) != 0;

        /// <summary>Deliver this outcome if nobody has delivered one yet. One winner per promise.</summary>
        protected void SettleWith(TResult result)
        {
            if (Interlocked.Exchange(ref settled, 1) != 0) return;
            core.TrySetResult(result);
        }

        protected void SettleWithFault(Exception exception)
        {
            if (Interlocked.Exchange(ref settled, 1) != 0) return;
            core.TrySetException(exception);
        }

        /// <summary>One more child is done. When it is the last one, deliver.</summary>
        protected void Bump()
        {
            if (Interlocked.Increment(ref completed) == count && Interlocked.Exchange(ref settled, 1) == 0)
            {
                Deliver();
            }
        }

        // Reads one child's result into the promise's own storage. May throw (propagated as a fault).
        protected abstract void OnOneCompleted(INextTaskSource source, int token, int index);

        // Delivers the combined result. Called only by the thread that claimed settlement.
        protected abstract void Deliver();

        /// <summary>Consume a child nobody is waiting for any more, so it returns to its pool.</summary>
        protected static void ConsumeQuietly(INextTaskSource source, int token)
        {
            if (source == null) return;

            // The status has to be read before consuming: GetResult throws the child's own exception for
            // a fault, so afterwards there is no way to tell "the child faulted" from "this handle was
            // already consumed". A stale handle is exactly that second case and must stay silent.
            NextTaskStatus status;
            try
            {
                status = source.GetStatus(token);
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                source.GetResult(token);
            }
            catch (Exception ex)
            {
                // No consumer is left to hand the failure to, but silence used to be unconditional:
                // a losing WhenAny branch could fault forever without a trace. The policy decides.
                if (status == NextTaskStatus.Faulted) NextTaskScheduler.ReportCombineLoserFault(ex);
                else if (status == NextTaskStatus.Canceled) NextTaskScheduler.ReportCombineLoserCancellation(ex);
            }
        }

        public TResult GetResult(int token)
        {
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                // Same contract as the loop promises: never return a live combiner to the pool.
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
            try
            {
                return core.GetResult(token);
            }
            finally
            {
                Return(token);
            }
        }

        void INextTaskSource.GetResult(int token) => GetResult(token);

        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, int token) =>
            core.OnCompleted(continuation, state, token);

        void Return(int token)
        {
            if (token != core.Version) return; // stale token: already returned to the pool.
            Volatile.Write(ref returnRequested, 1);
            TryCompleteReturn();
        }

        /// <summary>
        /// Reset and pool the instance once nobody is executing a completion callback on it. Safe to call
        /// from both the consumer's GetResult and every callback exit; exactly one wins the claim.
        /// </summary>
        void TryCompleteReturn()
        {
            if (Volatile.Read(ref returnRequested) == 0) return;

            // 0 -> 1 announces the return: from here on EnterCallback bails. A thread that finds it already
            // announced does NOT stop at the failed exchange; it may be the one that just drained the
            // count, and stopping there is what left the instance unreturned.
            Interlocked.CompareExchange(ref finalizing, 1, 0);
#if NEXTTASK_TESTING
            NextTaskReturnSeam.EnterClaim(this);
#endif
            if (Volatile.Read(ref activeCallbacks) != 0) return;

            // 1 -> 2 claims the reset and the push (CompareExchange returns the value it replaced, so the
            // claim succeeded when that value was 1), which makes exactly one of the threads that observed
            // an empty count finalize — the consumer and the last callback can both be there.
            if (Interlocked.CompareExchange(ref finalizing, 2, 1) != 1) return;

            TaskTracker.RemoveTracking(this);
            core.Reset();
            count = 0;
            completed = 0;
            settled = 0;
            generation = 0; // 0 is never issued, so no registered node can match a pooled instance
            ResetState();
            // Clearing the request before the push makes a late callback's exit a no-op on its own;
            // finalizing stays set only until Rent resets it, so no second finalize can be claimed.
            Volatile.Write(ref returnRequested, 0);
            pool.TryPush((TSelf)(object)this);
        }

        protected virtual void ResetState() { }

        /// <summary>The typed self, for handing to <see cref="CombineSubscribe"/>.</summary>
        protected TSelf Self => (TSelf)(object)this;
    }

    /// <summary>WhenAll over a typed array. Waits for all, then delivers the caller's array.</summary>
    internal sealed class WhenAllArrayPromise<T> : CombinePromiseBase<WhenAllArrayPromise<T>, T[]>
    {
        T[] results;

        public static NextTask<T[]> Create(IList<NextTask<T>> tasks, out int token)
        {
            var promise = Rent(tasks.Count);
            // The one allocation the caller genuinely asked for: this array IS its result.
            promise.results = new T[tasks.Count];
            var epoch = promise.generation;

            // Subscribe to every child even after an early synchronous fault: a settled combination
            // still owns the consumption of every child it was given (the callback consumes it when it
            // finishes). Breaking out here left the rest unsubscribed and therefore never drained.
            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var source = task.SourceOrNull;
                if (source == null)
                {
                    // NextTask.FromResult: no source, no consumer, nothing to allocate.
                    promise.results[i] = task.CompletedResult;
                    promise.Bump();
                    continue;
                }
                CombineSubscribe.TrySubscribe(promise.Self, source, task.Token, i, epoch);
            }

            token = promise.core.Version;
            return promise.Task;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            results[index] = ((INextTaskSource<T>)source).GetResult(token);
        }

        protected override void Deliver() => core.TrySetResult(results);

        protected override void ResetState()
        {
            // Drop the reference only: this array has just been handed to the caller as its result, and
            // clearing it here erased the values it was still about to read (a bug this test caught).
            // Dropping the reference is what keeps a pooled instance from pinning the previous tenant.
            results = null;
        }
    }

    /// <summary>WhenAll over a void array: same engine, no result array at all.</summary>
    internal sealed class WhenAllArrayPromise : CombinePromiseBase<WhenAllArrayPromise, AsyncUnit>
    {
        public static NextTask Create(IList<NextTask> tasks, out int token)
        {
            if (tasks.Count == 0)
            {
                token = 0;
                return NextTask.CompletedTask;
            }

            var promise = Rent(tasks.Count);
            var epoch = promise.generation;

            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var source = task.SourceOrNull;
                if (source == null)
                {
                    promise.Bump();
                    continue;
                }
                CombineSubscribe.TrySubscribe(promise.Self, source, task.Token, i, epoch);
            }

            token = promise.core.Version;
            return promise.Task;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index) => source.GetResult(token);

        protected override void Deliver() => core.TrySetResult(AsyncUnit.Default);
    }

    /// <summary>WhenAny over a typed array: first success wins, any fault wins immediately.</summary>
    internal sealed class WhenAnyArrayPromise<T>
        : CombinePromiseBase<WhenAnyArrayPromise<T>, (int winArgumentIndex, T result)>
    {
        public static NextTask<(int, T)> Create(IList<NextTask<T>> tasks, out int token)
        {
            if (tasks.Count == 0) throw new ArgumentException("The tasks argument contains no tasks.");

            var promise = Rent(tasks.Count);
            var epoch = promise.generation;

            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var source = task.SourceOrNull;
                if (source == null)
                {
                    promise.SettleWith((i, task.CompletedResult));
                    continue; // keep subscribing: the rest are running and must be consumed
                }
                CombineSubscribe.TrySubscribe(promise.Self, source, task.Token, i, epoch);
            }

            token = promise.core.Version;
            return promise.Task;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            // Always consume: a losing child that finished still owns a pooled instance.
            var value = ((INextTaskSource<T>)source).GetResult(token);
            SettleWith((index, value));
        }

        protected override void Deliver() => SettleWith((0, default));
    }

    /// <summary>WhenAny over a void array: reports the winning index.</summary>
    internal sealed class WhenAnyArrayPromise : CombinePromiseBase<WhenAnyArrayPromise, int>
    {
        public static NextTask<int> Create(IList<NextTask> tasks, out int token)
        {
            if (tasks.Count == 0) throw new ArgumentException("The tasks argument contains no tasks.");

            var promise = Rent(tasks.Count);
            var epoch = promise.generation;

            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var source = task.SourceOrNull;
                if (source == null)
                {
                    promise.SettleWith(i);
                    continue;
                }
                CombineSubscribe.TrySubscribe(promise.Self, source, task.Token, i, epoch);
            }

            token = promise.core.Version;
            return promise.Task;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            source.GetResult(token);
            SettleWith(index);
        }

        protected override void Deliver() => SettleWith(0);
    }

    // Fixed-arity WhenAny. Same engine as the array shape, but each child's value is read straight out of
    // its typed source, so nothing is boxed into object — and each Create subscribes its tasks directly,
    // so a 2/3/4-ary call allocates no params array either.
    internal sealed class WhenAnyPromise2<T1, T2>
        : CombinePromiseBase<WhenAnyPromise2<T1, T2>, (int winArgumentIndex, T1 result1, T2 result2)>
    {
        public static WhenAnyPromise2<T1, T2> Create(NextTask<T1> task1, NextTask<T2> task2)
        {
            var promise = Rent(2);
            var epoch = promise.generation;
            var self = promise.Self;

            // A failed subscription settles the aggregate; the remaining children must still be
            // subscribed so the settled path consumes them.
            var s1 = task1.SourceOrNull;
            if (s1 == null) promise.SettleWith((0, task1.CompletedResult, default));
            else CombineSubscribe.TrySubscribe(self, s1, task1.Token, 0, epoch);

            var s2 = task2.SourceOrNull;
            if (s2 == null) promise.SettleWith((1, default, task2.CompletedResult));
            else CombineSubscribe.TrySubscribe(self, s2, task2.Token, 1, epoch);

            return promise;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            if (index == 0) SettleWith((0, ((INextTaskSource<T1>)source).GetResult(token), default));
            else SettleWith((1, default, ((INextTaskSource<T2>)source).GetResult(token)));
        }

        protected override void Deliver() => SettleWith((0, default, default));
    }

    internal sealed class WhenAnyPromise3<T1, T2, T3>
        : CombinePromiseBase<WhenAnyPromise3<T1, T2, T3>, (int winArgumentIndex, T1 result1, T2 result2, T3 result3)>
    {
        public static WhenAnyPromise3<T1, T2, T3> Create(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            var promise = Rent(3);
            var epoch = promise.generation;
            var self = promise.Self;

            var s1 = task1.SourceOrNull;
            if (s1 == null) promise.SettleWith((0, task1.CompletedResult, default, default));
            else CombineSubscribe.TrySubscribe(self, s1, task1.Token, 0, epoch);

            var s2 = task2.SourceOrNull;
            if (s2 == null) promise.SettleWith((1, default, task2.CompletedResult, default));
            else CombineSubscribe.TrySubscribe(self, s2, task2.Token, 1, epoch);

            var s3 = task3.SourceOrNull;
            if (s3 == null) promise.SettleWith((2, default, default, task3.CompletedResult));
            else CombineSubscribe.TrySubscribe(self, s3, task3.Token, 2, epoch);

            return promise;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            switch (index)
            {
                case 0: SettleWith((0, ((INextTaskSource<T1>)source).GetResult(token), default, default)); break;
                case 1: SettleWith((1, default, ((INextTaskSource<T2>)source).GetResult(token), default)); break;
                default: SettleWith((2, default, default, ((INextTaskSource<T3>)source).GetResult(token))); break;
            }
        }

        protected override void Deliver() => SettleWith((0, default, default, default));
    }

    internal sealed class WhenAnyPromise4<T1, T2, T3, T4>
        : CombinePromiseBase<WhenAnyPromise4<T1, T2, T3, T4>, (int winArgumentIndex, T1 result1, T2 result2, T3 result3, T4 result4)>
    {
        public static WhenAnyPromise4<T1, T2, T3, T4> Create(
            NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            var promise = Rent(4);
            var epoch = promise.generation;
            var self = promise.Self;

            var s1 = task1.SourceOrNull;
            if (s1 == null) promise.SettleWith((0, task1.CompletedResult, default, default, default));
            else CombineSubscribe.TrySubscribe(self, s1, task1.Token, 0, epoch);

            var s2 = task2.SourceOrNull;
            if (s2 == null) promise.SettleWith((1, default, task2.CompletedResult, default, default));
            else CombineSubscribe.TrySubscribe(self, s2, task2.Token, 1, epoch);

            var s3 = task3.SourceOrNull;
            if (s3 == null) promise.SettleWith((2, default, default, task3.CompletedResult, default));
            else CombineSubscribe.TrySubscribe(self, s3, task3.Token, 2, epoch);

            var s4 = task4.SourceOrNull;
            if (s4 == null) promise.SettleWith((3, default, default, default, task4.CompletedResult));
            else CombineSubscribe.TrySubscribe(self, s4, task4.Token, 3, epoch);

            return promise;
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            switch (index)
            {
                case 0: SettleWith((0, ((INextTaskSource<T1>)source).GetResult(token), default, default, default)); break;
                case 1: SettleWith((1, default, ((INextTaskSource<T2>)source).GetResult(token), default, default)); break;
                case 2: SettleWith((2, default, default, ((INextTaskSource<T3>)source).GetResult(token), default)); break;
                default: SettleWith((3, default, default, default, ((INextTaskSource<T4>)source).GetResult(token))); break;
            }
        }

        protected override void Deliver() => SettleWith((0, default, default, default, default));
    }
}
