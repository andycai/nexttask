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

        const BuildTarget PlayerTarget = BuildTarget.StandaloneOSX;
        const string PlayerScenePath = "Temp/NextTaskPlayerSmoke.unity";
        const string PlayerOutputPath = "Builds/macOS/NextTask.app";
        public const string SmokeDefine = "NEXTTASK_PLAYER_SMOKE";

        /// <summary>
        /// Builds a macOS IL2CPP Player that runs the PlayerSmoke gate on startup, so the AOT backend,
        /// the Boehm GC and the ENABLE_IL2CPP branch are exercised on a real Player, not only on Mono.
        /// The gate code lives in PlayerSmoke.cs behind NEXTTASK_PLAYER_SMOKE and is passed here through
        /// extraScriptingDefines: the define never reaches ProjectSettings, so a normal Player build is
        /// unaffected. Pair with scripts/il2cpp-smoke.sh, which launches the app and greps its log.
        /// </summary>
        public static void BuildMacOSIL2CPP()
        {
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, PlayerTarget))
            {
                throw new InvalidOperationException(
                    "This Unity installation is missing macOS Build Support. Install it before running the IL2CPP Player gate.");
            }

            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, PlayerTarget))
            {
                throw new InvalidOperationException("Could not switch the Unity project to the macOS standalone target.");
            }

            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.IL2CPP);
            // Low, not High: the smoke gate is a runtime-correctness check. Stripping is a separate
            // gate (WebGL uses High), and a stripped-away bootstrap would look like a runtime failure.
            PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone, ManagedStrippingLevel.Low);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Directory.CreateDirectory(Path.GetDirectoryName(PlayerScenePath));
            EditorSceneManager.SaveScene(scene, PlayerScenePath);

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { PlayerScenePath },
                locationPathName = PlayerOutputPath,
                target = PlayerTarget,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.None,
                extraScriptingDefines = new[] { SmokeDefine }
            });

            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"macOS IL2CPP Player build failed: {report.summary.result}, errors={report.summary.totalErrors}.");
            }

            Debug.Log($"NextTask macOS IL2CPP Player gate built: {PlayerOutputPath} ({report.summary.totalSize} bytes).");
        }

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
