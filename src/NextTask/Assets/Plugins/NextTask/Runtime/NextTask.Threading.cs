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
        /// Resume on the Unity main thread at <paramref name="timing"/>. The continuation is always posted
        /// to the player loop (never invoked inline), so it cannot run on the calling pool thread even if
        /// the loop ticks before the awaiter subscribes. Safe from any thread; always takes at least one
        /// tick. A cancelled token is observed by GetResult on the main thread, like every other wait.
        /// </summary>
        public static SwitchToMainThreadAwaitable SwitchToMainThread(
            PlayerLoopTiming timing = PlayerLoopTiming.Update,
            CancellationToken cancellationToken = default)
        {
            return new SwitchToMainThreadAwaitable(timing, cancellationToken);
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

    }

    /// <summary>
    /// Posts the continuation to the player loop. Deliberately an awaitable rather than a promise: a
    /// source can complete between "schedule" and "subscribe", and a promise would then resume the state
    /// machine inline on the calling thread — for a main-thread hop that is the wrong thread.
    /// </summary>
    public readonly struct SwitchToMainThreadAwaitable
    {
        readonly PlayerLoopTiming timing;
        readonly CancellationToken cancellationToken;

        public SwitchToMainThreadAwaitable(PlayerLoopTiming timing, CancellationToken cancellationToken)
        {
            this.timing = timing;
            this.cancellationToken = cancellationToken;
        }

        public Awaiter GetAwaiter() => new Awaiter(timing, cancellationToken);

        public readonly struct Awaiter : ICriticalNotifyCompletion
        {
            readonly PlayerLoopTiming timing;
            readonly CancellationToken cancellationToken;

            public Awaiter(PlayerLoopTiming timing, CancellationToken cancellationToken)
            {
                this.timing = timing;
                this.cancellationToken = cancellationToken;
            }

            /// <summary>Never complete at await time: the continuation is always posted.</summary>
            public bool IsCompleted => false;

            public void GetResult()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            public void OnCompleted(Action continuation) => PlayerLoopHelper.AddContinuation(timing, continuation);
            public void UnsafeOnCompleted(Action continuation) => PlayerLoopHelper.AddContinuation(timing, continuation);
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
        static int poolRegistered;
        static readonly WaitCallback Invoke = state => ((ThreadPoolWorkItem)state).Run();

        ThreadPoolWorkItem nextNode;
        public ref ThreadPoolWorkItem NextNode => ref nextNode;

        Action continuation;

        ThreadPoolWorkItem() { }

        public static void Schedule(Action continuation)
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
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
        public static NextTask AsNextTask(this Task task, bool continueOnMainThread = true)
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
        static int poolRegistered;

        TaskBridge nextNode;
        public ref TaskBridge NextNode => ref nextNode;

        readonly Action run;
        readonly Action complete;
        Task task;
        AutoResetNextTaskCompletionSource<AsyncUnit> source;
        bool mainThread;

        TaskBridge()
        {
            run = Run;
            complete = Complete;
        }

        public static TaskBridge Rent(Task task, AutoResetNextTaskCompletionSource<AsyncUnit> source, bool mainThread)
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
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
            if (!mainThread)
            {
                Complete();
                return;
            }
            try
            {
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, complete);
            }
            catch (Exception ex)
            {
                // No player loop to post to (host or a custom loop that was never initialized). Fail the
                // awaitable here; an exception escaping this pool callback would crash the process.
                var s = source;
                source = null;
                task = null;
                pool.TryPush(this);
                s.TrySetException(ex);
            }
        }

        void Complete()
        {
            var t = task;
            var s = source;
            task = null;
            source = null;
            pool.TryPush(this);

            if (t.IsCanceled)
            {
                var cancellationToken = default(CancellationToken);
                try { t.GetAwaiter().GetResult(); }
                catch (OperationCanceledException ex) { cancellationToken = ex.CancellationToken; }
                s.TrySetCanceled(cancellationToken);
            }
            else if (t.IsFaulted) s.TrySetException(t.Exception?.InnerException ?? new InvalidOperationException("Task faulted."));
            else s.TrySetResult(AsyncUnit.Default);
        }
    }

    internal sealed class TaskBridge<T> : ITaskPoolNode<TaskBridge<T>>
    {
        static TaskPool<TaskBridge<T>> pool;
        static int poolRegistered;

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
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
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
            if (!mainThread)
            {
                Complete();
                return;
            }
            try
            {
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, complete);
            }
            catch (Exception ex)
            {
                // No player loop to post to (host or a custom loop that was never initialized). Fail the
                // awaitable here; an exception escaping this pool callback would crash the process.
                var s = source;
                source = null;
                task = null;
                pool.TryPush(this);
                s.TrySetException(ex);
            }
        }

        void Complete()
        {
            var t = task;
            var s = source;
            task = null;
            source = null;
            pool.TryPush(this);

            if (t.IsCanceled)
            {
                var cancellationToken = default(CancellationToken);
                try { t.GetAwaiter().GetResult(); }
                catch (OperationCanceledException ex) { cancellationToken = ex.CancellationToken; }
                s.TrySetCanceled(cancellationToken);
            }
            else if (t.IsFaulted) s.TrySetException(t.Exception?.InnerException ?? new InvalidOperationException("Task faulted."));
            else s.TrySetResult(t.Result);
        }
    }
}
