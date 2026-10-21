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
            return WhenAllCore<T>(tasks);
        }

        public static NextTask<T[]> WhenAll<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks is NextTask<T>[] array) return WhenAll(array);
            return WhenAllCore<T>(Materialize(tasks));
        }

        public static NextTask WhenAll(params NextTask[] tasks)
        {
            if (tasks.Length == 0) return CompletedTask;
            return UnwrapWhenAllVoid(tasks);
        }

        public static NextTask WhenAll(IEnumerable<NextTask> tasks)
        {
            if (tasks is NextTask[] array) return WhenAll(array);
            return UnwrapWhenAllVoid(Materialize(tasks));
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

        static NextTask<T[]> WhenAllCore<T>(NextTask<T>[] tasks)
        {
            var core = new CombineCorePromise(tasks.Length);
            for (int i = 0; i < tasks.Length; i++) core.Subscribe(tasks[i], i);
            return UnwrapWhenAllArray<T>(core.Task);
        }

        static async NextTask<T[]> UnwrapWhenAllArray<T>(NextTask<object[]> task)
        {
            var boxed = await task;
            var result = new T[boxed.Length];
            for (int i = 0; i < boxed.Length; i++) result[i] = (T)boxed[i];
            return result;
        }

        static async NextTask UnwrapWhenAllVoid(NextTask[] tasks)
        {
            var core = new CombineCorePromise(tasks.Length);
            for (int i = 0; i < tasks.Length; i++) core.Subscribe(tasks[i].AsAsyncUnitNextTask(), i);
            await core.Task;
        }

        #endregion

        #region WhenAny

        /// <summary>Return value is winArgumentIndex.</summary>
        public static NextTask<int> WhenAny(params NextTask[] tasks)
        {
            if (tasks.Length == 0) throw new ArgumentException("The tasks argument contains no tasks.");
            var core = new WhenAnyCorePromise(tasks.Length);
            for (int i = 0; i < tasks.Length; i++) core.Subscribe(tasks[i].AsAsyncUnitNextTask(), i);
            return UnwrapWhenAnyIndex(core.Task);
        }

        /// <summary>Return value is winArgumentIndex.</summary>
        public static NextTask<int> WhenAny(IEnumerable<NextTask> tasks)
        {
            if (tasks is NextTask[] array) return WhenAny(array);
            var list = Materialize(tasks);
            if (list.Length == 0) throw new ArgumentException("The tasks argument contains no tasks.");
            var core = new WhenAnyCorePromise(list.Length);
            for (int i = 0; i < list.Length; i++) core.Subscribe(list[i].AsAsyncUnitNextTask(), i);
            return UnwrapWhenAnyIndex(core.Task);
        }

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(params NextTask<T>[] tasks)
        {
            if (tasks.Length == 0) throw new ArgumentException("The tasks argument contains no tasks.");
            return UnwrapWhenAny<T>(SubscribeAny(tasks));
        }

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks is NextTask<T>[] array) return WhenAny(array);
            var list = Materialize(tasks);
            if (list.Length == 0) throw new ArgumentException("The tasks argument contains no tasks.");
            return UnwrapWhenAny<T>(SubscribeAny(list));
        }

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2)> WhenAny<T1, T2>(NextTask<T1> task1, NextTask<T2> task2)
        {
            var core = new WhenAnyCorePromise(2);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            return UnwrapWhenAny<T1, T2>(core.Task);
        }

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3)> WhenAny<T1, T2, T3>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            var core = new WhenAnyCorePromise(3);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            core.Subscribe(task3, 2);
            return UnwrapWhenAny<T1, T2, T3>(core.Task);
        }

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3, T4 result4)> WhenAny<T1, T2, T3, T4>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            var core = new WhenAnyCorePromise(4);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            core.Subscribe(task3, 2);
            core.Subscribe(task4, 3);
            return UnwrapWhenAny<T1, T2, T3, T4>(core.Task);
        }

        static NextTask<(int, object)> SubscribeAny<T>(NextTask<T>[] tasks)
        {
            var core = new WhenAnyCorePromise(tasks.Length);
            for (int i = 0; i < tasks.Length; i++) core.Subscribe(tasks[i], i);
            return core.Task;
        }

        static async NextTask<int> UnwrapWhenAnyIndex(NextTask<(int, object)> task)
        {
            var (win, _) = await task;
            return win;
        }

        static async NextTask<(int, T)> UnwrapWhenAny<T>(NextTask<(int, object)> task)
        {
            var (win, value) = await task;
            return (win, (T)value);
        }

        static async NextTask<(int, T1, T2)> UnwrapWhenAny<T1, T2>(NextTask<(int, object)> task)
        {
            var (win, value) = await task;
            return (win, win == 0 ? (T1)value : default, win == 1 ? (T2)value : default);
        }

        static async NextTask<(int, T1, T2, T3)> UnwrapWhenAny<T1, T2, T3>(NextTask<(int, object)> task)
        {
            var (win, value) = await task;
            return (win, win == 0 ? (T1)value : default, win == 1 ? (T2)value : default, win == 2 ? (T3)value : default);
        }

        static async NextTask<(int, T1, T2, T3, T4)> UnwrapWhenAny<T1, T2, T3, T4>(NextTask<(int, object)> task)
        {
            var (win, value) = await task;
            return (win, win == 0 ? (T1)value : default, win == 1 ? (T2)value : default, win == 2 ? (T3)value : default, win == 3 ? (T4)value : default);
        }

        #endregion

        static T[] Materialize<T>(IEnumerable<T> enumerable)
        {
            var list = new List<T>();
            foreach (var item in enumerable) list.Add(item);
            return list.ToArray();
        }

        // Shared engine: collects the first exception, otherwise completes when all sources finish.
        // Results are held boxed (WhenAll/WhenAny are cold-path APIs).
        sealed class CombineCorePromise : INextTaskSource<object[]>
        {
            readonly object[] results;
            readonly int taskCount;
            int completedCount;
            NextTaskCompletionSourceCore<object[]> core;

            public CombineCorePromise(int taskCount)
            {
                this.taskCount = taskCount;
                results = new object[taskCount];
                TaskTracker.TrackActiveTask(this, 3);
                if (taskCount == 0) core.TrySetResult(results);
            }

            public NextTask<object[]> Task => new NextTask<object[]>(this, core.Version);

            public void Subscribe<T>(NextTask<T> task, int index)
            {
                NextTask<T>.Awaiter awaiter;
                try
                {
                    awaiter = task.GetAwaiter();
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return;
                }

                if (awaiter.IsCompleted)
                {
                    Continue(this, awaiter, index);
                }
                else
                {
                    awaiter.SourceOnCompleted(state =>
                    {
                        var t = ((CombineCorePromise, NextTask<T>.Awaiter, int))state;
                        Continue(t.Item1, t.Item2, t.Item3);
                    }, (this, awaiter, index));
                }
            }

            static void Continue<T>(CombineCorePromise self, in NextTask<T>.Awaiter awaiter, int index)
            {
                try
                {
                    self.results[index] = awaiter.GetResult();
                }
                catch (Exception ex)
                {
                    self.core.TrySetException(ex);
                    return;
                }
                if (Interlocked.Increment(ref self.completedCount) == self.taskCount)
                {
                    self.core.TrySetResult(self.results);
                }
            }

            public object[] GetResult(short token)
            {
                TaskTracker.RemoveTracking(this);
                return core.GetResult(token);
            }

            void INextTaskSource.GetResult(short token) => GetResult(token);

            public NextTaskStatus GetStatus(short token) => core.GetStatus(token);

            public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

            public void OnCompleted(Action<object> continuation, object state, short token) => core.OnCompleted(continuation, state, token);
        }

        // Shared engine: first successful source wins (index + boxed result); any exception wins immediately.
        sealed class WhenAnyCorePromise : INextTaskSource<(int, object)>
        {
            readonly int taskCount;
            int completedCount;
            NextTaskCompletionSourceCore<(int, object)> core;

            public WhenAnyCorePromise(int taskCount)
            {
                if (taskCount == 0) throw new ArgumentException("The tasks argument contains no tasks.");
                this.taskCount = taskCount;
                TaskTracker.TrackActiveTask(this, 3);
            }

            public NextTask<(int, object)> Task => new NextTask<(int, object)>(this, core.Version);

            public void Subscribe<T>(NextTask<T> task, int index)
            {
                NextTask<T>.Awaiter awaiter;
                try
                {
                    awaiter = task.GetAwaiter();
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return;
                }

                if (awaiter.IsCompleted)
                {
                    Continue(this, awaiter, index);
                }
                else
                {
                    awaiter.SourceOnCompleted(state =>
                    {
                        var t = ((WhenAnyCorePromise, NextTask<T>.Awaiter, int))state;
                        Continue(t.Item1, t.Item2, t.Item3);
                    }, (this, awaiter, index));
                }
            }

            static void Continue<T>(WhenAnyCorePromise self, in NextTask<T>.Awaiter awaiter, int index)
            {
                T value;
                try
                {
                    value = awaiter.GetResult();
                }
                catch (Exception ex)
                {
                    self.core.TrySetException(ex);
                    return;
                }
                if (Interlocked.Increment(ref self.completedCount) == 1)
                {
                    self.core.TrySetResult((index, (object)value));
                }
            }

            public (int, object) GetResult(short token)
            {
                TaskTracker.RemoveTracking(this);
                return core.GetResult(token);
            }

            void INextTaskSource.GetResult(short token) => GetResult(token);

            public NextTaskStatus GetStatus(short token) => core.GetStatus(token);

            public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

            public void OnCompleted(Action<object> continuation, object state, short token) => core.OnCompleted(continuation, state, token);
        }
    }

    // Strongly-typed, pooled combiner base for the fixed-arity WhenAll/WhenAny fast paths.
    // The array/IEnumerable engine stays on object[] and boxing; these avoid both, plus the
    // extra async unwrap that the tuple overloads used to go through.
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
