#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
#if !NEXTTASK_NETCORE
using UnityEngine;
#else
// Only the manual build reads a Stopwatch; keeping the using out of the Unity compile avoids any
// ambiguity with UnityEngine.Debug for future edits in this file.
using System.Diagnostics;
#endif

namespace Next.Tasks
{
    /// <summary>
    /// Which clock a time-based wait measures. A deadline on a paused game is the reason this is
    /// explicit instead of implied: <see cref="DeltaTime"/> stops while <see cref="Realtime"/> does not.
    /// </summary>
    public enum DelayType
    {
        /// <summary>Scaled game time (<c>Time.timeAsDouble</c>): stops when <c>Time.timeScale</c> is 0.</summary>
        DeltaTime = 0,
        /// <summary>Unscaled game time (<c>Time.unscaledTimeAsDouble</c>): ignores <c>timeScale</c>, still pauses with the editor.</summary>
        UnscaledDeltaTime = 1,
        /// <summary>Wall clock (<c>Time.realtimeSinceStartupAsDouble</c>): never stops.</summary>
        Realtime = 2
    }

    // Every time-based wait compares an absolute deadline on one of these clocks instead of summing
    // per-frame deltas. Summing cannot see a hitch: Unity clamps Time.deltaTime to Time.maximumDeltaTime
    // (0.333s), so 5 seconds of wall clock can advance a delta-time sum by a third of a second — the wait
    // then finishes late by however long the hitch lasted.
    //
    // The clock is a seam, not a Unity call: a server build (NEXTTASK_NETCORE) has no UnityEngine, so its
    // default is a monotonic Stopwatch and all three DelayTypes read the same clock. A caller with its own
    // time source (a fixed-step simulation, a replay clock) can replace it through Provider.
    public static class NextTaskClock
    {
        static Func<DelayType, double> provider;

        /// <summary>
        /// Replaces the platform clock. Receives the <see cref="DelayType"/> and returns the elapsed
        /// seconds on that clock; Unity reads <c>Time.*</c>, a server build reads a monotonic stopwatch.
        /// Read from whichever thread completes a wait, so set it once during startup.
        /// </summary>
        public static Func<DelayType, double> Provider
        {
            get => Volatile.Read(ref provider);
            set => Volatile.Write(ref provider, value);
        }

        /// <summary>
        /// True when the clock may be read from the thread that is creating a wait. Unity clocks are
        /// main-thread APIs; the manual build's clock is a stopwatch and has no such restriction. A wait
        /// created where this is false starts its deadline on the first pump tick instead.
        /// </summary>
        internal static bool CanReadNow
        {
            get
            {
#if NEXTTASK_NETCORE
                return true;
#else
                return PlayerLoopHelper.IsMainThread;
#endif
            }
        }

        /// <summary>Frame number a "next frame" wait compares against. Advances once per <c>Pump()</c>.</summary>
        internal static int Frame
        {
            get
            {
#if NEXTTASK_NETCORE
                return frameCount;
#else
                return Time.frameCount;
#endif
            }
        }

        internal static double Now(DelayType type)
        {
            var custom = Volatile.Read(ref provider);
            if (custom != null) return custom(type);
            return PlatformNow(type);
        }

        static double PlatformNow(DelayType type)
        {
#if NEXTTASK_NETCORE
            // No scaled clock exists outside an engine tick, so the three DelayTypes deliberately
            // coincide: a server wait is measured in wall-clock seconds from the process start.
            return stopwatch.Elapsed.TotalSeconds;
#else
            switch (type)
            {
                case DelayType.UnscaledDeltaTime: return Time.unscaledTimeAsDouble;
                case DelayType.Realtime: return Time.realtimeSinceStartupAsDouble;
                default: return Time.timeAsDouble;
            }
#endif
        }

#if NEXTTASK_NETCORE
        static readonly Stopwatch stopwatch = Stopwatch.StartNew();
        static int frameCount;

        /// <summary>One <c>Pump()</c> is one frame; a single-timing pump is not.</summary>
        internal static void AdvanceFrame() => frameCount++;
#endif
    }

    public readonly partial struct NextTask
    {
        public static YieldAwaitable Yield()
        {
            // optimized for single continuation.
            return new YieldAwaitable(PlayerLoopTiming.Update);
        }

        public static YieldAwaitable Yield(PlayerLoopTiming timing)
        {
            return new YieldAwaitable(timing);
        }

        public static NextTask Yield(CancellationToken cancellationToken)
        {
            return new NextTask(YieldPromise.Create(PlayerLoopTiming.Update, cancellationToken, out var token), token);
        }

        public static NextTask Yield(PlayerLoopTiming timing, CancellationToken cancellationToken)
        {
            return new NextTask(YieldPromise.Create(timing, cancellationToken, out var token), token);
        }

        /// <summary>Similar as NextTask.Yield but guaranteed to run on the next frame.</summary>
        public static NextTask NextFrame()
        {
            return new NextTask(NextFramePromise.Create(PlayerLoopTiming.Update, CancellationToken.None, out var token), token);
        }

        public static NextTask NextFrame(PlayerLoopTiming timing)
        {
            return new NextTask(NextFramePromise.Create(timing, CancellationToken.None, out var token), token);
        }

        public static NextTask NextFrame(CancellationToken cancellationToken)
        {
            return new NextTask(NextFramePromise.Create(PlayerLoopTiming.Update, cancellationToken, out var token), token);
        }

        public static NextTask NextFrame(PlayerLoopTiming timing, CancellationToken cancellationToken)
        {
            return new NextTask(NextFramePromise.Create(timing, cancellationToken, out var token), token);
        }

        /// <summary>
        /// Approximation of coroutine's WaitForEndOfFrame: resumes at the end of PostLateUpdate.
        /// Whether that is after presentation (and therefore tear-free for screen capture) is
        /// unverified; see docs/COMPATIBILITY.md.
        /// </summary>
        public static YieldAwaitable WaitForEndOfFrame()
        {
            return new YieldAwaitable(PlayerLoopTiming.LastPostLateUpdate);
        }

        public static NextTask WaitForEndOfFrame(CancellationToken cancellationToken)
        {
            return new NextTask(YieldPromise.Create(PlayerLoopTiming.LastPostLateUpdate, cancellationToken, out var token), token);
        }

        /// <summary>Same as NextTask.Yield(PlayerLoopTiming.FixedUpdate).</summary>
        public static YieldAwaitable WaitForFixedUpdate()
        {
            return new YieldAwaitable(PlayerLoopTiming.FixedUpdate);
        }

        /// <summary>Delay by time; ignoreTimeScale=true uses the unscaled clock, exactly like <see cref="Delay(TimeSpan, DelayType, PlayerLoopTiming, CancellationToken)"/>.</summary>
        public static NextTask Delay(int millisecondsDelay, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            return Delay(TimeSpan.FromMilliseconds(millisecondsDelay), ignoreTimeScale, delayTiming, cancellationToken);
        }

        public static NextTask Delay(TimeSpan delayTimeSpan, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            return Delay(delayTimeSpan, ignoreTimeScale ? DelayType.UnscaledDeltaTime : DelayType.DeltaTime,
                delayTiming, cancellationToken);
        }

        public static NextTask Delay(int millisecondsDelay, DelayType delayType, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            return Delay(TimeSpan.FromMilliseconds(millisecondsDelay), delayType, delayTiming, cancellationToken);
        }

        /// <summary>
        /// Delay by <paramref name="delayType"/> clock. The wait compares an absolute deadline, so a
        /// clamped hitch (or a paused game, for <see cref="DelayType.Realtime"/>) spends the budget instead
        /// of stretching it.
        /// </summary>
        public static NextTask Delay(TimeSpan delayTimeSpan, DelayType delayType, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (delayTimeSpan < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delayTimeSpan));
            return new NextTask(DelayPromise.Create(delayTimeSpan, delayType, delayTiming, cancellationToken, out var token), token);
        }

        public static NextTask DelayFrame(int delayFrameCount, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (delayFrameCount < 0) throw new ArgumentOutOfRangeException(nameof(delayFrameCount));
            return new NextTask(DelayFramePromise.Create(delayFrameCount, delayTiming, cancellationToken, out var token), token);
        }

        /// <summary>Wait until predicate returns true; evaluated once per frame at timing.</summary>
        public static NextTask WaitUntil(Func<bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return new NextTask(WaitUntilPromise.Create(predicate, timing, cancellationToken, waitWhile: false, out var token), token);
        }

        public static NextTask WaitUntil<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return new NextTask(WaitUntilPromise<T>.Create(state, predicate, timing, cancellationToken, waitWhile: false, out var token), token);
        }

        /// <summary>Wait while predicate returns true; evaluated once per frame at timing.</summary>
        public static NextTask WaitWhile(Func<bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return new NextTask(WaitUntilPromise.Create(predicate, timing, cancellationToken, waitWhile: true, out var token), token);
        }

        public static NextTask WaitWhile<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return new NextTask(WaitUntilPromise<T>.Create(state, predicate, timing, cancellationToken, waitWhile: true, out var token), token);
        }

        /// <summary>
        /// Completes successfully (it does not throw) when <paramref name="cancellationToken"/> is
        /// canceled. An already-canceled token completes immediately; <paramref name="timing"/> selects
        /// the frame on which the cancellation is observed.
        /// </summary>
        public static NextTask WaitUntilCanceled(CancellationToken cancellationToken, PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (cancellationToken.IsCancellationRequested) return NextTask.CompletedTask;
            // A token that can never fire is the same "nothing happened" task as Never: polling it every
            // frame would burn the loop for the rest of the process (UniTask pays that cost; we don't).
            if (!cancellationToken.CanBeCanceled) return Never(cancellationToken);
            return new NextTask(WaitUntilCanceledPromise.Create(cancellationToken, timing, out var token), token);
        }

        /// <summary>
        /// A task that never completes on its own; it is canceled when <paramref name="cancellationToken"/>
        /// fires. Useful as a "nothing happened" arm in a race, or as the body of a wait that only ends
        /// when the caller is torn down.
        /// </summary>
        public static NextTask Never(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return NextTask.FromCanceled(cancellationToken);
            return new NextTask(NeverPromise.Create(cancellationToken, PlayerLoopTiming.Update, out var token), token);
        }

        /// <summary>
        /// Waits for <paramref name="monitorFunction"/>(<paramref name="target"/>) to differ from the value
        /// sampled at call time, then delivers the new value. A destroyed <see cref="UnityEngine.Object"/>
        /// target cancels the task. The comparison uses <paramref name="equalityComparer"/>, or the default
        /// comparer for <typeparamref name="U"/> when none is given.
        /// </summary>
        public static NextTask<U> WaitUntilValueChanged<T, U>(T target, Func<T, U> monitorFunction,
            PlayerLoopTiming monitorTiming = PlayerLoopTiming.Update,
            IEqualityComparer<U> equalityComparer = null, CancellationToken cancellationToken = default)
            where T : class
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (monitorFunction == null) throw new ArgumentNullException(nameof(monitorFunction));

            // A destroyed Unity object cannot be monitored: the sampler would run against a dead object.
            if (IsDestroyedUnityObject(target))
                return NextTask.FromCanceled<U>(default);

            var initialValue = monitorFunction(target);
            return new NextTask<U>(WaitUntilValueChangedPromise<T, U>.Create(
                target, monitorFunction, initialValue, equalityComparer, monitorTiming, cancellationToken, out var token), token);
        }

        // The server build has no UnityEngine, so the dead-object guard is a Unity-only seam rather
        // than a Unity reference planted in the middle of a shared code path.
        static bool IsDestroyedUnityObject(object target)
        {
#if NEXTTASK_NETCORE
            return false;
#else
            return target is UnityEngine.Object unityObject && unityObject == null;
#endif
        }

        sealed class YieldPromise : LoopPromise<YieldPromise, AsyncUnit>
        {
            public static INextTaskSource Create(PlayerLoopTiming timing, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.cancellationToken = cancellationToken;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(result.core.Version);
                    throw;
                }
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

        sealed class NextFramePromise : LoopPromise<NextFramePromise, AsyncUnit>
        {
            int initialFrame;

            public static INextTaskSource Create(PlayerLoopTiming timing, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.initialFrame = NextTaskClock.CanReadNow ? NextTaskClock.Frame : -1;
                result.cancellationToken = cancellationToken;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(result.core.Version);
                    throw;
                }
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (initialFrame == NextTaskClock.Frame) return true; // skip in initial frame
                core.TrySetResult(AsyncUnit.Default);
                return false;
            }

            protected override void ResetState() => cancellationToken = default;
        }

        sealed class DelayPromise : LoopPromise<DelayPromise, AsyncUnit>, IDeferredPollItem
        {
            int initialFrame;
            double deadline;
            double duration;
            DelayType delayType;
            bool deadlinePending;

            public static INextTaskSource Create(TimeSpan delayTimeSpan, DelayType delayType, PlayerLoopTiming timing, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.delayType = delayType;
                result.duration = delayTimeSpan.TotalSeconds;
                // A Delay can be created off the world thread (a RunOnThreadPool continuation does exactly
                // that), and the neighbouring frame read is guarded for the same reason. Reading a Unity
                // clock is not something this library may assume works there, so resolve the deadline on
                // the first tick instead — the runner is on the main thread, so that read is safe. The
                // only cost is that the budget starts at the first tick, under a frame. The manual build's
                // clock is a stopwatch and CanReadNow is always true, so it has no such deferred start.
                // One read, two users: CanReadNow walks to Thread.CurrentThread.ManagedThreadId on the
                // Unity build, and this path used to ask twice in a row for the same answer.
                var canReadNow = NextTaskClock.CanReadNow;
                result.deadlinePending = !canReadNow;
                result.deadline = canReadNow ? NextTaskClock.Now(delayType) + result.duration : 0d;
                result.initialFrame = canReadNow ? NextTaskClock.Frame : -1;
                result.cancellationToken = cancellationToken;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(result.core.Version);
                    throw;
                }
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (deadlinePending)
                {
                    deadline = NextTaskClock.Now(delayType) + duration;
                    deadlinePending = false;
                }
                if (initialFrame == NextTaskClock.Frame) return true; // never completes in the creating frame
                if (NextTaskClock.Now(delayType) < deadline) return true;
                core.TrySetResult(AsyncUnit.Default);
                return false;
            }

            // The wait is a deadline comparison with no side effects until it is due, so the runner may
            // keep it out of the frame scan: the promise stays queued, untouched, until its own clock
            // passes the deadline or its token is canceled. Only after a poll (MoveNext just ran) and
            // once the deadline is resolved, and never in the creation frame where the promise still
            // has the initial-frame skip to perform.
            bool IDeferredPollItem.TryGetDeferral(out double notBefore, out DelayType clock)
            {
                notBefore = deadline;
                clock = delayType;
                return !deadlinePending && initialFrame != NextTaskClock.Frame;
            }

            CancellationToken IDeferredPollItem.DeferralToken => cancellationToken;

            protected override void ResetState()
            {
                deadline = default;
                duration = default;
                delayType = default;
                deadlinePending = default;
                cancellationToken = default;
            }
        }

        sealed class DelayFramePromise : LoopPromise<DelayFramePromise, AsyncUnit>
        {
            int initialFrame;
            int delayFrameCount;
            int currentFrameCount;

            public static INextTaskSource Create(int delayFrameCount, PlayerLoopTiming timing, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.delayFrameCount = delayFrameCount;
                result.initialFrame = NextTaskClock.CanReadNow ? NextTaskClock.Frame : -1;
                result.cancellationToken = cancellationToken;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(result.core.Version);
                    throw;
                }
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (currentFrameCount == 0)
                {
                    if (delayFrameCount == 0) // same as Yield
                    {
                        core.TrySetResult(AsyncUnit.Default);
                        return false;
                    }
                    if (initialFrame == NextTaskClock.Frame) return true; // skip in initial frame
                }

                if (++currentFrameCount >= delayFrameCount)
                {
                    core.TrySetResult(AsyncUnit.Default);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                currentFrameCount = default;
                delayFrameCount = default;
                cancellationToken = default;
            }
        }

        sealed class NeverPromise : LoopPromise<NeverPromise, AsyncUnit>
        {
            public static INextTaskSource Create(CancellationToken cancellationToken, PlayerLoopTiming timing, out int token)
            {
                var result = Rent();
                result.cancellationToken = cancellationToken;
                token = result.core.Version;

                // A token that can never fire has nothing to observe: scheduling a no-op every frame
                // would burn the loop for the whole life of the task. The promise simply stays pending.
                if (cancellationToken.CanBeCanceled)
                {
                    try
                    {
                        PlayerLoopHelper.AddAction(timing, result);
                    }
                    catch
                    {
                        result.ReturnToPool(token);
                        throw;
                    }
                }
                return result;
            }

            // Only the base's cancellation check can end this promise; the frame callback is a no-op
            // that keeps the cancellation observation on the requested timing.
            protected override bool MoveNextCore() => true;

            protected override void ResetState()
            {
                cancellationToken = default;
            }
        }

        sealed class WaitUntilPromise : LoopPromise<WaitUntilPromise, AsyncUnit>
        {
            Func<bool> predicate;
            bool waitWhile;

            public static INextTaskSource Create(Func<bool> predicate, PlayerLoopTiming timing, CancellationToken cancellationToken, bool waitWhile, out int token)
            {
                var result = Rent();
                result.predicate = predicate;
                result.waitWhile = waitWhile;
                result.cancellationToken = cancellationToken;
                token = result.core.Version;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(token);
                    throw;
                }
                return result;
            }

            protected override bool MoveNextCore()
            {
                try
                {
                    // WaitWhile is the same loop with the stop condition negated.
                    if (predicate() != waitWhile)
                    {
                        core.TrySetResult(AsyncUnit.Default);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                predicate = default;
                waitWhile = false;
                cancellationToken = default;
            }
        }

        sealed class WaitUntilPromise<T> : LoopPromise<WaitUntilPromise<T>, AsyncUnit>
        {
            T state;
            Func<T, bool> predicate;
            bool waitWhile;

            public static INextTaskSource Create(T state, Func<T, bool> predicate, PlayerLoopTiming timing, CancellationToken cancellationToken, bool waitWhile, out int token)
            {
                var result = Rent();
                result.state = state;
                result.predicate = predicate;
                result.waitWhile = waitWhile;
                result.cancellationToken = cancellationToken;
                token = result.core.Version;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(token);
                    throw;
                }
                return result;
            }

            protected override bool MoveNextCore()
            {
                try
                {
                    if (predicate(state) != waitWhile)
                    {
                        core.TrySetResult(AsyncUnit.Default);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                state = default;
                predicate = default;
                waitWhile = false;
                cancellationToken = default;
            }
        }

        sealed class WaitUntilCanceledPromise : LoopPromise<WaitUntilCanceledPromise, AsyncUnit>
        {
            // The token being awaited is data, not this task's cancellation source: it must not go into
            // LoopPromise.cancellationToken, because the base would cancel the task instead of letting
            // MoveNextCore observe the cancellation as a successful completion.
            CancellationToken waitToken;

            public static INextTaskSource Create(CancellationToken waitToken, PlayerLoopTiming timing, out int token)
            {
                var result = Rent();
                result.waitToken = waitToken;
                token = result.core.Version;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(token);
                    throw;
                }
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (waitToken.IsCancellationRequested)
                {
                    core.TrySetResult(AsyncUnit.Default);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                waitToken = default;
                cancellationToken = default;
            }
        }

        sealed class WaitUntilValueChangedPromise<T, U> : LoopPromise<WaitUntilValueChangedPromise<T, U>, U>
            where T : class
        {
            T target;
            Func<T, U> monitorFunction;
            U initialValue;
            IEqualityComparer<U> equalityComparer;

            public static INextTaskSource<U> Create(T target, Func<T, U> monitorFunction, U initialValue,
                IEqualityComparer<U> equalityComparer, PlayerLoopTiming timing, CancellationToken cancellationToken, out int token)
            {
                var result = Rent();
                result.target = target;
                result.monitorFunction = monitorFunction;
                result.initialValue = initialValue;
                result.equalityComparer = equalityComparer;
                result.cancellationToken = cancellationToken;
                token = result.core.Version;
                try
                {
                    PlayerLoopHelper.AddAction(timing, result);
                }
                catch
                {
                    result.ReturnToPool(token);
                    throw;
                }
                return result;
            }

            protected override bool MoveNextCore()
            {
                try
                {
                    // A destroyed Unity object cannot change values any more; ending as canceled keeps the
                    // caller from waiting forever on a dead target.
                    if (IsDestroyedUnityObject(target))
                    {
                        core.TrySetCanceled();
                        return false;
                    }

                    var current = monitorFunction(target);
                    var comparer = equalityComparer ?? EqualityComparer<U>.Default;
                    if (!comparer.Equals(current, initialValue))
                    {
                        core.TrySetResult(current);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    core.TrySetException(ex);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                target = default;
                monitorFunction = default;
                initialValue = default;
                equalityComparer = default;
                cancellationToken = default;
            }
        }
    }

    public readonly struct YieldAwaitable
    {
        readonly PlayerLoopTiming timing;

        public YieldAwaitable(PlayerLoopTiming timing)
        {
            this.timing = timing;
        }

        public Awaiter GetAwaiter()
        {
            return new Awaiter(timing);
        }

        public NextTask ToNextTask()
        {
            return NextTask.Yield(timing, CancellationToken.None);
        }

        public readonly struct Awaiter : ICriticalNotifyCompletion
        {
            readonly PlayerLoopTiming timing;

            public Awaiter(PlayerLoopTiming timing)
            {
                this.timing = timing;
            }

            public bool IsCompleted => false;

            public void GetResult() { }

            public void OnCompleted(Action continuation)
            {
                PlayerLoopHelper.AddContinuation(timing, continuation);
            }

            public void UnsafeOnCompleted(Action continuation)
            {
                PlayerLoopHelper.AddContinuation(timing, continuation);
            }
        }
    }
}
