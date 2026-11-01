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
                return token;
            }
        }

        void OnDestroy()
        {
            destroyed = true;
            var cts = cancellationTokenSource ?? new CancellationTokenSource();
            cancellationTokenSource = null;
            token = cts.Token; // the token outlives its source and stays canceled
            cts.Cancel();
            cts.Dispose();
        }
    }
}
#endif
