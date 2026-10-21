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

    // IValueTaskSource pattern: source carries a short version token; every await goes
    // through the token so double-await / stale-await throws instead of reading dirty state.
    public interface INextTaskSource
    {
        NextTaskStatus GetStatus(short token);
        NextTaskStatus UnsafeGetStatus();
        void OnCompleted(Action<object> continuation, object state, short token);
        void GetResult(short token);
    }

    public interface INextTaskSource<out T> : INextTaskSource
    {
        new T GetResult(short token);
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

    // No TaskScheduler; only handles unobserved exceptions.
    public static class NextTaskScheduler
    {
        public static event Action<Exception> UnobservedTaskException;

        public static bool PropagateOperationCanceledException = false;

        internal static void PublishUnobservedTaskException(Exception ex)
        {
            if (ex == null) return;
            if (!PropagateOperationCanceledException && ex is OperationCanceledException) return;

            var handler = UnobservedTaskException;
            if (handler != null)
            {
                handler.Invoke(ex);
            }
            else
            {
                UnityEngine.Debug.LogException(ex);
            }
        }
    }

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
        short version;
        bool hasUnhandledError;
        int completedCount; // 0 == not completed
        Action<object> continuation;
        object continuationState;

        [DebuggerHidden]
        public void Reset()
        {
            ReportUnhandledError();
            unchecked { version += 1; }
            completedCount = 0;
            result = default;
            error = null;
            hasUnhandledError = false;
            continuation = null;
            continuationState = null;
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

        public short Version => version;

        // Completion state that does not require a token: used by callers that decide whether
        // consuming a source is even legal before they touch the pool.
        public bool IsCompleted => completedCount != 0;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTaskStatus GetStatus(short token)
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
        public TResult GetResult(short token)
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
        public void OnCompleted(Action<object> continuation, object state, short token)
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
        void ValidateToken(short token)
        {
            if (token != version)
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
        protected static TSelf Rent()
        {
            if (!pool.TryPop(out var result))
            {
                result = new TSelf();
            }
            TaskTracker.TrackActiveTask(result, 3);
            return result;
        }

        public bool MoveNext()
        {
            if (cancellationToken.IsCancellationRequested)
            {
                core.TrySetCanceled(cancellationToken);
                return false;
            }
            return MoveNextCore();
        }

        public void GetResult(short token)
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

        TResult INextTaskSource<TResult>.GetResult(short token)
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

        void ThrowIfNotCompleted(short token)
        {
            if (core.GetStatus(token) == NextTaskStatus.Pending)
            {
                throw new InvalidOperationException("Not yet completed, NextTask only allows await.");
            }
        }

        public NextTaskStatus GetStatus(short token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, short token) => core.OnCompleted(continuation, state, token);

        bool TryReturn(short token)
        {
            if (token != core.Version) return false; // stale token: already consumed and pooled; never double-push.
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

        AutoResetNextTaskCompletionSource() { }

        [DebuggerHidden]
        public static AutoResetNextTaskCompletionSource<T> Create()
        {
            if (!pool.TryPop(out var result))
            {
                result = new AutoResetNextTaskCompletionSource<T>();
            }
            TaskTracker.TrackActiveTask(result, 3);
            return result;
        }

        [DebuggerHidden]
        public static INextTaskSource<T> CreateFromCanceled(CancellationToken cancellationToken, out short token)
        {
            var source = Create();
            source.core.TrySetCanceled(cancellationToken);
            token = source.core.Version;
            return source;
        }

        public bool TrySetResult(T result) => core.TrySetResult(result);

        public bool TrySetException(Exception exception) => core.TrySetException(exception);

        public bool TrySetCanceled(CancellationToken cancellationToken = default) => core.TrySetCanceled(cancellationToken);

        public short Version => core.Version;

        public NextTaskStatus GetStatus(short token) => core.GetStatus(token);

        public NextTaskStatus UnsafeGetStatus() => core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, short token) => core.OnCompleted(continuation, state, token);

        public T GetResult(short token)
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

        void INextTaskSource.GetResult(short token) => GetResult(token);

        bool TryReturn(short token)
        {
            if (token != core.Version) return false; // stale token: already consumed and pooled; never double-push.
            TaskTracker.RemoveTracking(this);
            core.Reset();
            return pool.TryPush(this);
        }
    }

    public static class TaskPool
    {
        internal static int MaxPoolSize = int.MaxValue;

        public static void SetMaxPoolSize(int maxPoolSize) => MaxPoolSize = maxPoolSize;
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
