#pragma warning disable CS1591
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Next.Tasks
{
    public readonly partial struct NextTask
    {
        /// <summary>
        /// Resume on the Unity main thread at <paramref name="timing"/>. Safe to call from any thread:
        /// the promise is queued on the player loop and its continuation runs there. It always takes at
        /// least one loop tick, even when called on the main thread (predictable timing beats a fast path
        /// that silently changes ordering).
        /// </summary>
        public static NextTask SwitchToMainThread(
            PlayerLoopTiming timing = PlayerLoopTiming.Update,
            CancellationToken cancellationToken = default)
        {
            return new NextTask(MainThreadSwitchPromise.Create(timing, cancellationToken, out var token), token);
        }

        /// <summary>
        /// Move the rest of this async method to the thread pool. Pair it with SwitchToMainThread before
        /// touching Unity objects again. This is an awaitable, not a NextTask: it never allocates a source.
        /// </summary>
        public static SwitchToThreadPoolAwaitable SwitchToThreadPool() => default;

        /// <summary>
        /// Run <paramref name="action"/> on the thread pool. The task completes on the pool thread, so the
        /// awaiting code continues there; await SwitchToMainThread() before touching Unity objects. A token
        /// that is already canceled skips the action; cancellation while it runs cannot stop it.
        /// </summary>
        public static NextTask RunOnThreadPool(Action action, CancellationToken cancellationToken = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
            var token = cancellationToken;
            ThreadPoolWorkItem.Schedule(() =>
            {
                if (token.IsCancellationRequested)
                {
                    source.TrySetCanceled(token);
                    return;
                }
                try
                {
                    action();
                    source.TrySetResult(AsyncUnit.Default);
                }
                catch (Exception ex)
                {
                    source.TrySetException(ex);
                }
            });
            return new NextTask(source, source.Version);
        }

        public static NextTask<T> RunOnThreadPool<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            var source = AutoResetNextTaskCompletionSource<T>.Create();
            var token = cancellationToken;
            ThreadPoolWorkItem.Schedule(() =>
            {
                if (token.IsCancellationRequested)
                {
                    source.TrySetCanceled(token);
                    return;
                }
                try
                {
                    source.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    source.TrySetException(ex);
                }
            });
            return new NextTask<T>(source, source.Version);
        }

        sealed class MainThreadSwitchPromise : LoopPromise<MainThreadSwitchPromise, AsyncUnit>
        {
            public static INextTaskSource Create(PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                core.TrySetResult(AsyncUnit.Default);
                return false;
            }

            protected override void ResetState() => cancellationToken = default;
        }
    }

    /// <summary>Awaitable that hands the continuation to the .NET thread pool.</summary>
    public readonly struct SwitchToThreadPoolAwaitable
    {
        public Awaiter GetAwaiter() => default;

        public readonly struct Awaiter : ICriticalNotifyCompletion
        {
            public bool IsCompleted => false;
            public void GetResult() { }
            public void OnCompleted(Action continuation) => ThreadPoolWorkItem.Schedule(continuation);
            public void UnsafeOnCompleted(Action continuation) => ThreadPoolWorkItem.Schedule(continuation);
        }
    }

    /// <summary>Pooled state for one thread-pool hop. The wait callback is cached per process.</summary>
    internal sealed class ThreadPoolWorkItem : ITaskPoolNode<ThreadPoolWorkItem>
    {
        static TaskPool<ThreadPoolWorkItem> pool;
        static bool poolRegistered;
        static readonly WaitCallback Invoke = state => ((ThreadPoolWorkItem)state).Run();

        ThreadPoolWorkItem nextNode;
        public ref ThreadPoolWorkItem NextNode => ref nextNode;

        Action continuation;

        ThreadPoolWorkItem() { }

        public static void Schedule(Action continuation)
        {
            if (!poolRegistered)
            {
                poolRegistered = true;
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var item))
            {
                item = new ThreadPoolWorkItem();
            }
            item.continuation = continuation;
            ThreadPool.QueueUserWorkItem(Invoke, item);
        }

        void Run()
        {
            var call = continuation;
            continuation = null;
            pool.TryPush(this);
            call?.Invoke();
        }
    }

    public static class TaskInteropExtensions
    {
        /// <summary>
        /// Bridge a BCL Task into a NextTask. By default the continuation is posted to the main thread, so
        /// awaiting it keeps Unity code on the main thread; pass false to continue on the completing thread.
        /// </summary>
        public static NextTask AsNextTask(this System.Threading.Tasks.Task task, bool continueOnMainThread = true)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
            var bridge = TaskBridge.Rent(task, source, continueOnMainThread);
            bridge.Subscribe();
            return new NextTask(source, source.Version);
        }

        public static NextTask<T> AsNextTask<T>(this Task<T> task, bool continueOnMainThread = true)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            var source = AutoResetNextTaskCompletionSource<T>.Create();
            var bridge = TaskBridge<T>.Rent(task, source, continueOnMainThread);
            bridge.Subscribe();
            return new NextTask<T>(source, source.Version);
        }
    }

    internal sealed class TaskBridge : ITaskPoolNode<TaskBridge>
    {
        static TaskPool<TaskBridge> pool;
        static bool poolRegistered;

        TaskBridge nextNode;
        public ref TaskBridge NextNode => ref nextNode;

        readonly Action run;
        readonly Action complete;
        System.Threading.Tasks.Task task;
        AutoResetNextTaskCompletionSource<AsyncUnit> source;
        bool mainThread;

        TaskBridge()
        {
            run = Run;
            complete = Complete;
        }

        public static TaskBridge Rent(System.Threading.Tasks.Task task, AutoResetNextTaskCompletionSource<AsyncUnit> source, bool mainThread)
        {
            if (!poolRegistered)
            {
                poolRegistered = true;
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var bridge)) bridge = new TaskBridge();
            bridge.task = task;
            bridge.source = source;
            bridge.mainThread = mainThread;
            return bridge;
        }

        public void Subscribe() => task.GetAwaiter().UnsafeOnCompleted(run);

        void Run()
        {
            if (mainThread) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, complete);
            else Complete();
        }

        void Complete()
        {
            var t = task;
            var s = source;
            task = null;
            source = null;
            pool.TryPush(this);

            if (t.IsCanceled) s.TrySetCanceled();
            else if (t.IsFaulted) s.TrySetException(t.Exception?.InnerException ?? new InvalidOperationException("Task faulted."));
            else s.TrySetResult(AsyncUnit.Default);
        }
    }

    internal sealed class TaskBridge<T> : ITaskPoolNode<TaskBridge<T>>
    {
        static TaskPool<TaskBridge<T>> pool;
        static bool poolRegistered;

        TaskBridge<T> nextNode;
        public ref TaskBridge<T> NextNode => ref nextNode;

        readonly Action run;
        readonly Action complete;
        Task<T> task;
        AutoResetNextTaskCompletionSource<T> source;
        bool mainThread;

        TaskBridge()
        {
            run = Run;
            complete = Complete;
        }

        public static TaskBridge<T> Rent(Task<T> task, AutoResetNextTaskCompletionSource<T> source, bool mainThread)
        {
            if (!poolRegistered)
            {
                poolRegistered = true;
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var bridge)) bridge = new TaskBridge<T>();
            bridge.task = task;
            bridge.source = source;
            bridge.mainThread = mainThread;
            return bridge;
        }

        public void Subscribe() => task.GetAwaiter().UnsafeOnCompleted(run);

        void Run()
        {
            if (mainThread) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, complete);
            else Complete();
        }

        void Complete()
        {
            var t = task;
            var s = source;
            task = null;
            source = null;
            pool.TryPush(this);

            if (t.IsCanceled) s.TrySetCanceled();
            else if (t.IsFaulted) s.TrySetException(t.Exception?.InnerException ?? new InvalidOperationException("Task faulted."));
            else s.TrySetResult(t.Result);
        }
    }
}
