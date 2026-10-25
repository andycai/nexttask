#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Threading;

namespace Next.Tasks
{
    // What a combining promise must implement to be fed by CombineNode.
    internal interface ICombineSink
    {
        /// <summary>
        /// A subscribed source finished. <paramref name="epoch"/> is the promise version the
        /// subscription was made under: a late callback from a previous tenant of this pooled instance
        /// carries a stale epoch and must be dropped — after consuming the source, which is still a live
        /// pooled instance that has to go back.
        /// </summary>
        void OnSourceCompleted(INextTaskSource source, short token, int index, long generation);

        /// <summary>Subscribing to a child threw (stale token, already awaited twice).</summary>
        void OnSourceCompletedFailure(Exception exception, long subscribedGeneration);
    }

    // Pooled subscription node for the combining promises.
    //
    // The old engine built a fresh closure and a boxed (this, awaiter, index) tuple per child, collected
    // results into an object[] and unwrapped them through a second async state machine. The node replaces
    // all of that: it *is* the `state` argument of the completion callback, so subscribing costs nothing
    // once the pool is warm, and results go straight into the caller's typed array.
    internal sealed class CombineNode<TPromise> : ITaskPoolNode<CombineNode<TPromise>>
        where TPromise : class, ICombineSink
    {
        static TaskPool<CombineNode<TPromise>> pool;
        static bool poolRegistered;

        static readonly Action<object> s_onCompleted = state => ((CombineNode<TPromise>)state).Fire();

        CombineNode<TPromise> nextNode;
        public ref CombineNode<TPromise> NextNode => ref nextNode;

        TPromise parent;
        INextTaskSource source;
        short token;
        int index;
        long generation;

        CombineNode() { }

        static void EnsurePoolRegistered()
        {
            if (poolRegistered) return;
            poolRegistered = true;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        /// <summary>Hand the parent this source's completion, through a pooled node instead of a closure.</summary>
        public static void Subscribe(TPromise parent, INextTaskSource source, short token, int index, long generation)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var node))
            {
                node = new CombineNode<TPromise>();
            }
            node.parent = parent;
            node.source = source;
            node.token = token;
            node.index = index;
            node.generation = generation;
            try
            {
                source.OnCompleted(s_onCompleted, node, token);
            }
            catch
            {
                // Subscribing threw (stale token, already awaited twice): the node was never handed to
                // the source, so it still has to go back to its pool before the failure propagates.
                node.parent = null;
                node.source = null;
                node.token = 0;
                node.index = 0;
                node.generation = 0;
                pool.TryPush(node);
                throw;
            }
        }

        void Fire()
        {
            // Copy first, then release: the callback below can complete the promise, run user
            // continuations, and rent this very node again for another combination.
            var p = parent;
            var s = source;
            var t = token;
            var i = index;
            var g = generation;
            parent = null;
            source = null;
            token = 0;
            index = 0;
            generation = 0;
            pool.TryPush(this);

            if (p != null) p.OnSourceCompleted(s, t, i, g);
        }
    }

    internal static class CombineSubscribe
    {
        /// <summary>
        /// Subscribe one child. Returns false when subscribing faulted and the promise has already been
        /// told; the caller should stop subscribing.
        /// </summary>
        public static bool TrySubscribe<TPromise>(TPromise parent, INextTaskSource source, short token,
            int index, long generation) where TPromise : class, ICombineSink
        {
            try
            {
                // Fast path: an already-finished child never needs a node at all.
                if (source.GetStatus(token) != NextTaskStatus.Pending)
                {
                    parent.OnSourceCompleted(source, token, index, generation);
                    return true;
                }
                CombineNode<TPromise>.Subscribe(parent, source, token, index, generation);
                return true;
            }
            catch (Exception ex)
            {
                parent.OnSourceCompletedFailure(ex, generation);
                return false;
            }
        }
    }
}
