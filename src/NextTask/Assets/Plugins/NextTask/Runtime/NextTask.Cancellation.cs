#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;

namespace Next.Tasks
{
    // Takes over a task that nobody is going to await. Registering here (instead of letting the
    // GC finalizer notice) makes the outcome deterministic: the pooled source is returned now,
    // the tracker stops reporting it, and a fault is routed through NextTaskScheduler at a known
    // time instead of "whenever a GC happens".
    //
    // This type only lives in its own file; the NextTask/NextTask<T> Forget() members that use it are
    // declared in NextTask.cs, next to the fields they read. Splitting a partial type's members over
    // several files breaks this project's isolated per-file C# analysis (see LESSONS.md).
    internal sealed class ForgetState : ITaskPoolNode<ForgetState>
    {
        static TaskPool<ForgetState> pool;
        static bool poolRegistered;

        ForgetState nextNode;
        public ref ForgetState NextNode => ref nextNode;

        INextTaskSource source;
        short token;

        static readonly Action<object> InvokeContinuation = Continuation;

        static void EnsurePoolRegistered()
        {
            if (poolRegistered) return;
            poolRegistered = true;
            TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
        }

        public static void Register(INextTaskSource source, short token)
        {
            EnsurePoolRegistered();
            if (!pool.TryPop(out var state))
            {
                state = new ForgetState();
            }

            state.source = source;
            state.token = token;
            // Throws on a stale token exactly like a double await would, so a second take-over of the
            // same task can never silently consume somebody else's rented instance.
            source.OnCompleted(InvokeContinuation, state, token);
        }

        static void Continuation(object state)
        {
            var self = (ForgetState)state;
            var source = self.source;
            var token = self.token;

            self.source = null;
            self.token = 0;
            pool.TryPush(self);

            Consume(source, token);
        }

        public static void Consume(INextTaskSource source, short token)
        {
            try
            {
                source.GetResult(token);
            }
            catch (Exception ex)
            {
                // Same routing as an exception nobody looked at: UnobservedTaskException, with
                // OperationCanceledException filtered out by default.
                NextTaskScheduler.PublishUnobservedTaskException(ex);
            }
        }
    }

    // Declared per-file like NextTask.Delay.cs / NextTask.WhenAll.cs: this project keeps each
    // feature's own `partial struct` next to the code that implements it.
    public readonly partial struct NextTask
    {
        /// <summary>
        /// Take over a task nobody will await. Stops reporting it as pending once it finishes and
        /// routes a fault to <see cref="NextTaskScheduler.UnobservedTaskException"/>.
        /// </summary>
        public void Forget()
        {
            if (source == null) return; // default/completed: nothing to take over
            ForgetState.Register(source, token);
        }
    }

    public readonly partial struct NextTask<T>
    {
        /// <summary>
        /// Take over a task nobody will await, discarding its result. Faults go to
        /// <see cref="NextTaskScheduler.UnobservedTaskException"/>.
        /// </summary>
        public void Forget()
        {
            if (source == null) return;
            ForgetState.Register(source, token);
        }
    }
}
