using System;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Next.Tasks.Editor
{
    /// <summary>
    /// Minimal diagnostics: lists pending (tracked) tasks, pending count and pool sizes.
    /// </summary>
    public class TaskTrackerWindow : EditorWindow
    {
        bool enableAutoReload;
        bool previousTracking;
        double lastReloadTime;

        [MenuItem("Window/NextTask/Task Tracker")]
        static void Open()
        {
            GetWindow<TaskTrackerWindow>("NextTask Tracker").Show();
        }

        // Tracking is opt-in (see TaskTracker.Enabled): collecting costs an Entry + WeakReference per
        // task, so it is only paid while somebody is actually looking. The window turns it on for as
        // long as it is open — and puts back whatever it found when it closes, so closing the window
        // never silently turns off tracking a project had enabled itself.
        void OnEnable()
        {
            enableAutoReload = EditorPrefs.GetBool("NextTaskTrackerWindow_EnableAutoReload", true);
            previousTracking = TaskTracker.Enabled;
            TaskTracker.Enabled = true;
        }

        void OnDisable() => TaskTracker.Enabled = previousTracking;

        void Update()
        {
            if (enableAutoReload && EditorApplication.timeSinceStartup - lastReloadTime > 0.5)
            {
                Repaint();
            }
        }

        void OnGUI()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                var autoReload = EditorGUILayout.ToggleLeft("Auto Reload", enableAutoReload);
                if (autoReload != enableAutoReload)
                {
                    // Persist the toggle: the value is read from EditorPrefs in OnEnable, so without this
                    // the user's choice was forgotten every time the window closed and the read was dead.
                    enableAutoReload = autoReload;
                    EditorPrefs.SetBool("NextTaskTrackerWindow_EnableAutoReload", enableAutoReload);
                }
                if (GUILayout.Button("Reload", GUILayout.Width(60)))
                {
                    Repaint();
                }
                if (GUILayout.Button("GC.Collect", GUILayout.Width(80)))
                {
                    GC.Collect(2, GCCollectionMode.Forced, true);
                    lastReloadTime = EditorApplication.timeSinceStartup;
                }
            }

            if (enableAutoReload) lastReloadTime = EditorApplication.timeSinceStartup;

            var entries = TaskTracker.Snapshot();
            EditorGUILayout.LabelField($"Pending Tasks: {entries.Count}", EditorStyles.boldLabel);

            var sb = new StringBuilder();
            foreach (var entry in entries)
            {
                var elapsed = DateTime.UtcNow - entry.AddTime;
                var status = (entry.Source.Target as INextTaskSource)?.UnsafeGetStatus() ?? NextTaskStatus.Pending;
                sb.AppendLine($"#{entry.TrackingId} {entry.Type} [{status}] {elapsed.TotalSeconds:F1}s");
            }
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.TextArea(sb.ToString(), GUILayout.ExpandHeight(true));
            }
        }
    }
}
