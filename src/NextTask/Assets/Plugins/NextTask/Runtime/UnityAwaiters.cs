#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections;
using System.Runtime.CompilerServices;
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
            return new NextTask(EnumeratorPromise.Create(enumerator, out var token), token).GetAwaiter();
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

            public static INextTaskSource Create(IEnumerator enumerator, out short token)
            {
                var result = Rent();
                result.enumerator = enumerator;
                PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, result);
                token = result.core.Version;
                return result;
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
