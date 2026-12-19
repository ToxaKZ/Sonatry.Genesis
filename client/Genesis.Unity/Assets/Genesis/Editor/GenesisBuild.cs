using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Genesis.Editor
{
    public static class GenesisBuild
    {
        private const string ScenePath = "Assets/Scenes/ControlRoom.unity";

        public static void Build()
        {
            string output = Path.GetFullPath(Argument("-genesisOutput"));
            var target = Argument("-genesisTarget") switch
            {
                "osx-arm64" => BuildTarget.StandaloneOSX,
                "win-x64" => BuildTarget.StandaloneWindows64,
                var value => throw new BuildFailedException($"Unsupported target {value}.")
            };
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, target))
                throw new BuildFailedException($"Install Unity Build Support for {target}.");
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
#if UNITY_EDITOR_OSX
            if (target == BuildTarget.StandaloneOSX)
                UnityEditor.OSXStandalone.UserBuildSettings.architecture = OSArchitecture.ARM64;
#endif
            Directory.CreateDirectory(Path.GetDirectoryName(output));

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                target = target,
                locationPathName = output,
                options = BuildOptions.StrictMode
            });
            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException($"{target}: {report.summary.result}, {report.summary.totalErrors} errors.");
            Debug.Log($"Genesis player built: {output} ({target}, Mono, Unity {Application.unityVersion}, {PlayerSettings.fullScreenMode})");
        }

        private static string Argument(string key)
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, key);
            if (index < 0 || index + 1 == args.Length)
                throw new BuildFailedException($"Missing {key}.");
            return args[index + 1];
        }
    }
}
