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
            var core = new CombineCorePromise(2);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            return UnwrapWhenAll<T1, T2>(core.Task);
        }

        public static NextTask<(T1, T2, T3)> WhenAll<T1, T2, T3>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
        {
            var core = new CombineCorePromise(3);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            core.Subscribe(task3, 2);
            return UnwrapWhenAll<T1, T2, T3>(core.Task);
        }

        public static NextTask<(T1, T2, T3, T4)> WhenAll<T1, T2, T3, T4>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
        {
            var core = new CombineCorePromise(4);
            core.Subscribe(task1, 0);
            core.Subscribe(task2, 1);
            core.Subscribe(task3, 2);
            core.Subscribe(task4, 3);
            return UnwrapWhenAll<T1, T2, T3, T4>(core.Task);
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

        static async NextTask<(T1, T2)> UnwrapWhenAll<T1, T2>(NextTask<object[]> task)
        {
            var r = await task;
            return ((T1)r[0], (T2)r[1]);
        }

        static async NextTask<(T1, T2, T3)> UnwrapWhenAll<T1, T2, T3>(NextTask<object[]> task)
        {
            var r = await task;
            return ((T1)r[0], (T2)r[1], (T3)r[2]);
        }

        static async NextTask<(T1, T2, T3, T4)> UnwrapWhenAll<T1, T2, T3, T4>(NextTask<object[]> task)
        {
            var r = await task;
            return ((T1)r[0], (T2)r[1], (T3)r[2], (T4)r[3]);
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
}
