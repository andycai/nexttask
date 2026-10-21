#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Next.Tasks
{
    // Minimal tracker: only in Editor, keeps weak references so it never leaks.
    public static class TaskTracker
    {
        public sealed class Entry
        {
            public readonly WeakReference Source;
            public readonly string Type;
            public readonly int TrackingId;
            public readonly DateTime AddTime;
            public Entry(WeakReference source, string type, int trackingId, DateTime addTime)
            {
                Source = source; Type = type; TrackingId = trackingId; AddTime = addTime;
            }
        }

        static readonly object gate = new object();
        static readonly List<Entry> list = new List<Entry>();
        static int trackingId;

        [Conditional("UNITY_EDITOR")]
        public static void TrackActiveTask(INextTaskSource task, int skipFrame)
        {
            lock (gate)
            {
                list.Add(new Entry(new WeakReference(task), task.GetType().Name, Interlocked.Increment(ref trackingId), DateTime.UtcNow));
                Purge();
            }
        }

        [Conditional("UNITY_EDITOR")]
        public static void RemoveTracking(INextTaskSource task)
        {
            lock (gate)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].Source != null && ReferenceEquals(list[i].Source.Target, task))
                    {
                        list.RemoveAt(i);
                    }
                }
            }
        }

        /// <summary>Snapshot of currently tracked (pending) tasks. Only live weak references.</summary>
        public static List<Entry> Snapshot()
        {
            lock (gate)
            {
                Purge();
                return new List<Entry>(list);
            }
        }

        static void Purge()
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var source = list[i].Source;
                if (source == null || !source.IsAlive)
                {
                    list.RemoveAt(i);
                }
            }
        }
    }
}
