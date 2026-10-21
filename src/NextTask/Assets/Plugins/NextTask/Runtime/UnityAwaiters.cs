#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace Next.Tasks
{
    // Zero-allocation reusable continuation bridge for .completed style event subscription.
    internal sealed class PooledDelegate<T> : ITaskPoolNode<PooledDelegate<T>>
    {
        static TaskPool<PooledDelegate<T>> pool;

        PooledDelegate<T> nextNode;
        public ref PooledDelegate<T> NextNode => ref nextNode;

        readonly Action<T> runDelegate;
        Action continuation;

        PooledDelegate()
        {
            runDelegate = Run;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Action<T> Create(Action continuation)
        {
            if (!pool.TryPop(out var item))
            {
                item = new PooledDelegate<T>();
            }

            item.continuation = continuation;
            return item.runDelegate;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Run(T _)
        {
            var call = continuation;
            continuation = null;
            if (call != null)
            {
                pool.TryPush(this);
                call.Invoke();
            }
        }
    }

    public static partial class UnityAsyncExtensions
    {
#if !UNITY_2023_1_OR_NEWER
        // from Unity2023.1.0a15, AsyncOperationAwaitableExtensions.GetAwaiter is defined in UnityEngine.
        public static AsyncOperationAwaiter GetAwaiter(this AsyncOperation asyncOperation)
        {
            if (asyncOperation == null) throw new ArgumentNullException(nameof(asyncOperation));
            return new AsyncOperationAwaiter(asyncOperation);
        }
#endif

        public static ResourceRequestAwaiter GetAwaiter(this ResourceRequest asyncOperation)
        {
            if (asyncOperation == null) throw new ArgumentNullException(nameof(asyncOperation));
            return new ResourceRequestAwaiter(asyncOperation);
        }

        public static UnityWebRequestAsyncOperationAwaiter GetAwaiter(this UnityWebRequestAsyncOperation asyncOperation)
        {
            if (asyncOperation == null) throw new ArgumentNullException(nameof(asyncOperation));
            return new UnityWebRequestAsyncOperationAwaiter(asyncOperation);
        }

        public static NextTask.Awaiter GetAwaiter(this IEnumerator enumerator)
        {
            if (enumerator == null) throw new ArgumentNullException(nameof(enumerator));
            return new NextTask(EnumeratorPromise.Create(enumerator, default, out var token), token).GetAwaiter();
        }

        // ---- cancellation bridges (phase D) ----
        // All three share the library's unified cancellation rule: a task that already produced a
        // result delivers it, otherwise the token wins. Polling is used rather than the `completed`
        // event because the token must be watched every tick anyway; subscribing as well would give
        // the same operation two independent completion paths with two chances to diverge.

        public static NextTask WithCancellation(this AsyncOperation asyncOperation, CancellationToken cancellationToken)
        {
            if (asyncOperation == null) throw new ArgumentNullException(nameof(asyncOperation));
            return new NextTask(
                AsyncOperationCancellationPromise.Create(asyncOperation, cancellationToken, PlayerLoopTiming.Update, out var token),
                token);
        }

        public static NextTask<UnityEngine.Object> WithCancellation(this ResourceRequest resourceRequest, CancellationToken cancellationToken)
        {
            if (resourceRequest == null) throw new ArgumentNullException(nameof(resourceRequest));
            return new NextTask<UnityEngine.Object>(
                ResourceRequestCancellationPromise.Create(resourceRequest, cancellationToken, PlayerLoopTiming.Update, out var token),
                token);
        }

        public static NextTask<UnityWebRequest> WithCancellation(this UnityWebRequestAsyncOperation asyncOperation, CancellationToken cancellationToken)
        {
            if (asyncOperation == null) throw new ArgumentNullException(nameof(asyncOperation));
            return new NextTask<UnityWebRequest>(
                WebRequestCancellationPromise.Create(asyncOperation, cancellationToken, PlayerLoopTiming.Update, out var token),
                token);
        }

        public static NextTask WithCancellation(this IEnumerator enumerator, CancellationToken cancellationToken)
        {
            if (enumerator == null) throw new ArgumentNullException(nameof(enumerator));
            if (cancellationToken.IsCancellationRequested)
            {
                (enumerator as IDisposable)?.Dispose();
                return NextTask.FromCanceled(cancellationToken);
            }
            return new NextTask(EnumeratorPromise.Create(enumerator, cancellationToken, out var token), token);
        }

        public struct AsyncOperationAwaiter : ICriticalNotifyCompletion
        {
            AsyncOperation asyncOperation;
            Action<AsyncOperation> continuationAction;

            public AsyncOperationAwaiter(AsyncOperation asyncOperation)
            {
                this.asyncOperation = asyncOperation;
                this.continuationAction = null;
            }

            public bool IsCompleted => asyncOperation.isDone;

            public void GetResult()
            {
                if (continuationAction != null)
                {
                    asyncOperation.completed -= continuationAction;
                    continuationAction = null;
                }
                asyncOperation = null;
            }

            public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

            public void UnsafeOnCompleted(Action continuation)
            {
                if (continuationAction != null) throw new InvalidOperationException("Continuation is already registered.");
                continuationAction = PooledDelegate<AsyncOperation>.Create(continuation);
                asyncOperation.completed += continuationAction;
            }
        }

        public struct ResourceRequestAwaiter : ICriticalNotifyCompletion
        {
            ResourceRequest asyncOperation;
            Action<AsyncOperation> continuationAction;

            public ResourceRequestAwaiter(ResourceRequest asyncOperation)
            {
                this.asyncOperation = asyncOperation;
                this.continuationAction = null;
            }

            public bool IsCompleted => asyncOperation.isDone;

            public UnityEngine.Object GetResult()
            {
                if (continuationAction != null)
                {
                    ((AsyncOperation)asyncOperation).completed -= continuationAction;
                    continuationAction = null;
                }
                var asset = asyncOperation.asset;
                asyncOperation = null;
                return asset;
            }

            public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

            public void UnsafeOnCompleted(Action continuation)
            {
                if (continuationAction != null) throw new InvalidOperationException("Continuation is already registered.");
                continuationAction = PooledDelegate<AsyncOperation>.Create(continuation);
                ((AsyncOperation)asyncOperation).completed += continuationAction;
            }
        }

        public struct UnityWebRequestAsyncOperationAwaiter : ICriticalNotifyCompletion
        {
            UnityWebRequestAsyncOperation asyncOperation;
            Action<AsyncOperation> continuationAction;

            public UnityWebRequestAsyncOperationAwaiter(UnityWebRequestAsyncOperation asyncOperation)
            {
                this.asyncOperation = asyncOperation;
                this.continuationAction = null;
            }

            public bool IsCompleted => asyncOperation.isDone;

            public UnityWebRequest GetResult()
            {
                if (continuationAction != null)
                {
                    ((AsyncOperation)asyncOperation).completed -= continuationAction;
                    continuationAction = null;
                }
                var webRequest = asyncOperation.webRequest;
                asyncOperation = null;
                return webRequest;
            }

            public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

            public void UnsafeOnCompleted(Action continuation)
            {
                if (continuationAction != null) throw new InvalidOperationException("Continuation is already registered.");
                continuationAction = PooledDelegate<AsyncOperation>.Create(continuation);
                ((AsyncOperation)asyncOperation).completed += continuationAction;
            }
        }

        // IEnumerator / CustomYieldInstruction have no completion event; poll via player loop.
        sealed class EnumeratorPromise : LoopPromise<EnumeratorPromise, AsyncUnit>
        {
            IEnumerator enumerator;

            public static INextTaskSource Create(IEnumerator enumerator, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.enumerator = enumerator;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, result);
                token = result.core.Version;
                return result;
            }

            // Cancellation is checked before MoveNext on purpose: after the caller gives up we must not
            // run one more step of user code, and we cannot know whether that step would have ended the
            // coroutine. Disposing stops it the way Unity does, so `finally` blocks still run.
            protected override void OnCancellationRequested()
            {
                var target = enumerator;
                enumerator = null;
                (target as IDisposable)?.Dispose();
            }

            protected override bool MoveNextCore()
            {
                if (enumerator == null) return false;

                try
                {
                    if (enumerator.MoveNext()) return true;
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return false;
                }

                core.TrySetResult(AsyncUnit.Default);
                return false;
            }

            protected override void ResetState() => enumerator = default;
        }
    }
}

namespace Next.Tasks
{
    // Shared polling body for the AsyncOperation family: wait until done, give up on the token.
    // Ordering follows the library rule: a finished operation delivers its result even if the token
    // fired in the same tick, because the work is already done and throwing the result away would be
    // a surprise. Only a still-running operation can be canceled.
    internal abstract class AsyncOperationCancellationPromise<TSelf, TResult>
        : LoopPromise<TSelf, TResult>
        where TSelf : AsyncOperationCancellationPromise<TSelf, TResult>, new()
    {
        protected AsyncOperation operation;

        // The token is checked inside MoveNextCore (after isDone), not by LoopPromise.MoveNext.
        // The base hook fires before MoveNextCore, which would let a token that happens to fire on
        // the same tick discard an operation that already finished — and Abort() a web request that
        // already delivered its payload. Same ordering as RacePromise: a result wins.
        CancellationToken raceToken;

        protected static TSelf CreateRace(AsyncOperation operation, CancellationToken cancellationToken,
            PlayerLoopTiming timing, out short token)
        {
            var promise = Rent();
            promise.operation = operation;
            promise.raceToken = cancellationToken;
            // Must be cleared: a rented instance can carry the previous tenant's token otherwise.
            promise.cancellationToken = default;

            if (!operation.isDone)
            {
                PlayerLoopHelper.AddAction(timing, promise);
            }
            else
            {
                // Already finished: no tick to wait for.
                promise.MoveNextCore();
            }

            token = promise.core.Version;
            return promise;
        }

        protected abstract TResult Extract(AsyncOperation operation);

        // Only reached for a still-running operation (see CreateRace).
        protected virtual void OnCanceled(AsyncOperation operation) { }

        protected override bool MoveNextCore()
        {
            if (operation == null)
            {
                core.TrySetCanceled(raceToken);
                return false;
            }

            // 1. a finished operation delivers, whatever the token says: the work is already done,
            //    and for a web request "done" means the payload is in hand.
            if (operation.isDone)
            {
                try
                {
                    core.TrySetResult(Extract(operation));
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                }
                return false;
            }

            // 2. still running and the caller gave up: detach, and tear down what must be torn down
            //    (a transfer that nobody holds should not keep transferring).
            if (raceToken.IsCancellationRequested)
            {
                OnCanceled(operation);
                core.TrySetCanceled(raceToken);
                return false;
            }

            return true;
        }

        protected override void ResetState()
        {
            operation = null;
            raceToken = default;
            cancellationToken = default;
        }
    }

    internal sealed class AsyncOperationCancellationPromise
        : AsyncOperationCancellationPromise<AsyncOperationCancellationPromise, AsyncUnit>
    {
        public static INextTaskSource Create(AsyncOperation operation, CancellationToken cancellationToken,
            PlayerLoopTiming timing, out short token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override AsyncUnit Extract(AsyncOperation operation) => AsyncUnit.Default;
    }

    internal sealed class ResourceRequestCancellationPromise
        : AsyncOperationCancellationPromise<ResourceRequestCancellationPromise, UnityEngine.Object>
    {
        public static INextTaskSource<UnityEngine.Object> Create(ResourceRequest operation,
            CancellationToken cancellationToken, PlayerLoopTiming timing, out short token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override UnityEngine.Object Extract(AsyncOperation operation) => ((ResourceRequest)operation).asset;
    }

    internal sealed class WebRequestCancellationPromise
        : AsyncOperationCancellationPromise<WebRequestCancellationPromise, UnityEngine.Networking.UnityWebRequest>
    {
        public static INextTaskSource<UnityEngine.Networking.UnityWebRequest> Create(
            UnityWebRequestAsyncOperation operation, CancellationToken cancellationToken,
            PlayerLoopTiming timing, out short token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override UnityEngine.Networking.UnityWebRequest Extract(AsyncOperation operation)
            => ((UnityWebRequestAsyncOperation)operation).webRequest;

        // A canceled request would otherwise keep transferring with nobody holding it: abort stops
        // the network work instead of just detaching from it.
        protected override void OnCanceled(AsyncOperation operation)
        {
            var request = (operation as UnityWebRequestAsyncOperation)?.webRequest;
            if (request != null) request.Abort();
        }
    }
}
