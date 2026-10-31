using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Next.Tasks.Editor
{
    /// <summary>
    /// Builds a minimal Player package. This is a compile/AOT gate: a successful build does not
    /// prove that the built Player was launched or exercised on a device.
    /// </summary>
    public static class PlayerBuildGate
    {
        const BuildTarget Target = BuildTarget.WebGL;
        const string ScenePath = "Temp/NextTaskPlayerBuildGate.unity";
        const string OutputPath = "Builds/WebGL/NextTask";

        public static void BuildWebGL()
        {
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.WebGL, Target))
            {
                throw new InvalidOperationException(
                    "This Unity installation is missing WebGL Build Support. Install it before running the build gate.");
            }

            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.WebGL, Target))
            {
                throw new InvalidOperationException("Could not switch the Unity project to WebGL.");
            }

            var namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.WebGL);
            PlayerSettings.SetScriptingBackend(namedTarget, ScriptingImplementation.IL2CPP);
            PlayerSettings.SetManagedStrippingLevel(namedTarget, ManagedStrippingLevel.High);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var gateObject = new GameObject("NextTask Player Build Gate");
            gateObject.AddComponent<GameObjectDestroyCanceller>();
            Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
            EditorSceneManager.SaveScene(scene, ScenePath);

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = OutputPath,
                target = Target,
                targetGroup = BuildTargetGroup.WebGL,
                options = BuildOptions.None
            });

            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"WebGL Player build failed: {report.summary.result}, errors={report.summary.totalErrors}.");
            }

            Debug.Log($"NextTask WebGL gate succeeded: {report.summary.totalSize} bytes.");
        }
    }
}
