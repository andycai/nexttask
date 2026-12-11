#pragma warning disable CS1591
using System;
using System.Diagnostics;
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
            var bridge = TaskBridge<AsyncUnit>.Rent(task, source, continueOnMainThread);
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

        /// <summary>
        /// Bridge a NextTask into a BCL Task. The returned Task is completed by the player loop, so it
        /// resumes on the main thread. As with awaiting the NextTask directly, the source is consumed
        /// exactly once: do not await the NextTask after calling this.
        /// </summary>
        public static Task AsTask(this NextTask task)
        {
            if (task.Status.IsCompleted()) return CompletedAsTask(task);

            var completion = new TaskCompletionSource<bool>();
            var captured = task;
            captured.GetAwaiter().UnsafeOnCompleted(() =>
            {
                try
                {
                    captured.GetAwaiter().GetResult();
                    completion.TrySetResult(true);
                }
                catch (OperationCanceledException canceled)
                {
                    SetCanceled(completion, canceled);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
            return completion.Task;
        }

        public static Task<T> AsTask<T>(this NextTask<T> task)
        {
            if (task.Status.IsCompleted()) return CompletedAsTask(task);

            var completion = new TaskCompletionSource<T>();
            var captured = task;
            captured.GetAwaiter().UnsafeOnCompleted(() =>
            {
                try
                {
                    completion.TrySetResult(captured.GetAwaiter().GetResult());
                }
                catch (OperationCanceledException canceled)
                {
                    SetCanceled(completion, canceled);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
            return completion.Task;
        }

        static Task CompletedAsTask(NextTask task)
        {
            try
            {
                task.GetAwaiter().GetResult();
                return Task.CompletedTask;
            }
            catch (OperationCanceledException canceled)
            {
                return CanceledTask(canceled.CancellationToken);
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        static Task<T> CompletedAsTask<T>(NextTask<T> task)
        {
            try
            {
                return Task.FromResult(task.GetAwaiter().GetResult());
            }
            catch (OperationCanceledException canceled)
            {
                return CanceledTask<T>(canceled.CancellationToken);
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        // Task.FromCanceled rejects a token that is not actually canceled; a NextTask can be canceled
        // with a default token, so substitute an equivalent canceled one instead of throwing here.
        static Task CanceledTask(CancellationToken token)
            => Task.FromCanceled(token.IsCancellationRequested ? token : new CancellationToken(canceled: true));

        static Task<T> CanceledTask<T>(CancellationToken token)
            => Task.FromCanceled<T>(token.IsCancellationRequested ? token : new CancellationToken(canceled: true));

        static void SetCanceled(TaskCompletionSource<bool> completion, OperationCanceledException canceled)
        {
            if (canceled.CancellationToken.IsCancellationRequested) completion.TrySetCanceled(canceled.CancellationToken);
            else completion.TrySetCanceled();
        }

        static void SetCanceled<T>(TaskCompletionSource<T> completion, OperationCanceledException canceled)
        {
            if (canceled.CancellationToken.IsCancellationRequested) completion.TrySetCanceled(canceled.CancellationToken);
            else completion.TrySetCanceled();
        }
    }

    // One bridge for both Task and Task<T>: the two bodies were identical line for line except for what
    // they read off the finished task, and the result type is already a type parameter here -- a void
    // bridge is a bridge over AsyncUnit. The read below costs one type test per completion and buys back
    // a whole duplicate class.
    internal sealed class TaskBridge<TResult> : ITaskPoolNode<TaskBridge<TResult>>
    {
        static TaskPool<TaskBridge<TResult>> pool;
        static int poolRegistered;

        TaskBridge<TResult> nextNode;
        public ref TaskBridge<TResult> NextNode => ref nextNode;

        readonly Action run;
        readonly Action complete;
        Task task;
        AutoResetNextTaskCompletionSource<TResult> source;
        bool mainThread;

        TaskBridge()
        {
            run = Run;
            complete = Complete;
        }

        public static TaskBridge<TResult> Rent(Task task, AutoResetNextTaskCompletionSource<TResult> source, bool mainThread)
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var bridge)) bridge = new TaskBridge<TResult>();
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
            else if (t is Task<TResult> typed) s.TrySetResult(typed.Result);
            else
            {
                // Unreachable unless Rent(Task) was handed a bridge whose TResult is not AsyncUnit — the
                // only such hand-off is the void AsNextTask overload. AsyncUnit has exactly one value and
                // that value is default, which is why a miss and a read would agree here anyway; the assert
                // keeps that pairing a checked invariant instead of a convention.
                Debug.Assert(typeof(TResult) == typeof(AsyncUnit));
                s.TrySetResult(default);
            }
        }
    }
}
