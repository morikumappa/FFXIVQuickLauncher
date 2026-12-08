using System;
using System.IO;
using System.Linq;
using Serilog;

namespace XIVLauncher.NativeAOT.Support;

/// <summary>
/// CN 版五步幂等 prefix-setup（开发计划 §11.0.5，v3.8 订正）：
/// 1-2. wineboot -u + wineserver -w（由上游 CompatibilityTools.EnsurePrefix() 完成，调用方先跑）
/// 3.   拷 d3d11.dll + dxgi.dll（DXMT 版，来自 app 包 wine/lib/wine/x86_64-windows/）
/// 4.   拷 d3dcompiler_47.dll（override 强制 d3dcompiler_47=n，缺它着色器编译必挂；旧文件改名 .dll.old 保留回滚）
/// 5.   写完成标记
/// 不写注册表、不加字体/DPI（v3.7 冒烟实测裸 prefix 即可，计划 §11.0.4b）。
/// 注意：d3d11/dxgi 内容即 app 包 builtin（xom 定制 wine 的 DXMT 前端，MD5 同源已验证），
/// 但必须显式落盘到 system32（v3.8 实测删掉即 exit 53——默认 DLL 搜索不覆盖 override 场景）；
/// 上游 ff083aa 的 PrefixMigrator.updateGraphicsDLLs() 每次启动也用同一源刷新，两者自洽。
/// </summary>
public static class CnPrefixSetup
{
    private const string MarkerFileName = ".xivonmac-cn-prefix-ok";
    private const string D3dCompilerName = "d3dcompiler_47.dll";

    private static readonly string[] D3dDllNames = { "d3d11.dll", "dxgi.dll" };

    /// <summary>
    /// 步骤 3-5。调用方必须先跑过 CompatibilityTools.EnsurePrefix()（步骤 1-2）。
    /// 完成标记存在且三件 DLL 完好 → 直接跳过；任一 DLL 缺失（用户手删、修复场景）→ 自动重装。
    /// </summary>
    public static void InstallGraphicsDlls(string wineBinPath, DirectoryInfo prefix)
    {
        var system32 = Path.Combine(prefix.FullName, "drive_c", "windows", "system32");
        // app 包内相对定位：<bundle>/Contents/Resources/wine/bin → ../lib/wine/x86_64-windows 与 ../../d3dcompiler
        var wineDllSourceDir = Path.GetFullPath(Path.Combine(wineBinPath, "..", "lib", "wine", "x86_64-windows"));
        var d3dCompilerSource = Path.GetFullPath(Path.Combine(wineBinPath, "..", "..", "d3dcompiler", D3dCompilerName));
        var markerPath = Path.Combine(prefix.FullName, MarkerFileName);

        if (File.Exists(markerPath) && DllsPresent(system32))
        {
            Log.Verbose("CN prefix-setup: marker present and graphics DLLs intact, skipping");
            return;
        }

        Log.Information("CN prefix-setup: (re)installing graphics DLLs into {System32}", system32);

        if (!Directory.Exists(wineDllSourceDir))
            throw new DirectoryNotFoundException($"DXMT DLL 源目录不存在: {wineDllSourceDir}（wine 包不完整或路径错误）");
        if (!File.Exists(d3dCompilerSource))
            throw new FileNotFoundException($"d3dcompiler_47.dll 源文件不存在: {d3dCompilerSource}");

        Directory.CreateDirectory(system32);

        foreach (var dll in D3dDllNames)
        {
            File.Copy(Path.Combine(wineDllSourceDir, dll), Path.Combine(system32, dll), overwrite: true);
            Log.Information("CN prefix-setup: installed {Dll}", dll);
        }

        InstallWithBackup(d3dCompilerSource, Path.Combine(system32, D3dCompilerName));

        File.WriteAllText(markerPath, $"ok {DateTime.UtcNow:O}\n");
        Log.Information("CN prefix-setup: marker written, prefix ready");
    }

    private static bool DllsPresent(string system32) =>
        D3dDllNames.Concat(new[] { D3dCompilerName }).All(d => File.Exists(Path.Combine(system32, d)));

    /// <summary>
    /// GraphicsInstaller 语义（计划 §11.0.5）：旧文件改名 .dll.old 保留回滚，再放新文件。
    /// </summary>
    private static void InstallWithBackup(string source, string target)
    {
        if (File.Exists(target))
        {
            var backup = target + ".old";
            File.Copy(target, backup, overwrite: true);
            File.Delete(target);
        }

        File.Copy(source, target, overwrite: false);
        Log.Information("CN prefix-setup: installed {Name}", Path.GetFileName(target));
    }
}
