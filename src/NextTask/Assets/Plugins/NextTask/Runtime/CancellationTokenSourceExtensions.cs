#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Threading;

namespace Next.Tasks
{
    public static class CancellationTokenSourceExtensions
    {
        /// <summary>
        /// Cancels <paramref name="cancellationTokenSource"/> once <paramref name="delayTimeSpan"/> has
        /// elapsed on the player loop. Unlike <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/>
        /// this uses the engine clock (so <see cref="DelayType.DeltaTime"/> stops while paused) and does
        /// not allocate a timer or a callback.
        /// </summary>
        /// <returns>
        /// A handle that cancels the scheduled cancellation. Dispose it to keep the token alive. Declare
        /// it with <c>var</c> (or <see cref="CancelAfterSlimHandle"/>) — assigning the handle to
        /// <see cref="IDisposable"/> boxes it once.
        /// </returns>
        public static CancelAfterSlimHandle CancelAfterSlim(this CancellationTokenSource cancellationTokenSource,
            TimeSpan delayTimeSpan, DelayType delayType = DelayType.DeltaTime,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            if (cancellationTokenSource == null) throw new ArgumentNullException(nameof(cancellationTokenSource));
            return LoopTimer.Schedule(cancellationTokenSource, delayTimeSpan, delayType, timing);
        }

        public static CancelAfterSlimHandle CancelAfterSlim(this CancellationTokenSource cancellationTokenSource,
            int millisecondsDelay, DelayType delayType = DelayType.DeltaTime,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => CancelAfterSlim(cancellationTokenSource, TimeSpan.FromMilliseconds(millisecondsDelay), delayType, timing);
    }

    /// <summary>
    /// Handle for a scheduled <see cref="CancellationTokenSourceExtensions.CancelAfterSlim"/>. Disposing
    /// it before the deadline keeps the source alive; disposing it after the deadline (or twice) does
    /// nothing. It is a struct so the cancel path stays allocation-free.
    /// </summary>
    public readonly struct CancelAfterSlimHandle : IDisposable
    {
        readonly LoopTimer timer;
        readonly int lease;

        internal CancelAfterSlimHandle(LoopTimer timer, int lease)
        {
            this.timer = timer;
            this.lease = lease;
        }

        public void Dispose() => timer?.TryDispose(lease);
    }

    /// <summary>
    /// A reusable timeout token: every <see cref="Reset"/> restarts the same countdown and keeps
    /// <see cref="Token"/> valid, so one controller can guard a loop of requests instead of allocating
    /// a <see cref="CancellationTokenSource"/> and a timer per iteration.
    /// </summary>
    public sealed class TimeoutController : IDisposable
    {
        readonly CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
        CancelAfterSlimHandle timer;
        bool disposed;

        public CancellationToken Token => cancellationTokenSource.Token;

        public static TimeoutController CreateWithoutTimeout() => new TimeoutController();

        /// <summary>
        /// Restarts the countdown. The token is not canceled by a reset; it is canceled when the new
        /// deadline elapses. A controller that already timed out cannot be reset (create a new one).
        /// </summary>
        public void Reset(TimeSpan timeout, DelayType delayType = DelayType.DeltaTime,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
        {
            ThrowIfDisposed();
            if (cancellationTokenSource.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "This TimeoutController has already timed out or been canceled; create a new one.");
            }
            timer.Dispose();
            timer = cancellationTokenSource.CancelAfterSlim(timeout, delayType, timing);
        }

        public void Reset(int millisecondsTimeout, DelayType delayType = DelayType.DeltaTime,
            PlayerLoopTiming timing = PlayerLoopTiming.Update)
            => Reset(TimeSpan.FromMilliseconds(millisecondsTimeout), delayType, timing);

        /// <summary>Stops the countdown and cancels the token; the controller cannot be reused.</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                timer.Dispose();
            }
            finally
            {
                timer = default;
                try
                {
                    cancellationTokenSource.Cancel();
                }
                finally
                {
                    // Cancel() rethrows callbacks registered on the token; Dispose() must still run.
                    cancellationTokenSource.Dispose();
                }
            }
        }

        void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(TimeoutController));
        }
    }

    // One-shot engine-clock timer behind CancelAfterSlim and TimeoutController. It is a pooled loop
    // item rather than a BCL timer: the BCL timer runs on a thread-pool thread, cannot read Time.time,
    // and allocates a Timer plus a callback registration per call.
    internal sealed class LoopTimer : IPlayerLoopItem, IPlayerLoopItemDropped, ITaskPoolNode<LoopTimer>
    {
        static TaskPool<LoopTimer> pool;

        static LoopTimer()
        {
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        LoopTimer nextNode;
        public ref LoopTimer NextNode => ref nextNode;

        CancellationTokenSource target;
        double deadline;
        double duration;
        DelayType delayType;
        bool deadlinePending;
        bool disposed;
        int lease;

        internal static CancelAfterSlimHandle Schedule(CancellationTokenSource target, TimeSpan delay,
            DelayType delayType, PlayerLoopTiming timing)
        {
            if (!pool.TryPop(out var timer)) timer = new LoopTimer();
            var currentLease = ++timer.lease;
            timer.target = target;
            timer.duration = delay.TotalSeconds;
            timer.delayType = delayType;
            timer.deadlinePending = !NextTaskClock.CanReadNow;
            timer.deadline = timer.deadlinePending ? 0d : NextTaskClock.Now(delayType) + timer.duration;
            timer.disposed = false;

            try
            {
                PlayerLoopHelper.AddAction(timing, timer);
            }
            catch
            {
                timer.Release();
                throw;
            }

            return new CancelAfterSlimHandle(timer, currentLease);
        }

        // Only a live lease may disarm the timer: a handle disposed after the timer fired must not
        // touch an instance that has already been re-rented by another caller.
        internal void TryDispose(int handleLease)
        {
            if (handleLease != lease || disposed) return;
            disposed = true;
            target = null;
        }

        // A runner Clear drops items without calling MoveNext: return the pooled timer so a teardown
        // cannot strand it.
        void IPlayerLoopItemDropped.OnLoopDropped() => Release();

        public bool MoveNext()
        {
            if (disposed)
            {
                Release();
                return false;
            }

            if (deadlinePending)
            {
                deadline = NextTaskClock.Now(delayType) + duration;
                deadlinePending = false;
            }

            if (NextTaskClock.Now(delayType) < deadline) return true;

            var source = target;
            target = null;
            Release();

            if (source != null)
            {
                try
                {
                    source.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The caller disposed the source first; the deadline is moot.
                }
                catch (Exception ex)
                {
                    // A cancellation callback threw. The timer did fire; report the callback failure
                    // instead of letting it abort the loop run.
                    NextTaskScheduler.PublishUnobservedTaskException(ex);
                }
            }

            return false;
        }

        void Release()
        {
            target = null;
            duration = 0d;
            delayType = DelayType.DeltaTime;
            deadline = 0d;
            deadlinePending = false;
            disposed = false;
            pool.TryPush(this);
        }
    }
}
