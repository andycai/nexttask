#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Next.Tasks
{
    // Editor-only task tracker. Registration and removal are O(1): entries live in a dictionary
    // keyed by reference identity, so a completion no longer walks the whole table.
    //
    // Everything in here is [Conditional("UNITY_EDITOR")] on the hot path, and the expensive parts
    // (stack capture) stay off until someone turns them on. Release builds carry none of it.
    public static class TaskTracker
    {
        public sealed class Entry
        {
            public readonly WeakReference Source;
            public readonly string Type;
            public readonly int TrackingId;
            public readonly DateTime AddTime;
            /// <summary>Captured creation stack; null unless <see cref="CaptureStacks"/> is on.</summary>
            public readonly string StackTrace;

            public Entry(WeakReference source, string type, int trackingId, DateTime addTime, string stackTrace)
            {
                Source = source;
                Type = type;
                TrackingId = trackingId;
                AddTime = addTime;
                StackTrace = stackTrace;
            }

            public TimeSpan PendingFor => DateTime.UtcNow - AddTime;

            public bool IsTimedOut => TaskTracker.TimeoutThreshold > TimeSpan.Zero &&
                                      PendingFor > TaskTracker.TimeoutThreshold;
        }

        sealed class ReferenceComparer : IEqualityComparer<INextTaskSource>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(INextTaskSource x, INextTaskSource y) => ReferenceEquals(x, y);

            public int GetHashCode(INextTaskSource obj) => RuntimeHelpers.GetHashCode(obj);
        }

        static readonly object gate = new object();
        static readonly Dictionary<INextTaskSource, Entry> entries =
            new Dictionary<INextTaskSource, Entry>(ReferenceComparer.Instance);
        static int trackingId;

        /// <summary>Record the creation stack for each tracked task. Off by default: capturing a stack
        /// is the expensive part of tracking, so it must be an explicit opt-in.</summary>
        public static bool CaptureStacks { get; set; }

        /// <summary>Tasks pending longer than this are flagged by <see cref="Entry.IsTimedOut"/>.
        /// <see cref="TimeSpan.Zero"/> disables timeout flagging.</summary>
        public static TimeSpan TimeoutThreshold { get; set; } = TimeSpan.Zero;

        /// <summary>Number of currently tracked tasks (live references only).</summary>
        public static int Count
        {
            get { lock (gate) { Purge(); return entries.Count; } }
        }

        /// <summary>Number of tracked tasks exceeding <see cref="TimeoutThreshold"/>.</summary>
        public static int TimedOutCount
        {
            get
            {
                lock (gate)
                {
                    Purge();
                    if (TimeoutThreshold <= TimeSpan.Zero) return 0;
                    var count = 0;
                    foreach (var entry in entries.Values)
                    {
                        if (entry.IsTimedOut) count++;
                    }
                    return count;
                }
            }
        }

        [Conditional("UNITY_EDITOR")]
        public static void TrackActiveTask(INextTaskSource task, int skipFrame)
        {
            var stack = CaptureStacks ? Environment.StackTrace : null;
            lock (gate)
            {
                entries[task] = new Entry(
                    new WeakReference(task),
                    task.GetType().Name,
                    Interlocked.Increment(ref trackingId),
                    DateTime.UtcNow,
                    stack);

                // Bounded cleanup: abandoned (never-removed) tasks would otherwise pin the table.
                if (entries.Count > PurgeThreshold) Purge();
            }
        }

        [Conditional("UNITY_EDITOR")]
        public static void RemoveTracking(INextTaskSource task)
        {
            lock (gate)
            {
                entries.Remove(task);
            }
        }

        const int PurgeThreshold = 4096;

        /// <summary>Snapshot of currently tracked (pending) tasks. Only live weak references.</summary>
        public static List<Entry> Snapshot()
        {
            lock (gate)
            {
                Purge();
                var copy = new List<Entry>(entries.Count);
                foreach (var entry in entries.Values) copy.Add(entry);
                return copy;
            }
        }

        /// <summary>Drop every tracked entry. Does not affect the tasks themselves.</summary>
        public static void Clear()
        {
            lock (gate)
            {
                entries.Clear();
            }
        }

        static void Purge()
        {
            // Collect dead keys first: mutating while enumerating is not allowed.
            List<INextTaskSource> dead = null;
            foreach (var pair in entries)
            {
                var reference = pair.Value.Source;
                if (reference == null || !reference.IsAlive)
                {
                    (dead ?? (dead = new List<INextTaskSource>())).Add(pair.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) entries.Remove(dead[i]);
        }
    }
}
