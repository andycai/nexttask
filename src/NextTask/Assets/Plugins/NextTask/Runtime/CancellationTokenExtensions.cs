#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Threading;
using UnityEngine;

namespace Next.Tasks
{
    public static class CancellationTokenExtensions
    {
        /// <summary>CancellationToken that is canceled when the GameObject is destroyed.</summary>
        public static CancellationToken GetCancellationTokenOnDestroy(this GameObject gameObject)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            return GetCanceller(gameObject).Token;
        }

        public static CancellationToken GetCancellationTokenOnDestroy(this Component component)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            return GetCanceller(component.gameObject).Token;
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
