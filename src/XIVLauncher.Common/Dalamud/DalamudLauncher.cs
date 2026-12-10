using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Serilog;
using XIVLauncher.Common.PlatformAbstractions;

namespace XIVLauncher.Common.Dalamud
{
    public class DalamudLauncher
    {
        private readonly DalamudLoadMethod loadMethod;
        private readonly DirectoryInfo gamePath;
        private readonly DirectoryInfo configDirectory;
        private readonly DirectoryInfo logPath;
        private readonly ClientLanguage language;
        private readonly IDalamudRunner runner;
        private readonly DalamudUpdater updater;
        private readonly int injectionDelay;
        private readonly bool fakeLogin;
        private readonly bool noPlugin;
        private readonly bool noThirdPlugin;
        private readonly string troubleshootingData;

        public enum DalamudInstallState
        {
            Ok,
            Failed,
            OutOfDate,
        }

        public DalamudLauncher(IDalamudRunner runner, DalamudUpdater updater, DalamudLoadMethod loadMethod, DirectoryInfo gamePath, DirectoryInfo configDirectory, DirectoryInfo logPath,
                               ClientLanguage clientLanguage, int injectionDelay, bool fakeLogin, bool noPlugin, bool noThirdPlugin, string troubleshootingData)
        {
            this.runner = runner;
            this.updater = updater;
            this.loadMethod = loadMethod;
            this.gamePath = gamePath;
            this.configDirectory = configDirectory;
            this.logPath = logPath;
            this.language = clientLanguage;
            this.injectionDelay = injectionDelay;
            this.fakeLogin = fakeLogin;
            this.noPlugin = noPlugin;
            this.noThirdPlugin = noThirdPlugin;
            this.troubleshootingData = troubleshootingData;
        }

        // CN（P3 §7.1/§1.3）：卫月源切 ottercorp aonyx（SupportedGameVer 与国服客户端一致，2026-12-11 实测 200）。
        // 注意 aonyx 不接受 goatcorp 的 bucket 灰度参数（带 &bucket= 会被 301 到无参 URL），调用处不得追加。
        public const string REMOTE_BASE_ROOT = "https://aonyx.ffxiv.wang";
        public const string REMOTE_BASE = REMOTE_BASE_ROOT + "/Dalamud/Release/VersionInfo?appId=xom&track=";

        public DalamudInstallState HoldForUpdate(DirectoryInfo gamePath)
        {
            Log.Information("[HOOKS] DalamudLauncher::HoldForUpdate(gp:{0})", gamePath.FullName);

            if (this.updater.State != DalamudUpdater.DownloadState.Done)
                this.updater.ShowOverlay();

            while (this.updater.State != DalamudUpdater.DownloadState.Done)
            {
                if (this.updater.State == DalamudUpdater.DownloadState.NoIntegrity)
                {
                    this.updater.CloseOverlay();
                    throw new DalamudRunnerException("Updater returned no integrity.", this.updater.EnsurementException);
                }

                Thread.Yield();
            }

            if (!this.updater.Runner.Exists)
                throw new DalamudRunnerException("Runner did not exist.");

            var applicable = this.updater.ReCheckVersion(gamePath) ?? throw new DalamudRunnerException("ReCheckVersion returned null.");
            if (!applicable)
            {
                this.updater.SetOverlayProgress(IDalamudLoadingOverlay.DalamudUpdateStep.Unavailable);
                this.updater.ShowOverlay();

                // CN（§7.2）：版本比对失败必须留下可排查的日志（Soil 6.8.1 只打了 "ReCheckVersion fail"，无从归因）
                var localGameVer = Repository.Ffxiv.GetVer(gamePath);
                string supportedGameVer = "";
                try
                {
                    var versionJson = new FileInfo(Path.Combine(this.updater.Runner.DirectoryName!, "version.json"));
                    if (versionJson.Exists)
                        supportedGameVer = DalamudVersionInfo.Load(versionJson).SupportedGameVer ?? "";
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[HOOKS] ReCheckVersion: could not read installed version.json");
                }

                Log.Error("[HOOKS] ReCheckVersion fail: game={0}, dalamud supports={1}", localGameVer, supportedGameVer);

                return DalamudInstallState.OutOfDate;
            }

            return DalamudInstallState.Ok;
        }

        public Process Run(FileInfo gameExe, string gameArgs, IDictionary<string, string> environment)
        {
            Log.Information("[HOOKS] DalamudLauncher::Run(gp:{0}, cl:{1})", this.gamePath.FullName, this.language);

            var ingamePluginPath = Path.Combine(this.configDirectory.FullName, "installedPlugins");

            Directory.CreateDirectory(ingamePluginPath);

            var startInfo = new DalamudStartInfo
            {
                Language = language,
                PluginDirectory = ingamePluginPath,
                ConfigurationPath = GetConfigPath(this.configDirectory),
                LoggingPath = this.logPath.FullName,
                AssetDirectory = this.updater.AssetDirectory.FullName,
                GameVersion = Repository.Ffxiv.GetVer(gamePath),
                WorkingDirectory = this.updater.Runner.Directory?.FullName,
                DelayInitializeMs = this.injectionDelay,
                TroubleshootingPackData = this.troubleshootingData,
            };

            if (this.loadMethod != DalamudLoadMethod.ACLonly)
                Log.Information("[HOOKS] DelayInitializeMs: {0}", startInfo.DelayInitializeMs);

            switch (this.loadMethod)
            {
                case DalamudLoadMethod.EntryPoint:
                    Log.Verbose("[HOOKS] Now running OEP rewrite");
                    break;

                case DalamudLoadMethod.DllInject:
                    Log.Verbose("[HOOKS] Now running DLL inject");
                    break;

                case DalamudLoadMethod.ACLonly:
                    Log.Verbose("[HOOKS] Now running ACL-only fix without injection");
                    break;
            }

            // Can be null for custom runners
            if (this.updater.ResolvedBranch != null)
                environment.Add("DALAMUD_BRANCH", this.updater.ResolvedBranch.Track);

            var process = this.runner.Run(this.updater.Runner, this.fakeLogin, this.noPlugin, this.noThirdPlugin, gameExe, gameArgs, environment, this.loadMethod, startInfo);

            this.updater.CloseOverlay();

            if (this.loadMethod != DalamudLoadMethod.ACLonly)
                Log.Information("[HOOKS] Started dalamud!");

            return process;
        }

        private static string GetConfigPath(DirectoryInfo configFolder) => Path.Combine(configFolder.FullName, "dalamudConfig.json");
    }
}
