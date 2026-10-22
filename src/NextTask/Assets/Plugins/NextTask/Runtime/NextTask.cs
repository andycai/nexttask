#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Next.Tasks
{
    [AsyncMethodBuilder(typeof(Next.Tasks.CompilerServices.AsyncNextTaskMethodBuilder))]
    [StructLayout(LayoutKind.Auto)]
    public readonly partial struct NextTask
    {
        readonly INextTaskSource source;
        readonly short token;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTask(INextTaskSource source, short token)
        {
            this.source = source;
            this.token = token;
        }

        public NextTaskStatus Status
        {
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (source == null) return NextTaskStatus.Succeeded;
                return source.GetStatus(token);
            }
        }

        public static NextTask CompletedTask => default;

        // Combiners subscribe to the source directly: wrapping a void task in
        // AsAsyncUnitNextTask() allocated an AsyncUnitSource per child, which is exactly the cost the
        // pooled combiners exist to avoid.
        internal INextTaskSource SourceOrNull => source;
        internal short Token => token;

        // NextTask -> NextTask<AsyncUnit>, zero overhead when pending.
        public NextTask<AsyncUnit> AsAsyncUnitNextTask()
        {
            if (this.source == null) return new NextTask<AsyncUnit>(AsyncUnit.Default);

            var status = this.source.GetStatus(this.token);
            if (status == NextTaskStatus.Succeeded)
            {
                this.source.GetResult(this.token);
                return new NextTask<AsyncUnit>(AsyncUnit.Default);
            }

            return new NextTask<AsyncUnit>(AsyncUnitSource.Rent(this.source), this.token);
        }

        // Pooled: this wrapper used to be a `new` per call, and it is on the caller's shelf for exactly as
        // long as the task it wraps, so GetResult (the one point where the wrapper is done) returns it.
        sealed class AsyncUnitSource : INextTaskSource<AsyncUnit>, ITaskPoolNode<AsyncUnitSource>
        {
            static TaskPool<AsyncUnitSource> pool;
            static bool poolRegistered;

            AsyncUnitSource nextNode;
            public ref AsyncUnitSource NextNode => ref nextNode;

            INextTaskSource source;
            bool returned;

            AsyncUnitSource() { }

            public static AsyncUnitSource Rent(INextTaskSource source)
            {
                if (!poolRegistered)
                {
                    poolRegistered = true;
                    TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
                }
                if (!pool.TryPop(out var wrapper))
                {
                    wrapper = new AsyncUnitSource();
                }
                wrapper.source = source;
                wrapper.returned = false;
                return wrapper;
            }

            public AsyncUnit GetResult(short token)
            {
                var target = Live();
                target.GetResult(token); // the inner source owns the consumed-twice guard
                Release();
                return AsyncUnit.Default;
            }

            // After Release the wrapper holds nothing, so a late call must be rejected with the same
            // diagnostic the inner source would have produced — not a NullReferenceException.
            INextTaskSource Live()
            {
                var target = source;
                if (target == null)
                {
                    throw new InvalidOperationException(
                        "Token version mismatch, can not await twice or use after completion.");
                }
                return target;
            }

            // Guarded like every other pooled return: consuming twice must not hand one instance to two
            // renters (the inner source rejects the stale token first, so this is belt and braces).
            void Release()
            {
                if (returned) return;
                returned = true;
                source = null;
                pool.TryPush(this);
            }

            public NextTaskStatus GetStatus(short token) => Live().GetStatus(token);

            public NextTaskStatus UnsafeGetStatus() => Live().UnsafeGetStatus();

            public void OnCompleted(Action<object> continuation, object state, short token) =>
                Live().OnCompleted(continuation, state, token);

            void INextTaskSource.GetResult(short token) => GetResult(token);
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Awaiter GetAwaiter()
        {
            return new Awaiter(this);
        }

        public readonly struct Awaiter : ICriticalNotifyCompletion
        {
            readonly NextTask task;

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Awaiter(in NextTask task)
            {
                this.task = task;
            }

            public bool IsCompleted
            {
                [DebuggerHidden]
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => task.Status != NextTaskStatus.Pending;
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void GetResult()
            {
                if (task.source == null) return;
                task.source.GetResult(task.token);
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void OnCompleted(Action continuation)
            {
                if (task.source == null)
                {
                    continuation();
                }
                else
                {
                    task.source.OnCompleted(AwaiterActions.InvokeContinuationDelegate, continuation, task.token);
                }
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void UnsafeOnCompleted(Action continuation)
            {
                if (task.source == null)
                {
                    continuation();
                }
                else
                {
                    task.source.OnCompleted(AwaiterActions.InvokeContinuationDelegate, continuation, task.token);
                }
            }

            // For manually registering continuations (WhenAll/WhenAny etc).
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void SourceOnCompleted(Action<object> continuation, object state)
            {
                if (task.source == null)
                {
                    continuation(state);
                }
                else
                {
                    task.source.OnCompleted(continuation, state, task.token);
                }
            }
        }
    }

    /// <summary>
    /// Lightweight unity specified task-like object.
    /// </summary>
    [AsyncMethodBuilder(typeof(Next.Tasks.CompilerServices.AsyncNextTaskMethodBuilder<>))]
    [StructLayout(LayoutKind.Auto)]
    public readonly partial struct NextTask<T>
    {
        readonly INextTaskSource<T> source;
        readonly T result;
        readonly short token;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTask(T result)
        {
            this.source = default;
            this.token = default;
            this.result = result;
        }

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NextTask(INextTaskSource<T> source, short token)
        {
            this.source = source;
            this.token = token;
            this.result = default;
        }

        public NextTaskStatus Status
        {
            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (source == null) ? NextTaskStatus.Succeeded : source.GetStatus(token);
        }

        // Combiners need these: a task built with NextTask.FromResult has no source at all, while a
        // pooled source that already finished still has to be consumed (GetResult) to go back to the
        // pool. Both cases are handled by asking for the source and checking null first.
        internal INextTaskSource<T> SourceOrNull => source;
        internal short Token => token;
        internal T CompletedResult => result;

        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Awaiter GetAwaiter()
        {
            return new Awaiter(this);
        }

        // NextTask<T> -> NextTask is zero overhead when pending.
        public NextTask AsNextTask()
        {
            if (this.source == null) return NextTask.CompletedTask;

            var status = this.source.GetStatus(this.token);
            if (status == NextTaskStatus.Succeeded)
            {
                this.source.GetResult(this.token);
                return NextTask.CompletedTask;
            }

            return new NextTask(this.source, this.token);
        }

        public static implicit operator NextTask(NextTask<T> self)
        {
            return self.AsNextTask();
        }

        public readonly struct Awaiter : ICriticalNotifyCompletion
        {
            readonly NextTask<T> task;

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Awaiter(in NextTask<T> task)
            {
                this.task = task;
            }

            public bool IsCompleted
            {
                [DebuggerHidden]
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => task.Status != NextTaskStatus.Pending;
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public T GetResult()
            {
                var s = task.source;
                if (s == null)
                {
                    return task.result;
                }
                else
                {
                    return s.GetResult(task.token);
                }
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void OnCompleted(Action continuation)
            {
                var s = task.source;
                if (s == null)
                {
                    continuation();
                }
                else
                {
                    s.OnCompleted(AwaiterActions.InvokeContinuationDelegate, continuation, task.token);
                }
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void UnsafeOnCompleted(Action continuation)
            {
                var s = task.source;
                if (s == null)
                {
                    continuation();
                }
                else
                {
                    s.OnCompleted(AwaiterActions.InvokeContinuationDelegate, continuation, task.token);
                }
            }

            [DebuggerHidden]
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void SourceOnCompleted(Action<object> continuation, object state)
            {
                var s = task.source;
                if (s == null)
                {
                    continuation(state);
                }
                else
                {
                    s.OnCompleted(continuation, state, task.token);
                }
            }
        }
    }

    public readonly partial struct NextTask
    {
        [DebuggerHidden]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NextTask<T> FromResult<T>(T value) => new NextTask<T>(value);

        [DebuggerHidden]
        public static NextTask FromException(Exception ex)
        {
            if (ex is OperationCanceledException oce)
            {
                return FromCanceled(oce.CancellationToken);
            }

            var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
            source.TrySetException(ex);
            return new NextTask(source, source.Version);
        }

        [DebuggerHidden]
        public static NextTask<T> FromException<T>(Exception ex)
        {
            var source = AutoResetNextTaskCompletionSource<T>.Create();
            source.TrySetException(ex);
            return new NextTask<T>(source, source.Version);
        }

        [DebuggerHidden]
        public static NextTask FromCanceled(CancellationToken cancellationToken)
        {
            var source = AutoResetNextTaskCompletionSource<AsyncUnit>.CreateFromCanceled(cancellationToken, out var token);
            return new NextTask(source, token);
        }

        [DebuggerHidden]
        public static NextTask<T> FromCanceled<T>(CancellationToken cancellationToken)
        {
            var source = AutoResetNextTaskCompletionSource<T>.CreateFromCanceled(cancellationToken, out var token);
            return new NextTask<T>(source, token);
        }
    }
}
