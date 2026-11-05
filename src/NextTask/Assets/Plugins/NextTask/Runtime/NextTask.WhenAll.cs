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
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            if (tasks.Length == 0) return NextTask.FromResult(Array.Empty<T>());
            return WhenAllArrayPromise<T>.Create(tasks, out _);
        }

        public static NextTask<T[]> WhenAll<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            // A sequence with a count is subscribed straight from the sequence: no intermediate array, so the
            // only allocation is the result array the caller asked for.
            if (tasks is IList<NextTask<T>> list)
            {
                if (list.Count == 0) return NextTask.FromResult(Array.Empty<T>());
                return WhenAllArrayPromise<T>.Create(list, out _);
            }
            var materialized = Materialize(tasks);
            if (materialized.Length == 0) return NextTask.FromResult(Array.Empty<T>());
            return WhenAllArrayPromise<T>.Create(materialized, out _);
        }

        public static NextTask WhenAll(params NextTask[] tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            if (tasks.Length == 0) return CompletedTask;
            return WhenAllArrayPromise.Create(tasks, out _);
        }

        public static NextTask WhenAll(IEnumerable<NextTask> tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            if (tasks is IList<NextTask> list)
            {
                if (list.Count == 0) return CompletedTask;
                return WhenAllArrayPromise.Create(list, out _);
            }
            var materialized = Materialize(tasks);
            if (materialized.Length == 0) return CompletedTask;
            return WhenAllArrayPromise.Create(materialized, out _);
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
        public static NextTask<int> WhenAny(params NextTask[] tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            return WhenAnyArrayPromise.Create(tasks, out _);
        }

        /// <summary>Return value is winArgumentIndex.</summary>
        public static NextTask<int> WhenAny(IEnumerable<NextTask> tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            if (tasks is IList<NextTask> list) return WhenAnyArrayPromise.Create(list, out _);
            return WhenAnyArrayPromise.Create(Materialize(tasks), out _);
        }

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(params NextTask<T>[] tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            return WhenAnyArrayPromise<T>.Create(tasks, out _);
        }

        /// <summary>Return value is (winArgumentIndex, result).</summary>
        public static NextTask<(int winArgumentIndex, T result)> WhenAny<T>(IEnumerable<NextTask<T>> tasks)
        {
            if (tasks == null) throw new ArgumentNullException(nameof(tasks));
            if (tasks is IList<NextTask<T>> list) return WhenAnyArrayPromise<T>.Create(list, out _);
            return WhenAnyArrayPromise<T>.Create(Materialize(tasks), out _);
        }

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2)> WhenAny<T1, T2>(NextTask<T1> task1, NextTask<T2> task2)
            => WhenAnyPromise2<T1, T2>.Create(task1, task2).Task;

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3)> WhenAny<T1, T2, T3>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3)
            => WhenAnyPromise3<T1, T2, T3>.Create(task1, task2, task3).Task;

        public static NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3, T4 result4)> WhenAny<T1, T2, T3, T4>(NextTask<T1> task1, NextTask<T2> task2, NextTask<T3> task3, NextTask<T4> task4)
            => WhenAnyPromise4<T1, T2, T3, T4>.Create(task1, task2, task3, task4).Task;

        #endregion

        /// <summary>
        /// An exact-size array for a sequence that has no index. An <see cref="ICollection{T}"/> (List,
        /// HashSet, a queue) is copied straight into an array of its own size with one allocation; only a
        /// lazy sequence grows a List and then pays for the copy.
        /// </summary>
        static T[] Materialize<T>(IEnumerable<T> enumerable)
        {
            if (enumerable is ICollection<T> collection)
            {
                if (collection.Count == 0) return Array.Empty<T>();
                var exact = new T[collection.Count];
                collection.CopyTo(exact, 0);
                return exact;
            }

            var list = new List<T>();
            foreach (var item in enumerable) list.Add(item);
            return list.ToArray();
        }
    }

    // Fixed-arity WhenAll. Same pooled subscription node and generation guard as the array shapes
    // (see CombinePromiseBase in NextTask.Combine.Array.cs); only the result shape differs. Sharing the
    // engine is what keeps a stale child callback from touching a later tenant of the pooled instance,
    // and what makes every subscribed child get consumed even after the aggregate has faulted.
    internal sealed class WhenAllPromise2<T1, T2> : CombinePromiseBase<WhenAllPromise2<T1, T2>, (T1, T2)>
    {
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
            var epoch = generation;
            var s1 = task1.SourceOrNull;
            if (s1 == null)
            {
                result1 = task1.CompletedResult;
                Bump();
            }
            else
            {
                CombineSubscribe.TrySubscribe(Self, s1, task1.Token, 0, epoch);
            }

            var s2 = task2.SourceOrNull;
            if (s2 == null)
            {
                result2 = task2.CompletedResult;
                Bump();
            }
            else
            {
                CombineSubscribe.TrySubscribe(Self, s2, task2.Token, 1, epoch);
            }
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            if (index == 0) result1 = ((INextTaskSource<T1>)source).GetResult(token);
            else result2 = ((INextTaskSource<T2>)source).GetResult(token);
        }

        protected override void Deliver() => core.TrySetResult((result1, result2));

        protected override void ResetState()
        {
            result1 = default;
            result2 = default;
        }
    }

    internal sealed class WhenAllPromise3<T1, T2, T3> : CombinePromiseBase<WhenAllPromise3<T1, T2, T3>, (T1, T2, T3)>
    {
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
            var epoch = generation;

            var s1 = task1.SourceOrNull;
            if (s1 == null) { result1 = task1.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s1, task1.Token, 0, epoch);

            var s2 = task2.SourceOrNull;
            if (s2 == null) { result2 = task2.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s2, task2.Token, 1, epoch);

            var s3 = task3.SourceOrNull;
            if (s3 == null) { result3 = task3.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s3, task3.Token, 2, epoch);
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            switch (index)
            {
                case 0: result1 = ((INextTaskSource<T1>)source).GetResult(token); break;
                case 1: result2 = ((INextTaskSource<T2>)source).GetResult(token); break;
                default: result3 = ((INextTaskSource<T3>)source).GetResult(token); break;
            }
        }

        protected override void Deliver() => core.TrySetResult((result1, result2, result3));

        protected override void ResetState()
        {
            result1 = default;
            result2 = default;
            result3 = default;
        }
    }

    internal sealed class WhenAllPromise4<T1, T2, T3, T4>
        : CombinePromiseBase<WhenAllPromise4<T1, T2, T3, T4>, (T1, T2, T3, T4)>
    {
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
            var epoch = generation;

            var s1 = task1.SourceOrNull;
            if (s1 == null) { result1 = task1.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s1, task1.Token, 0, epoch);

            var s2 = task2.SourceOrNull;
            if (s2 == null) { result2 = task2.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s2, task2.Token, 1, epoch);

            var s3 = task3.SourceOrNull;
            if (s3 == null) { result3 = task3.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s3, task3.Token, 2, epoch);

            var s4 = task4.SourceOrNull;
            if (s4 == null) { result4 = task4.CompletedResult; Bump(); }
            else CombineSubscribe.TrySubscribe(Self, s4, task4.Token, 3, epoch);
        }

        protected override void OnOneCompleted(INextTaskSource source, int token, int index)
        {
            switch (index)
            {
                case 0: result1 = ((INextTaskSource<T1>)source).GetResult(token); break;
                case 1: result2 = ((INextTaskSource<T2>)source).GetResult(token); break;
                case 2: result3 = ((INextTaskSource<T3>)source).GetResult(token); break;
                default: result4 = ((INextTaskSource<T4>)source).GetResult(token); break;
            }
        }

        protected override void Deliver() => core.TrySetResult((result1, result2, result3, result4));

        protected override void ResetState()
        {
            result1 = default;
            result2 = default;
            result3 = default;
            result4 = default;
        }
    }
}
