#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

#if !NEXTTASK_NETCORE
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace Next.Tasks
{
    /// <summary>Raised when a UnityWebRequest completes with an error.</summary>
    public sealed class UnityWebRequestException : Exception
    {
        public UnityWebRequest UnityWebRequest { get; }
        public string Error { get; }
        public long ResponseCode { get; }
        public string Url { get; }
        public Dictionary<string, string> ResponseHeaders { get; }
        public string Text { get; }

        public UnityWebRequestException(UnityWebRequest unityWebRequest)
            : base(unityWebRequest?.error ?? "UnityWebRequest failed")
        {
            UnityWebRequest = unityWebRequest;
            Error = unityWebRequest?.error;
            ResponseCode = unityWebRequest?.responseCode ?? 0;
            Url = unityWebRequest?.url;
            ResponseHeaders = unityWebRequest?.GetResponseHeaders();
            try
            {
                Text = unityWebRequest?.downloadHandler is DownloadHandlerBuffer buffer ? buffer.text : null;
            }
            catch
            {
                Text = null;
            }
        }
    }

    /// <summary>
    /// The one place that decides whether a completed request counts as failed.
    ///
    /// Unity 2022.3 is the minimum here, so <c>result</c> always exists and the legacy pair is never
    /// needed. Checking only <c>isNetworkError</c> covered connection failures alone, so an HTTP
    /// 4xx/5xx came back as success with <c>error</c> set — callers saw a "successful" 500. All three
    /// error classes fault, which is what UniTask's awaiter does.
    /// </summary>
    internal static class UnityWebRequestFailure
    {
        public static bool IsError(UnityWebRequest request)
        {
            UnityWebRequest.Result result = request.result;
            return result == UnityWebRequest.Result.ConnectionError
                || result == UnityWebRequest.Result.ProtocolError
                || result == UnityWebRequest.Result.DataProcessingError;
        }
    }

    // Zero-allocation reusable continuation bridge for .completed style event subscription.
    internal sealed class PooledDelegate<T> : ITaskPoolNode<PooledDelegate<T>>
    {
        static TaskPool<PooledDelegate<T>> pool;
        static int poolRegistered;

        PooledDelegate<T> nextNode;
        public ref PooledDelegate<T> NextNode => ref nextNode;

        readonly Action<T> runDelegate;
        Action continuation;

        PooledDelegate()
        {
            runDelegate = Run;
        }

        // Registered per closed generic type, like every other pooled node: without this the delegates
        // this bridge retains are invisible to TaskPool.PooledCount and survive TaskPool.ClearAll(),
        // so a "the pool is empty after teardown" assertion silently measures nothing for this type.
        static void EnsurePoolRegistered()
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Action<T> Create(Action continuation)
        {
            EnsurePoolRegistered();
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
                if (webRequest != null && UnityWebRequestFailure.IsError(webRequest))
                {
                    throw new UnityWebRequestException(webRequest);
                }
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
        //
        // `yield return` of a nested coroutine or an instruction used to be ignored: the promise called
        // MoveNext() once per tick and never looked at Current, so a nested coroutine's own yields and a
        // WaitForSeconds(1) both collapsed into a single frame. Unity does not do that, so neither do we:
        //   * a nested IEnumerator is pushed onto a stack and driven before its parent advances;
        //   * `yield return null` costs exactly one tick;
        //   * a CustomYieldInstruction is polled once per tick (WaitForSecondsRealtime is one);
        //   * WaitForSeconds waits on the game clock for its duration;
        //   * an AsyncOperation (ResourceRequest, UnityWebRequestAsyncOperation, scene/asset loads) is
        //     polled once per tick and resumes after isDone — Unity treats it as a normal coroutine
        //     yield, so throwing NotSupportedException here made every migrated async load fail;
        //   * anything we cannot interpret fails loudly instead of silently mistiming.
        // Frame accounting was measured against Unity 2022.3 (see docs/COMPATIBILITY.md). The one known
        // deviation: a child that finishes on its very first step does not cost Unity's extra frame, so
        // we resume one frame earlier in that degenerate case.
        sealed class EnumeratorPromise : LoopPromise<EnumeratorPromise, AsyncUnit>, IPlayerLoopItemDropped
        {
            enum WaitKind { None, Frame, Custom, GameTime, FixedStep, EndOfFrame, AsyncOperation }

            // Scratch buffer, reused across rentals. Deep nesting grows it only while it lasts.
            IEnumerator[] stack = new IEnumerator[4];
            int depth; // live enumerators; stack[depth - 1] is the innermost

            WaitKind waitKind;
            int waitFrames;
            double waitDeadline;
            CustomYieldInstruction customWait;

            // The operation a `yield return asyncOperation` is parked on. Polled once per tick (the
            // operation has no completion event we can trust across Unity versions, and it may be a
            // ResourceRequest / UnityWebRequestAsyncOperation the caller still owns).
            AsyncOperation operationWait;

            // Bumped on every reset. A fixed-step node carries the epoch it was scheduled under, so a
            // node that fires after a cancel or a re-rent is a no-op instead of driving a new tenant.
            int epoch;

            // A promise completed by the fixed node is still registered on the Update runner until that
            // runner calls MoveNext again. Pooling it before then would let the next rental add a second
            // Update entry (two steps per frame) and let the stale entry touch a reset core. The return
            // therefore waits for every Update entry to be consumed.
            int updateEntries;
            bool returnRequested;
            int pendingReturnToken;

            public static INextTaskSource Create(IEnumerator enumerator, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.stack[0] = enumerator;
                result.depth = 1;
                result.cancellationToken = cancellationToken;
                result.updateEntries = 1;
                try
                {
                    PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, result);
                }
                catch
                {
                    result.ReturnToPool(result.core.Version);
                    throw;
                }
                token = result.core.Version;
                return result;
            }

            // Cancellation is checked before MoveNext on purpose: after the caller gives up we must not
            // run one more step of user code, and we cannot know whether that step would have ended the
            // coroutine. The whole stack is unwound innermost-first, the way Unity stops a coroutine, so
            // every level's `finally` blocks run.
            protected override void OnCancellationRequested() => ReleaseStack(dispose: true);

            void IPlayerLoopItemDropped.OnLoopDropped()
            {
                // The runner will never call MoveNext for this entry again. Zero the count first: the real
                // play-mode teardown clears Update before FixedUpdate runs, so a coroutine parked on a
                // fixed wait is dropped here and completed by its node afterwards. That completion must
                // see no outstanding entry and pool the instance. A task that never completes is
                // abandoned, which is the pre-existing Clear() contract.
                updateEntries = 0;
                if (!returnRequested) return;
                returnRequested = false;
                ReturnToPool(pendingReturnToken);
            }

            protected override bool BeforeMoveNext()
            {
#if NEXTTASK_TASK_TRACKING
                if (updateEntries == 0)
                {
                    throw new InvalidOperationException(
                        "NextTask: Update entry accounting drifted (no live entry at MoveNext).");
                }
#endif
                updateEntries--;

                if (!returnRequested) return false;

                // The fixed node already completed this tenant. Drain the deferred return once the last
                // Update entry is gone; never look at the token, which may belong to an old rental.
                if (updateEntries == 0)
                {
                    returnRequested = false;
                    ReturnToPool(pendingReturnToken);
                }
                return true;
            }

            protected override void AfterKeep() => updateEntries++;

            protected override bool DeferReturn(int token)
            {
                if (updateEntries == 0) return false;
                pendingReturnToken = token;
                returnRequested = true;
                return true;
            }

            protected override bool MoveNextCore()
            {
                // While a phase-marker wait is pending the promise stays on the Update runner as a
                // cancellation watchdog: the pooled node (SignalNode) drives the resumption in the phase the
                // yielded instruction names.
                if (waitKind == WaitKind.FixedStep || waitKind == WaitKind.EndOfFrame) return true;
                if (depth == 0) return false;

                try
                {
                    // 1. Consume the wait this promise is parked on. Time waits compare absolute
                    //    timestamps, so a long wait cannot drift and a dropped frame cannot shorten it.
                    switch (waitKind)
                    {
                        case WaitKind.Frame:
                            if (--waitFrames > 0) return true;
                            break;
                        case WaitKind.Custom:
                            if (customWait.keepWaiting) return true;
                            break;
                        case WaitKind.GameTime:
                            if (Time.timeAsDouble < waitDeadline) return true;
                            break;
                        case WaitKind.AsyncOperation:
                            // Like Unity, resume on the tick after isDone. The operation is the
                            // caller's: a cancelled coroutine drops the reference, it does not abort.
                            if (operationWait != null && !operationWait.isDone) return true;
                            break;
                    }
                    waitKind = WaitKind.None;
                    customWait = null;
                    operationWait = null;

                    return DriveInnermost();
                }
                catch (Exception ex)
                {
                    // Clear the driver state before publishing: TrySetException runs the awaiting
                    // continuation inline, and that continuation may rent this pooled promise for a new
                    // coroutine. Releasing after the publish would wipe the new tenant's stack.
                    ReleaseStack(dispose: false);
                    core.TrySetException(ex);
                    return false;
                }
            }

            static WaitKind KindOf(PlayerLoopTiming timing) =>
                timing == PlayerLoopTiming.FixedUpdate ? WaitKind.FixedStep : WaitKind.EndOfFrame;

            /// <summary>
            /// The phase marker the coroutine waited for has arrived: the fixed step for
            /// <c>WaitForFixedUpdate</c> (FixedUpdate runner) or the end of the frame for
            /// <c>WaitForEndOfFrame</c> (LastPostLateUpdate runner). User code after the yield therefore runs
            /// in that phase, the same place the await path resumes. A node from a canceled or re-rented
            /// driver is ignored (epoch), and a canceled token is left to the Update watchdog so disposal
            /// never waits for physics or for a frame that is not being rendered.
            /// </summary>
            void OnSignal(int scheduledEpoch, PlayerLoopTiming timing)
            {
                if (scheduledEpoch != epoch || waitKind != KindOf(timing)) return;
                if (cancellationToken.IsCancellationRequested) return;

                waitKind = WaitKind.None;
                try
                {
                    DriveInnermost();
                }
                catch (Exception ex)
                {
                    ReleaseStack(dispose: false);
                    core.TrySetException(ex);
                }
            }

            /// <summary>
            /// The signal node was dropped by a teardown before the phase arrived (partial clear). Degrade
            /// the wait to the Update watchdog so the coroutine resumes instead of hanging on a node that no
            /// longer exists. The product teardown runs FixedUpdate.Run before its Clear, so this path is
            /// only reachable through a partial clear.
            /// </summary>
            void OnSignalDropped(int scheduledEpoch, PlayerLoopTiming timing)
            {
                if (scheduledEpoch != epoch || waitKind != KindOf(timing)) return;
                waitKind = WaitKind.None;
            }

            /// <summary>
            /// Drive the innermost enumerator. A child that finishes hands control back to its parent in
            /// the same tick (Unity does the same; measured, not assumed). Returns false once the coroutine
            /// has completed; throws for an instruction the bridge cannot drive.
            /// </summary>
            bool DriveInnermost()
            {
                while (true)
                {
                    var current = stack[depth - 1];
                    if (!current.MoveNext())
                    {
                        stack[--depth] = null;
                        if (depth == 0)
                        {
                            core.TrySetResult(AsyncUnit.Default);
                            return false;
                        }
                        continue;
                    }

                    var yielded = current.Current;
                    if (yielded == null)
                    {
                        Park(1);
                        return true;
                    }

                    // Order matters: CustomYieldInstruction *is* an IEnumerator.
                    if (yielded is CustomYieldInstruction instruction)
                    {
                        customWait = instruction;
                        waitKind = WaitKind.Custom;
                        return true;
                    }

                    if (yielded is IEnumerator nested)
                    {
                        if (depth == stack.Length) Array.Resize(ref stack, stack.Length * 2);
                        stack[depth++] = nested;
                        continue; // the child's first step runs now, not next tick
                    }

                    // Order matters for the same reason: AsyncOperation derives from YieldInstruction,
                    // so the generic "cannot interpret" throw below must not see it first.
                    if (yielded is AsyncOperation operation)
                    {
                        // Unity never resumes in the yielding tick, even for a finished operation.
                        if (operation.isDone) { Park(1); return true; }
                        operationWait = operation;
                        waitKind = WaitKind.AsyncOperation;
                        return true;
                    }

                    if (yielded is WaitForSeconds seconds)
                    {
                        waitDeadline = Time.timeAsDouble + SecondsOf(seconds);
                        waitKind = WaitKind.GameTime;
                        return true;
                    }

                    if (yielded is WaitForFixedUpdate)
                    {
                        // Unity resumes the coroutine right after the fixed step. The promise stays on the
                        // Update runner so cancellation is observed every frame; a small pooled node does
                        // the resume on the FixedUpdate runner.
                        waitKind = WaitKind.FixedStep;
                        SignalNode.Schedule(this, epoch, PlayerLoopTiming.FixedUpdate);
                        return true;
                    }

                    if (yielded is WaitForEndOfFrame)
                    {
                        // Same timing as NextTask.WaitForEndOfFrame(): LastPostLateUpdate, i.e. after the
                        // late phase of THIS frame. Parking one Update tick resumed the coroutine a whole
                        // frame later than the await path, so a migrated screenshot coroutine captured a
                        // different frame than its await replacement. Whether that is after presentation is
                        // still unverified in batchmode (see docs/COMPATIBILITY.md).
                        waitKind = WaitKind.EndOfFrame;
                        SignalNode.Schedule(this, epoch, PlayerLoopTiming.LastPostLateUpdate);
                        return true;
                    }

                    if (yielded is YieldInstruction)
                    {
                        throw new NotSupportedException(
                            "NextTask cannot drive the yield instruction " + yielded.GetType().FullName +
                            ". Use NextTask.Delay / NextTask.WaitUntil, or yield a CustomYieldInstruction.");
                    }

                    // Unity warns about a value it cannot interpret and waits a frame. Match that.
                    Park(1);
                    return true;
                }
            }

            void Park(int frames)
            {
                waitKind = WaitKind.Frame;
                waitFrames = frames;
            }

            void ReleaseStack(bool dispose)
            {
                // Every level is disposed even if an inner Dispose throws; the first failure is rethrown
                // after the stack is fully unwound, so no level is skipped and the promise can still
                // reach its terminal state.
                Exception first = null;
                for (var i = depth - 1; i >= 0; i--)
                {
                    var level = stack[i];
                    stack[i] = null;
                    if (!dispose || level == null) continue;
                    try
                    {
                        (level as IDisposable)?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        if (first == null) first = ex;
                    }
                }
                depth = 0;
                waitKind = WaitKind.None;
                waitFrames = 0;
                waitDeadline = 0;
                customWait = null;
                operationWait = null;
                if (first != null) ExceptionDispatchInfo.Capture(first).Throw();
            }

            // Unity exposes no accessor for WaitForSeconds' duration, so the private field is the only
            // source. Resolved once per process; note it boxes one float per WaitForSeconds yield (not
            // per frame). If reflection is stripped we throw rather than guess a frame, because
            // "one frame" is exactly the silent mistiming this replaced.
            static System.Reflection.FieldInfo waitForSecondsField;

            static double SecondsOf(WaitForSeconds waitForSeconds)
            {
                var field = waitForSecondsField;
                if (field == null)
                {
                    field = typeof(WaitForSeconds).GetField("m_Seconds",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (field == null || field.FieldType != typeof(float))
                    {
                        throw new NotSupportedException(
                            "Cannot read WaitForSeconds.m_Seconds (stripped or renamed). " +
                            "Use NextTask.Delay(seconds) instead of yielding a WaitForSeconds.");
                    }
                    waitForSecondsField = field;
                }
                return (float)field.GetValue(waitForSeconds);
            }

            protected override void ResetState()
            {
                // A rented instance must never inherit the previous tenant's stack, wait or parked node.
                unchecked { epoch++; }
                updateEntries = 0;
                returnRequested = false;
                pendingReturnToken = 0;
                ReleaseStack(dispose: false);
            }

            /// <summary>
            /// One-shot item on the runner of the phase the coroutine is waiting for (FixedUpdate for
            /// <c>WaitForFixedUpdate</c>, LastPostLateUpdate for <c>WaitForEndOfFrame</c>). It carries the
            /// rental epoch, so a node that fires after a cancellation or a re-rent is a no-op instead of
            /// driving a new tenant.
            /// </summary>
            sealed class SignalNode : IPlayerLoopItem, IPlayerLoopItemDropped, ITaskPoolNode<SignalNode>
            {
                static TaskPool<SignalNode> pool;
                static int poolRegistered;

                SignalNode nextNode;
                public ref SignalNode NextNode => ref nextNode;

                EnumeratorPromise parent;
                PlayerLoopTiming timing;
                int epoch;
                bool live;

                SignalNode() { }

                public static void Schedule(EnumeratorPromise parent, int epoch, PlayerLoopTiming timing)
                {
                    if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
                    {
                        TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
                    }
                    if (!pool.TryPop(out var node))
                    {
                        node = new SignalNode();
                    }
                    node.parent = parent;
                    node.timing = timing;
                    node.epoch = epoch;
                    node.live = true;
                    try
                    {
                        PlayerLoopHelper.AddAction(timing, node);
                    }
                    catch
                    {
                        node.parent = null;
                        node.epoch = 0;
                        node.live = false;
                        pool.TryPush(node);
                        throw;
                    }
                }

                void IPlayerLoopItemDropped.OnLoopDropped()
                {
                    if (!live) return;
                    live = false;
                    var target = parent;
                    var scheduledEpoch = epoch;
                    var scheduledTiming = timing;
                    parent = null;
                    epoch = 0;
                    pool.TryPush(this);
                    if (target != null) target.OnSignalDropped(scheduledEpoch, scheduledTiming);
                }

                public bool MoveNext()
                {
                    if (!live) return false;
                    live = false;
                    var target = parent;
                    var scheduledEpoch = epoch;
                    var scheduledTiming = timing;
                    parent = null;
                    epoch = 0;
                    pool.TryPush(this);
                    if (target != null) target.OnSignal(scheduledEpoch, scheduledTiming);
                    return false;
                }
            }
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
            PlayerLoopTiming timing, out int token)
        {
            var promise = Rent();
            promise.operation = operation;
            promise.raceToken = cancellationToken;
            // Must be cleared: a rented instance can carry the previous tenant's token otherwise.
            promise.cancellationToken = default;

            if (!operation.isDone)
            {
                try
                {
                    PlayerLoopHelper.AddAction(timing, promise);
                }
                catch
                {
                    promise.ReturnToPool(promise.core.Version);
                    throw;
                }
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
            PlayerLoopTiming timing, out int token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override AsyncUnit Extract(AsyncOperation operation) => AsyncUnit.Default;
    }

    internal sealed class ResourceRequestCancellationPromise
        : AsyncOperationCancellationPromise<ResourceRequestCancellationPromise, UnityEngine.Object>
    {
        public static INextTaskSource<UnityEngine.Object> Create(ResourceRequest operation,
            CancellationToken cancellationToken, PlayerLoopTiming timing, out int token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override UnityEngine.Object Extract(AsyncOperation operation) => ((ResourceRequest)operation).asset;
    }

    internal sealed class WebRequestCancellationPromise
        : AsyncOperationCancellationPromise<WebRequestCancellationPromise, UnityEngine.Networking.UnityWebRequest>
    {
        public static INextTaskSource<UnityEngine.Networking.UnityWebRequest> Create(
            UnityWebRequestAsyncOperation operation, CancellationToken cancellationToken,
            PlayerLoopTiming timing, out int token)
            => CreateRace(operation, cancellationToken, timing, out token);

        protected override UnityEngine.Networking.UnityWebRequest Extract(AsyncOperation operation)
        {
            var request = ((UnityWebRequestAsyncOperation)operation).webRequest;
            if (request != null && UnityWebRequestFailure.IsError(request))
            {
                throw new UnityWebRequestException(request);
            }
            return request;
        }

        // A canceled request would otherwise keep transferring with nobody holding it: abort stops
        // the network work instead of just detaching from it.
        protected override void OnCanceled(AsyncOperation operation)
        {
            var request = (operation as UnityWebRequestAsyncOperation)?.webRequest;
            if (request != null) request.Abort();
        }
    }
}
#endif
