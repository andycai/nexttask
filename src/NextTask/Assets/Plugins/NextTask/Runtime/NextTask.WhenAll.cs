#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Threading;

namespace Next.Tasks
{
    public readonly partial struct NextTask
    {
        #region WhenAll

        public static NextTask<T[]> WhenAll<T>(params NextTask<T>[] tasks)
        {
            if (tasks.Length == 0) return NextTask.FromResult(Array.Empty<T>());
            return WhenAllArrayPromise<T>.Create(tasks, out _);
        }

        public static NextTask<T[]> WhenAll<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks is NextTask<T>[] array) return WhenAll(array);
            var materialized = Materialize(tasks);
            if (materialized.Length == 0) return NextTask.FromResult(Array.Empty<T>());
            return WhenAllArrayPromise<T>.Create(materialized, out _);
        }

        public static NextTask WhenAll(params NextTask[] tasks)
        {
            if (tasks.Length == 0) return CompletedTask;
            return WhenAllArrayPromise.Create(tasks, out _);
        }

        public static NextTask WhenAll(IEnumerable<NextTask> tasks)
        {
            if (tasks is NextTask[] array) return WhenAll(array);
            return WhenAllArrayPromise.Create(Materialize(tasks), out _);
        }

        public static NextTask<(T1, T2)> WhenAll<T1, T2>(NextTask<T1> task1, NextTask<T2> task2)
        {
            return WhenAllPromise2<T1, T2>.Create(task1, task2).Task;
        }

        public static NextTask<(T1, T2, T3)> WhenAll<T1, T2, T3>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            return WhenAllPromise3<T1, T2, T3>.Create(task1, task2, task3).Task;
        }

        public static NextTask<(T1, T2, T3, T4)> WhenAll<T1, T2, T3, T4>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            return WhenAllPromise4<T1, T2, T3, T4>.Create(task1, task2, task3, task4).Task;
        }

        #endregion

        #region WhenAny

        /// <summary>Return value is winArgumentIndex.</summary>
        public static NextTask<int> WhenAny(params NextTask[] tasks) => WhenAnyArrayPromise.Create(tasks, out _);

        /// <summary>Return value is winArgumentIndex.</summary>
        public static NextTask<int> WhenAny(IEnumerable<NextTask> tasks)
        {
            if (tasks is NextTask[] array) return WhenAny(array);
            return WhenAnyArrayPromise.Create(Materialize(tasks), out _);
        }

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(params NextTask<T>[] tasks)
            => WhenAnyArrayPromise<T>.Create(tasks, out _);

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks is NextTask<T>[] array) return WhenAny(array);
            return WhenAnyArrayPromise<T>.Create(Materialize(tasks), out _);
        }

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2)> WhenAny<T1, T2>(NextTask<T1> task1, NextTask<T2> task2)
            => WhenAnyPromise2<T1, T2>.Create(task1, task2).Task;

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3)> WhenAny<T1, T2, T3>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
            => WhenAnyPromise3<T1, T2, T3>.Create(task1, task2, task3).Task;

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3, T4 result4)> WhenAny<T1, T2, T3, T4>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
            => WhenAnyPromise4<T1, T2, T3, T4>.Create(task1, task2, task3, task4).Task;

        #endregion

        static T[] Materialize<T>(IEnumerable<T> enumerable)
        {
            var list = new List<T>();
            foreach (var item in enumerable) list.Add(item);
            return list.ToArray();
        }
    }

    // Fixed-arity WhenAll fast paths. (The array/vector shapes and fixed-arity WhenAny live in
    // NextTask.Combine.Array.cs, on the same pooled-node engine.)
    internal abstract class CombinePromiseBase<TSelf, TResult> : INextTaskSource<TResult>, ITaskPoolNode<TSelf>
        where TSelf : CombinePromiseBase<TSelf, TResult>, new()
    {
        static TaskPool<TSelf> pool;
        static bool poolRegistered;

        TSelf nextNode;
        public ref TSelf NextNode => ref nextNode;

        protected NextTaskCompletionSourceCore<TResult> core;
        protected int remaining;
        protected int done;
        protected bool failed;

        protected static TSelf Rent(int count)
        {
            if (!poolRegistered)
            {
                poolRegistered = true;
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var result))
            {
                result = new TSelf();
            }
            TaskTracker.TrackActiveTask(result, 3);
            result.remaining = count;
            result.done = 0;
            result.failed = false;
            return result;
        }

        protected void Fail(Exception exception)
        {
            if (failed) return;
            failed = true;
            core.TrySetException(exception);
        }

        protected void FinishOne()
        {
            if (failed) return;
            if (++done == remaining)
            {
                core.TrySetResult(GetCombinedResult());
            }
        }

        protected abstract TResult GetCombinedResult();

        public NextTask<TResult> Task => new NextTask<TResult>(this, core.Version);

        public NextTaskStatus GetStatus(short token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, short token) =>
            core.OnCompleted(continuation, state, token);

        public TResult GetResult(short token)
        {
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                // Same contract as the loop promises: never return a still-live combiner to the pool.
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

        void INextTaskSource.GetResult(short token) => GetResult(token);

        void Return(short token)
        {
            if (token != core.Version) return; // stale token: already returned to pool.
            TaskTracker.RemoveTracking(this);
            core.Reset();
            ResetState();
            pool.TryPush((TSelf)(object)this);
        }

        protected virtual void ResetState() { }
    }

    internal sealed class WhenAllPromise2<T1, T2> : CombinePromiseBase<WhenAllPromise2<T1, T2>, (T1, T2)>
    {
        static readonly Action<object> s_done1 = state => ((WhenAllPromise2<T1, T2>)state).Done1();
        static readonly Action<object> s_done2 = state => ((WhenAllPromise2<T1, T2>)state).Done2();

        NextTask<T1>.Awaiter awaiter1;
        NextTask<T2>.Awaiter awaiter2;
        T1 result1;
        T2 result2;

        public static WhenAllPromise2<T1, T2> Create(NextTask<T1> task1, NextTask<T2> task2)
        {
            var promise = Rent(2);
            promise.Subscribe(task1, task2);
            return promise;
        }

        void Subscribe(NextTask<T1> task1, NextTask<T2> task2)
        {
            try
            {
                awaiter1 = task1.GetAwaiter();
                awaiter2 = task2.GetAwaiter();
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }

            if (awaiter1.IsCompleted) Done1();
            else awaiter1.SourceOnCompleted(s_done1, this);

            if (failed) return;

            if (awaiter2.IsCompleted) Done2();
            else awaiter2.SourceOnCompleted(s_done2, this);
        }

        void Done1()
        {
            if (failed) return;
            try { result1 = awaiter1.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done2()
        {
            if (failed) return;
            try { result2 = awaiter2.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        protected override (T1, T2) GetCombinedResult() => (result1, result2);

        protected override void ResetState()
        {
            awaiter1 = default;
            awaiter2 = default;
            result1 = default;
            result2 = default;
        }
    }

    internal sealed class WhenAllPromise3<T1, T2, T3> : CombinePromiseBase<WhenAllPromise3<T1, T2, T3>, (T1, T2, T3)>
    {
        static readonly Action<object> s_done1 = state => ((WhenAllPromise3<T1, T2, T3>)state).Done1();
        static readonly Action<object> s_done2 = state => ((WhenAllPromise3<T1, T2, T3>)state).Done2();
        static readonly Action<object> s_done3 = state => ((WhenAllPromise3<T1, T2, T3>)state).Done3();

        NextTask<T1>.Awaiter awaiter1;
        NextTask<T2>.Awaiter awaiter2;
        NextTask<T3>.Awaiter awaiter3;
        T1 result1;
        T2 result2;
        T3 result3;

        public static WhenAllPromise3<T1, T2, T3> Create(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            var promise = Rent(3);
            promise.Subscribe(task1, task2, task3);
            return promise;
        }

        void Subscribe(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            try
            {
                awaiter1 = task1.GetAwaiter();
                awaiter2 = task2.GetAwaiter();
                awaiter3 = task3.GetAwaiter();
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }

            if (awaiter1.IsCompleted) Done1();
            else awaiter1.SourceOnCompleted(s_done1, this);
            if (failed) return;

            if (awaiter2.IsCompleted) Done2();
            else awaiter2.SourceOnCompleted(s_done2, this);
            if (failed) return;

            if (awaiter3.IsCompleted) Done3();
            else awaiter3.SourceOnCompleted(s_done3, this);
        }

        void Done1()
        {
            if (failed) return;
            try { result1 = awaiter1.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done2()
        {
            if (failed) return;
            try { result2 = awaiter2.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done3()
        {
            if (failed) return;
            try { result3 = awaiter3.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        protected override (T1, T2, T3) GetCombinedResult() => (result1, result2, result3);

        protected override void ResetState()
        {
            awaiter1 = default;
            awaiter2 = default;
            awaiter3 = default;
            result1 = default;
            result2 = default;
            result3 = default;
        }
    }

    internal sealed class WhenAllPromise4<T1, T2, T3, T4> : CombinePromiseBase<WhenAllPromise4<T1, T2, T3, T4>, (T1, T2, T3, T4)>
    {
        static readonly Action<object> s_done1 = state => ((WhenAllPromise4<T1, T2, T3, T4>)state).Done1();
        static readonly Action<object> s_done2 = state => ((WhenAllPromise4<T1, T2, T3, T4>)state).Done2();
        static readonly Action<object> s_done3 = state => ((WhenAllPromise4<T1, T2, T3, T4>)state).Done3();
        static readonly Action<object> s_done4 = state => ((WhenAllPromise4<T1, T2, T3, T4>)state).Done4();

        NextTask<T1>.Awaiter awaiter1;
        NextTask<T2>.Awaiter awaiter2;
        NextTask<T3>.Awaiter awaiter3;
        NextTask<T4>.Awaiter awaiter4;
        T1 result1;
        T2 result2;
        T3 result3;
        T4 result4;

        public static WhenAllPromise4<T1, T2, T3, T4> Create(
            NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            var promise = Rent(4);
            promise.Subscribe(task1, task2, task3, task4);
            return promise;
        }

        void Subscribe(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            try
            {
                awaiter1 = task1.GetAwaiter();
                awaiter2 = task2.GetAwaiter();
                awaiter3 = task3.GetAwaiter();
                awaiter4 = task4.GetAwaiter();
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }

            if (awaiter1.IsCompleted) Done1();
            else awaiter1.SourceOnCompleted(s_done1, this);
            if (failed) return;

            if (awaiter2.IsCompleted) Done2();
            else awaiter2.SourceOnCompleted(s_done2, this);
            if (failed) return;

            if (awaiter3.IsCompleted) Done3();
            else awaiter3.SourceOnCompleted(s_done3, this);
            if (failed) return;

            if (awaiter4.IsCompleted) Done4();
            else awaiter4.SourceOnCompleted(s_done4, this);
        }

        void Done1()
        {
            if (failed) return;
            try { result1 = awaiter1.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done2()
        {
            if (failed) return;
            try { result2 = awaiter2.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done3()
        {
            if (failed) return;
            try { result3 = awaiter3.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        void Done4()
        {
            if (failed) return;
            try { result4 = awaiter4.GetResult(); }
            catch (Exception ex) { Fail(ex); return; }
            FinishOne();
        }

        protected override (T1, T2, T3, T4) GetCombinedResult() => (result1, result2, result3, result4);

        protected override void ResetState()
        {
            awaiter1 = default;
            awaiter2 = default;
            awaiter3 = default;
            awaiter4 = default;
            result1 = default;
            result2 = default;
            result3 = default;
            result4 = default;
        }
    }
}
