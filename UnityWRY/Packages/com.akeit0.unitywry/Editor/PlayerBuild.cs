using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityWry.Editor
{
    internal sealed class PlayerBuild : BuildPlayerProcessor
    {
        public override void PrepareForBuild(BuildPlayerContext context)
        {
            var build = context.BuildPlayerOptions;
            if (build.target != BuildTarget.StandaloneOSX && build.target != BuildTarget.StandaloneWindows64) return;
            string package = PackageInfo.FindForAssembly(typeof(PlayerBuild).Assembly).resolvedPath;
            const string notices = "ThirdPartyNotices.txt";
            context.AddAdditionalPathToStreamingAssets(Path.Combine(package, notices), PreviewHost.PlayerDirectory + "/" + notices);
            const string define = "UNITYWRY_PLAYER_TEXTURES";
            var symbols = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Standalone).Split(';');
            if (Array.IndexOf(symbols, define) < 0 && Array.IndexOf(build.extraScriptingDefines ?? Array.Empty<string>(), define) < 0)
                return;
            string relative = build.target == BuildTarget.StandaloneOSX ? "macOS/wry_preview" : "Windows/wry_preview.exe";
            string host = Path.Combine(package, "Tools~", relative);
            if (!File.Exists(host))
                throw new BuildFailedException($"UNITYWRY_PLAYER_TEXTURES requires {host}. Build the optional texture host for the target platform first.");
            context.AddAdditionalPathToStreamingAssets(host,
                PreviewHost.PlayerDirectory + "/" + Path.GetFileName(relative));
        }
    }
}
