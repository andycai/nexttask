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

        static readonly object gate = new object();

        // Weak keys, on purpose. A Dictionary<INextTaskSource, Entry> keys strongly, so the tracker
        // pinned every pending task it was watching: the finalizer-based "unobserved exception" test
        // stopped firing the moment tracking was actually compiled in, i.e. the diagnostic created the
        // leak it exists to find. ConditionalWeakTable keys by reference identity and drops an entry as
        // soon as its task is collectable, which also removes the hand-written purge.
        static readonly ConditionalWeakTable<INextTaskSource, Entry> entries =
            new ConditionalWeakTable<INextTaskSource, Entry>();
        static int trackingId;

        /// <summary>
        /// Whether collecting is on. Off by default: in the editor every tracked task costs an Entry, a
        /// WeakReference and a dictionary insert, which is real overhead for a diagnostic nobody is
        /// looking at. The Tracker window turns it on while it is open; tests opt in explicitly.
        /// In a player build the <see cref="TrackActiveTask"/> call sites are removed at compile time,
        /// so this flag never costs anything there.
        /// </summary>
        public static bool Enabled { get; set; }

        /// <summary>Record the creation stack for each tracked task. Off by default: capturing a stack
        /// is the expensive part of tracking, so it must be an explicit opt-in.</summary>
        public static bool CaptureStacks { get; set; }

        /// <summary>Tasks pending longer than this are flagged by <see cref="Entry.IsTimedOut"/>.
        /// <see cref="TimeSpan.Zero"/> disables timeout flagging.</summary>
        public static TimeSpan TimeoutThreshold { get; set; } = TimeSpan.Zero;

        /// <summary>Number of currently tracked tasks (live references only).</summary>
        public static int Count
        {
            get { lock (gate) { return CountLocked(); } }
        }

        static int CountLocked()
        {
            var count = 0;
            foreach (var pair in entries) count++;
            return count;
        }

        /// <summary>Number of tracked tasks exceeding <see cref="TimeoutThreshold"/>.</summary>
        public static int TimedOutCount
        {
            get
            {
                lock (gate)
                {
                    if (TimeoutThreshold <= TimeSpan.Zero) return 0;
                    var count = 0;
                    foreach (var pair in entries)
                    {
                        if (pair.Value.IsTimedOut) count++;
                    }
                    return count;
                }
            }
        }

        /// <summary>
        /// Register a task. Two Conditional attributes because "editor" and "the host test suite" are
        /// different builds: UNITY_EDITOR is defined by Unity, NEXTTASK_TASK_TRACKING by
        /// scripts/verify.sh. Without the second one, the host suite's "tracker is empty" assertions
        /// were compiled away and could never fail — a green check that proved nothing.
        /// </summary>
        [Conditional("UNITY_EDITOR")]
        [Conditional("NEXTTASK_TASK_TRACKING")]
        public static void TrackActiveTask(INextTaskSource task, int skipFrame)
        {
            if (!Enabled) return;

            var stack = CaptureStacks ? CaptureStack(skipFrame) : null;
            var entry = new Entry(
                new WeakReference(task),
                task.GetType().Name,
                Interlocked.Increment(ref trackingId),
                DateTime.UtcNow,
                stack);

            lock (gate)
            {
                // Replace, not add: a pooled source can be rented and tracked again. ConditionalWeakTable
                // has no indexer setter on every Unity profile, so remove-then-add is the portable form.
                entries.Remove(task);
                entries.Add(task, entry);
            }
        }

        /// <summary>
        /// The creation stack without the frames every entry shares. <c>skipFrame</c> counts frames starting
        /// at this method (the call sites pass the number of library frames between their caller and the
        /// tracker), and <c>Environment.StackTrace</c> adds one more in front of it: the runtime's own
        /// <c>System.Environment.get_StackTrace</c> frame. Without the trim, every entry's first lines named
        /// the tracker instead of the code that created the task — the only thing the capture is for.
        /// </summary>
        static string CaptureStack(int skipFrame)
        {
            var lines = Environment.StackTrace.Split('\n');
            var toDrop = skipFrame + 1; // + the runtime's get_StackTrace frame
            var dropped = 0;
            var kept = new List<string>(lines.Length);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (dropped < toDrop && line.TrimStart().StartsWith("at ", StringComparison.Ordinal))
                {
                    dropped++;
                    continue;
                }
                kept.Add(line);
            }
            return string.Join("\n", kept);
        }

        [Conditional("UNITY_EDITOR")]
        [Conditional("NEXTTASK_TASK_TRACKING")]
        public static void RemoveTracking(INextTaskSource task)
        {
            // RemoveTracking is deliberately *not* gated on Enabled: a task tracked while the flag was
            // on must still be removed after the flag goes off, otherwise stale entries pin the table.
            lock (gate)
            {
                entries.Remove(task);
            }
        }

        /// <summary>Snapshot of currently tracked (pending) tasks. Only live weak references.</summary>
        public static List<Entry> Snapshot()
        {
            lock (gate)
            {
                var copy = new List<Entry>(CountLocked());
                foreach (var pair in entries) copy.Add(pair.Value);
                return copy;
            }
        }

        /// <summary>Snapshot of what is pending, as "Type#id" strings; used by failure messages so a
        /// leftover names itself instead of only raising a count.</summary>
        public static string DescribePending()
        {
            var snapshot = Snapshot();
            var parts = new List<string>(snapshot.Count);
            for (var i = 0; i < snapshot.Count; i++) parts.Add(snapshot[i].Type + "#" + snapshot[i].TrackingId);
            return string.Join(", ", parts);
        }

        /// <summary>Drop every tracked entry. Does not affect the tasks themselves.</summary>
        public static void Clear()
        {
            lock (gate)
            {
                // ConditionalWeakTable.Clear is not on every Unity profile; enumerate instead.
                var keys = new List<INextTaskSource>();
                foreach (var pair in entries) keys.Add(pair.Key);
                for (var i = 0; i < keys.Count; i++) entries.Remove(keys[i]);
            }
        }
    }
}
