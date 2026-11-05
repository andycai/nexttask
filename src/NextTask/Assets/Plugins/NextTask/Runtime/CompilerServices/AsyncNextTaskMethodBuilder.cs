#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;

namespace Next.Tasks.CompilerServices
{
#if ENABLE_IL2CPP
    /// <summary>
    /// The IL2CPP deferral (a workaround for a codegen bug: calling another class's method from a
    /// struct's method) can throw — `AddAction` rejects a loop that was never initialized and a timing
    /// that was not injected. Three of the four call sites run inside a `finally` or before the
    /// unobserved-exception publish, so a throw there replaced a successful await's result and skipped
    /// the publish; the runner also never went back to its pool. The fallback is what the non-IL2CPP
    /// build does: return immediately. If the continuation happened to be registered before the throw,
    /// the scheduled call is rejected by the token check, so the instance still cannot be pooled twice.
    /// </summary>
    internal static class DeferredReturn
    {
        public static void Schedule(Action returnDelegate)
        {
            try
            {
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPostLateUpdate, returnDelegate);
            }
            catch
            {
                returnDelegate();
            }
        }
    }
#endif

    internal interface IStateMachineRunner
    {
        Action MoveNext { get; }
        void Return();

#if ENABLE_IL2CPP
        Action ReturnAction { get; }
#endif
    }

    internal interface IStateMachineRunnerPromise : INextTaskSource
    {
        Action MoveNext { get; }
        NextTask Task { get; }
        void SetResult();
        void SetException(Exception exception);
    }

    internal interface IStateMachineRunnerPromise<T> : INextTaskSource<T>
    {
        Action MoveNext { get; }
        NextTask<T> Task { get; }
        void SetResult(T result);
        void SetException(Exception exception);
    }

    // Fire-and-forget runner for async NextTaskVoid methods.
    internal sealed class AsyncNextTaskVoid<TStateMachine> : IStateMachineRunner, INextTaskSource, ITaskPoolNode<AsyncNextTaskVoid<TStateMachine>>
        where TStateMachine : IAsyncStateMachine
    {
        static TaskPool<AsyncNextTaskVoid<TStateMachine>> pool;
        static int poolRegistered;

        static void EnsurePoolRegistered()
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        TStateMachine stateMachine;
        bool returned;

        public Action MoveNext { get; }

        public AsyncNextTaskVoid()
        {
            MoveNext = Run;
#if ENABLE_IL2CPP
            ReturnAction = Return;
#endif
        }

#if ENABLE_IL2CPP
        public Action ReturnAction { get; }
#endif

        public static void SetStateMachine(ref TStateMachine stateMachine, ref IStateMachineRunner runnerFieldRef)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var result))
            {
                result = new AsyncNextTaskVoid<TStateMachine>();
            }
            TaskTracker.TrackActiveTask(result, 3);

            runnerFieldRef = result; // set runner before copied.
            result.returned = false;
            result.stateMachine = stateMachine; // copy struct StateMachine (in release build).
        }

        AsyncNextTaskVoid<TStateMachine> nextNode;
        public ref AsyncNextTaskVoid<TStateMachine> NextNode => ref nextNode;

        public void Return()
        {
            // Guarded like the promise runners: SetResult/SetException must not push the same
            // instance twice (which would hand one instance to two renters later).
            if (returned) return;
            returned = true;
            TaskTracker.RemoveTracking(this);
            stateMachine = default;
            pool.TryPush(this);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Run()
        {
            stateMachine.MoveNext();
        }

        // dummy INextTaskSource implementation for TaskTracker.

        NextTaskStatus INextTaskSource.GetStatus(int token) => NextTaskStatus.Pending;

        NextTaskStatus INextTaskSource.UnsafeGetStatus() => NextTaskStatus.Pending;

        void INextTaskSource.OnCompleted(Action<object> continuation, object state, int token) { }

        void INextTaskSource.GetResult(int token) { }
    }

    internal sealed class AsyncNextTask<TStateMachine> : IStateMachineRunnerPromise, INextTaskSource, ITaskPoolNode<AsyncNextTask<TStateMachine>>
        where TStateMachine : IAsyncStateMachine
    {
        static TaskPool<AsyncNextTask<TStateMachine>> pool;
        static int poolRegistered;

        static void EnsurePoolRegistered()
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        public Action MoveNext { get; }

        TStateMachine stateMachine;
        NextTaskCompletionSourceCore<AsyncUnit> core;

        AsyncNextTask()
        {
            MoveNext = Run;
#if ENABLE_IL2CPP
            returnDelegate = ReturnDeferred;
#endif
        }

#if ENABLE_IL2CPP
        readonly Action returnDelegate;

        // The deferred return carries the version token captured at consumption time, so the token
        // is still validated by Return() when the continuation finally runs on the player loop.
        int returnToken;

        void ReturnDeferred() => Return(returnToken);
#endif

        public static void SetStateMachine(ref TStateMachine stateMachine, ref IStateMachineRunnerPromise runnerPromiseFieldRef)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var result))
            {
                result = new AsyncNextTask<TStateMachine>();
            }
            TaskTracker.TrackActiveTask(result, 3);

            runnerPromiseFieldRef = result; // set runner before copied.
            result.stateMachine = stateMachine;
        }

        AsyncNextTask<TStateMachine> nextNode;
        public ref AsyncNextTask<TStateMachine> NextNode => ref nextNode;

        void Return(int token)
        {
            if (token != core.Version) return; // stale token: already returned to pool; never double-push.
            TaskTracker.RemoveTracking(this);
            core.Reset();
            stateMachine = default;
            pool.TryPush(this);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Run()
        {
            stateMachine.MoveNext();
        }

        public NextTask Task
        {
            [DebuggerHidden]
            get => new NextTask(this, core.Version);
        }

        [DebuggerHidden]
        public void SetResult() => core.TrySetResult(AsyncUnit.Default);

        [DebuggerHidden]
        public void SetException(Exception exception) => core.TrySetException(exception);

        [DebuggerHidden]
        public void GetResult(int token)
        {
            // Never release a runner that has not completed: its real consumer still holds this token.
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
            try
            {
                core.GetResult(token);
            }
            finally
            {
#if ENABLE_IL2CPP
                // workaround for IL2CPP bug (calling methods of another class from a struct's method).
                returnToken = token;
                DeferredReturn.Schedule(returnDelegate);
#else
                Return(token);
#endif
            }
        }

        [DebuggerHidden]
        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);

        [DebuggerHidden]
        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        [DebuggerHidden]
        public void OnCompleted(Action<object> continuation, object state, int token) => core.OnCompleted(continuation, state, token);
    }

    internal sealed class AsyncNextTask<TStateMachine, T> : IStateMachineRunnerPromise<T>, INextTaskSource<T>, ITaskPoolNode<AsyncNextTask<TStateMachine, T>>
        where TStateMachine : IAsyncStateMachine
    {
        static TaskPool<AsyncNextTask<TStateMachine, T>> pool;
        static int poolRegistered;

        static void EnsurePoolRegistered()
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        public Action MoveNext { get; }

        TStateMachine stateMachine;
        NextTaskCompletionSourceCore<T> core;

        AsyncNextTask()
        {
            MoveNext = Run;
#if ENABLE_IL2CPP
            returnDelegate = ReturnDeferred;
#endif
        }

#if ENABLE_IL2CPP
        readonly Action returnDelegate;

        // See AsyncNextTask<TStateMachine>: the deferred return keeps and re-validates its token.
        int returnToken;

        void ReturnDeferred() => Return(returnToken);
#endif

        public static void SetStateMachine(ref TStateMachine stateMachine, ref IStateMachineRunnerPromise<T> runnerPromiseFieldRef)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var result))
            {
                result = new AsyncNextTask<TStateMachine, T>();
            }
            TaskTracker.TrackActiveTask(result, 3);

            runnerPromiseFieldRef = result; // set runner before copied.
            result.stateMachine = stateMachine;
        }

        AsyncNextTask<TStateMachine, T> nextNode;
        public ref AsyncNextTask<TStateMachine, T> NextNode => ref nextNode;

        void Return(int token)
        {
            if (token != core.Version) return; // stale token: already returned to pool; never double-push.
            TaskTracker.RemoveTracking(this);
            core.Reset();
            stateMachine = default;
            pool.TryPush(this);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Run()
        {
            stateMachine.MoveNext();
        }

        public NextTask<T> Task
        {
            [DebuggerHidden]
            get => new NextTask<T>(this, core.Version);
        }

        [DebuggerHidden]
        public void SetResult(T result) => core.TrySetResult(result);

        [DebuggerHidden]
        public void SetException(Exception exception) => core.TrySetException(exception);

        [DebuggerHidden]
        public T GetResult(int token)
        {
            // Never release a runner that has not completed: its real consumer still holds this token.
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
#if ENABLE_IL2CPP
                returnToken = token;
                DeferredReturn.Schedule(returnDelegate);
#else
                Return(token);
#endif
            }
        }

        [DebuggerHidden]
        void INextTaskSource.GetResult(int token) => GetResult(token);

        [DebuggerHidden]
        public NextTaskStatus GetStatus(int token) => core.GetStatus(token);

        [DebuggerHidden]
        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        [DebuggerHidden]
        public void OnCompleted(Action<object> continuation, object state, int token) => core.OnCompleted(continuation, state, token);
    }

    [StructLayout(LayoutKind.Auto)]
    public struct AsyncNextTaskMethodBuilder
    {
        IStateMachineRunnerPromise runnerPromise;
        Exception ex;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static AsyncNextTaskMethodBuilder Create() => default;

        public NextTask Task
        {
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (runnerPromise != null)
                {
                    return runnerPromise.Task;
                }
                else if (ex != null)
                {
                    return NextTask.FromException(ex);
                }
                else
                {
                    return NextTask.CompletedTask;
                }
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetException(Exception exception)
        {
            if (runnerPromise == null)
            {
                ex = exception;
            }
            else
            {
                runnerPromise.SetException(exception);
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetResult()
        {
            runnerPromise?.SetResult();
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : INotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runnerPromise == null)
            {
                AsyncNextTask<TStateMachine>.SetStateMachine(ref stateMachine, ref runnerPromise);
            }

            awaiter.OnCompleted(runnerPromise.MoveNext);
        }

        [DebuggerHidden]
        [SecuritySafeCritical]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : ICriticalNotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runnerPromise == null)
            {
                AsyncNextTask<TStateMachine>.SetStateMachine(ref stateMachine, ref runnerPromise);
            }

            awaiter.UnsafeOnCompleted(runnerPromise.MoveNext);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Start<TStateMachine>(ref TStateMachine stateMachine)
            where TStateMachine : IAsyncStateMachine
        {
            stateMachine.MoveNext();
        }

        [DebuggerHidden]
        public void SetStateMachine(IAsyncStateMachine stateMachine)
        {
            // don't use boxed stateMachine.
        }
    }

    [StructLayout(LayoutKind.Auto)]
    public struct AsyncNextTaskMethodBuilder<T>
    {
        IStateMachineRunnerPromise<T> runnerPromise;
        Exception ex;
        T result;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static AsyncNextTaskMethodBuilder<T> Create() => default;

        public NextTask<T> Task
        {
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (runnerPromise != null)
                {
                    return runnerPromise.Task;
                }
                else if (ex != null)
                {
                    return NextTask.FromException<T>(ex);
                }
                else
                {
                    return NextTask.FromResult(result);
                }
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetException(Exception exception)
        {
            if (runnerPromise == null)
            {
                ex = exception;
            }
            else
            {
                runnerPromise.SetException(exception);
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetResult(T result)
        {
            if (runnerPromise == null)
            {
                this.result = result;
            }
            else
            {
                runnerPromise.SetResult(result);
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : INotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runnerPromise == null)
            {
                AsyncNextTask<TStateMachine, T>.SetStateMachine(ref stateMachine, ref runnerPromise);
            }

            awaiter.OnCompleted(runnerPromise.MoveNext);
        }

        [DebuggerHidden]
        [SecuritySafeCritical]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : ICriticalNotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runnerPromise == null)
            {
                AsyncNextTask<TStateMachine, T>.SetStateMachine(ref stateMachine, ref runnerPromise);
            }

            awaiter.UnsafeOnCompleted(runnerPromise.MoveNext);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Start<TStateMachine>(ref TStateMachine stateMachine)
            where TStateMachine : IAsyncStateMachine
        {
            stateMachine.MoveNext();
        }

        [DebuggerHidden]
        public void SetStateMachine(IAsyncStateMachine stateMachine)
        {
            // don't use boxed stateMachine.
        }
    }

    [StructLayout(LayoutKind.Auto)]
    public struct AsyncNextTaskVoidMethodBuilder
    {
        IStateMachineRunner runner;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static AsyncNextTaskVoidMethodBuilder Create() => default;

        // 2. TaskLike Task property(void)
        public NextTaskVoid Task
        {
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default;
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetException(Exception exception)
        {
            // runner is finished, return first.
            if (runner != null)
            {
#if ENABLE_IL2CPP
                DeferredReturn.Schedule(runner.ReturnAction);
#else
                runner.Return();
#endif
                runner = null;
            }

            NextTaskScheduler.PublishUnobservedTaskException(exception);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetResult()
        {
            // runner is finished, return.
            if (runner != null)
            {
#if ENABLE_IL2CPP
                DeferredReturn.Schedule(runner.ReturnAction);
#else
                runner.Return();
#endif
                runner = null;
            }
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : INotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runner == null)
            {
                AsyncNextTaskVoid<TStateMachine>.SetStateMachine(ref stateMachine, ref runner);
            }

            awaiter.OnCompleted(runner.MoveNext);
        }

        [DebuggerHidden]
        [SecuritySafeCritical]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : ICriticalNotifyCompletion
            where TStateMachine : IAsyncStateMachine
        {
            if (runner == null)
            {
                AsyncNextTaskVoid<TStateMachine>.SetStateMachine(ref stateMachine, ref runner);
            }

            awaiter.UnsafeOnCompleted(runner.MoveNext);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Start<TStateMachine>(ref TStateMachine stateMachine)
            where TStateMachine : IAsyncStateMachine
        {
            stateMachine.MoveNext();
        }

        [DebuggerHidden]
        public void SetStateMachine(IAsyncStateMachine stateMachine)
        {
            // don't use boxed stateMachine.
        }
    }
}
