#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

#if !NEXTTASK_NETCORE
using System;
using System.Threading;
using UnityEngine;

namespace Next.Tasks
{
    public static class CancellationTokenExtensions
    {
        // Shared, allocation-free token for "this object is already gone".
        static readonly CancellationToken CanceledToken = new CancellationToken(canceled: true);

        /// <summary>CancellationToken that is canceled when the GameObject is destroyed.</summary>
        public static CancellationToken GetCancellationTokenOnDestroy(this GameObject gameObject)
        {
            // A real null is a caller bug. A destroyed-but-referenced object is Unity's fake null: it
            // compares equal to null while the reference is still alive. The two cases must be treated
            // apart — throwing for the second one is what used to leak every task started after a
            // destroy (and is exactly what UniTask avoids by returning an already-canceled token).
            if ((object)gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            if (gameObject == null) return CanceledToken;
            return GetCanceller(gameObject).Token;
        }

        public static CancellationToken GetCancellationTokenOnDestroy(this Component component)
        {
            if ((object)component == null) throw new ArgumentNullException(nameof(component));
            // Checked before touching `gameObject`: reading it on a dead component throws
            // MissingReferenceException in Unity, which would surface as a random crash instead of a
            // canceled token.
            if (component == null) return CanceledToken;

            var gameObject = component.gameObject;
            if (gameObject == null) return CanceledToken;
            return GetCanceller(gameObject).Token;
        }

        static GameObjectDestroyCanceller GetCanceller(GameObject gameObject)
        {
            if (!gameObject.TryGetComponent<GameObjectDestroyCanceller>(out var canceller))
            {
                canceller = gameObject.AddComponent<GameObjectDestroyCanceller>();
            }
            return canceller;
        }
    }

    /// <summary>
    /// Auto-created hook component; Do NOT add manually.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameObjectDestroyCanceller : MonoBehaviour
    {
        CancellationTokenSource cancellationTokenSource;
        CancellationToken token;
        bool destroyed;
        internal bool awakeCalled;
        bool monitorStarted;

        internal CancellationToken Token
        {
            get
            {
                // After destroy the issued token stays canceled. A late read used to build a fresh
                // source and hand back an uncanceled token, silently reviving destroy cancellation.
                if (destroyed) return token;

                if (cancellationTokenSource == null)
                {
                    cancellationTokenSource = new CancellationTokenSource();
                    token = cancellationTokenSource.Token;
                }

                // Unity calls Awake and OnDestroy only for objects that were active at least once.
                // A token taken on a never-activated object would therefore wait forever: no Awake,
                // and no OnDestroy when it is destroyed. Watch for the fake-null transition instead.
                if (!awakeCalled && !monitorStarted)
                {
                    monitorStarted = true;
                    try
                    {
                        AwakeMonitor.Start(this);
                    }
                    catch
                    {
                        // No player loop yet (or a manual one not initialized): keep the token usable.
                        // The monitor is best-effort — OnDestroy still covers every activated object.
                        monitorStarted = false;
                    }
                }

                return token;
            }
        }

        void Awake()
        {
            awakeCalled = true;
        }

        void OnDestroy() => Cancel();

        internal void Cancel()
        {
            if (destroyed) return;
            destroyed = true;
            var cts = cancellationTokenSource ?? new CancellationTokenSource();
            cancellationTokenSource = null;
            token = cts.Token; // the token outlives its source and stays canceled
            try
            {
                cts.Cancel();
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    // Unity calls OnDestroy only for objects that were active at least once (Unity calls Awake first).
    // For a token taken on a never-activated object there is no destroy callback at all — the object
    // simply turns into a fake null. This loop item polls for that transition and cancels through the
    // same path OnDestroy uses, so both cases produce one canceled token and one disposed source.
    internal sealed class AwakeMonitor : IPlayerLoopItem, IPlayerLoopItemDropped, ITaskPoolNode<AwakeMonitor>
    {
        static TaskPool<AwakeMonitor> pool;

        static AwakeMonitor()
        {
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        AwakeMonitor nextNode;
        public ref AwakeMonitor NextNode => ref nextNode;

        GameObjectDestroyCanceller canceller;
        bool released;

        internal static void Start(GameObjectDestroyCanceller target)
        {
            if (!pool.TryPop(out var monitor)) monitor = new AwakeMonitor();
            monitor.canceller = target;
            monitor.released = false;
            try
            {
                PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, monitor);
            }
            catch
            {
                // Never hold a canceller (and through it a Unity object) in a pooled item that is not
                // scheduled. The caller keeps the token usable; OnDestroy still covers activated objects.
                monitor.Release();
                throw;
            }
        }

        public bool MoveNext()
        {
            var target = canceller;

            // A real null reference: nothing left to watch.
            if ((object)target == null)
            {
                Release();
                return false;
            }

            // Fake null: the object was destroyed without an OnDestroy callback. Cancel now, before
            // returning the monitor to the pool (the canceller must not be reset first).
            if (target == null)
            {
                Release();
                try
                {
                    target.Cancel();
                }
                catch (Exception ex)
                {
                    // A cancellation callback threw. The object is gone either way; report the
                    // callback failure instead of aborting the player loop run.
                    NextTaskScheduler.PublishUnobservedTaskException(ex);
                }
                return false;
            }

            // Awake ran, so OnDestroy is guaranteed when the object is destroyed.
            if (target.awakeCalled)
            {
                Release();
                return false;
            }

            return true;
        }

        void Release()
        {
            // Release runs from three MoveNext exits, the Start failure path and a loop teardown; a
            // second push would put one instance behind two pool entries.
            if (released) return;
            released = true;
            canceller = null;
            pool.TryPush(this);
        }

        // A runner Clear drops items without calling MoveNext: return the pooled monitor (and release
        // the canceller) so a teardown cannot strand it.
        void IPlayerLoopItemDropped.OnLoopDropped() => Release();
    }
}
#endif
