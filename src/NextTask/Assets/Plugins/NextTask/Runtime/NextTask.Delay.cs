#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;

namespace Next.Tasks
{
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

        /// <summary>Delay by time; ignoreTimeScale=true uses Time.unscaledDeltaTime.</summary>
        public static NextTask Delay(int millisecondsDelay, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            return Delay(TimeSpan.FromMilliseconds(millisecondsDelay), ignoreTimeScale, delayTiming, cancellationToken);
        }

        public static NextTask Delay(TimeSpan delayTimeSpan, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (delayTimeSpan < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delayTimeSpan));
            return new NextTask(DelayPromise.Create(delayTimeSpan, ignoreTimeScale, delayTiming, cancellationToken, out var token), token);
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
            return new NextTask(WaitUntilPromise.Create(predicate, timing, cancellationToken, out var token), token);
        }

        public static NextTask WaitUntil<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return new NextTask(WaitUntilPromise<T>.Create(state, predicate, timing, cancellationToken, out var token), token);
        }

        sealed class YieldPromise : LoopPromise<YieldPromise, AsyncUnit>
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

        sealed class NextFramePromise : LoopPromise<NextFramePromise, AsyncUnit>
        {
            int initialFrame;

            public static INextTaskSource Create(PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.initialFrame = PlayerLoopHelper.IsMainThread ? Time.frameCount : -1;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (initialFrame == Time.frameCount) return true; // skip in initial frame
                core.TrySetResult(AsyncUnit.Default);
                return false;
            }

            protected override void ResetState() => cancellationToken = default;
        }

        sealed class DelayPromise : LoopPromise<DelayPromise, AsyncUnit>
        {
            int initialFrame;
            float delayTimeSpan;
            float elapsed;
            bool ignoreTimeScale;

            public static INextTaskSource Create(TimeSpan delayTimeSpan, bool ignoreTimeScale, PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.elapsed = 0.0f;
                result.delayTimeSpan = (float)delayTimeSpan.TotalSeconds;
                result.ignoreTimeScale = ignoreTimeScale;
                result.initialFrame = PlayerLoopHelper.IsMainThread ? Time.frameCount : -1;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                if (elapsed == 0.0f && initialFrame == Time.frameCount) return true; // skip in initial frame

                elapsed += ignoreTimeScale ? Time.unscaledDeltaTime : Time.deltaTime;
                if (elapsed >= delayTimeSpan)
                {
                    core.TrySetResult(AsyncUnit.Default);
                    return false;
                }
                return true;
            }

            protected override void ResetState()
            {
                delayTimeSpan = default;
                elapsed = default;
                ignoreTimeScale = default;
                cancellationToken = default;
            }
        }

        sealed class DelayFramePromise : LoopPromise<DelayFramePromise, AsyncUnit>
        {
            int initialFrame;
            int delayFrameCount;
            int currentFrameCount;

            public static INextTaskSource Create(int delayFrameCount, PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.delayFrameCount = delayFrameCount;
                result.initialFrame = PlayerLoopHelper.IsMainThread ? Time.frameCount : -1;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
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
                    if (initialFrame == Time.frameCount) return true; // skip in initial frame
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

        sealed class WaitUntilPromise : LoopPromise<WaitUntilPromise, AsyncUnit>
        {
            Func<bool> predicate;

            public static INextTaskSource Create(Func<bool> predicate, PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.predicate = predicate;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                try
                {
                    if (predicate())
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
                cancellationToken = default;
            }
        }

        sealed class WaitUntilPromise<T> : LoopPromise<WaitUntilPromise<T>, AsyncUnit>
        {
            T state;
            Func<T, bool> predicate;

            public static INextTaskSource Create(T state, Func<T, bool> predicate, PlayerLoopTiming timing, CancellationToken cancellationToken, out short token)
            {
                var result = Rent();
                result.state = state;
                result.predicate = predicate;
                result.cancellationToken = cancellationToken;
                PlayerLoopHelper.AddAction(timing, result);
                token = result.core.Version;
                return result;
            }

            protected override bool MoveNextCore()
            {
                try
                {
                    if (predicate(state))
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
