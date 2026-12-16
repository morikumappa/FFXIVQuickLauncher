using System;
using System.IO;

namespace XIVLauncher.NativeAOT.Support;

/// <summary>
/// CN 数据根目录（~/Library/Application Support/XIV on Mac CN）。
/// 与 Swift 侧 Util.applicationSupport 同名同路径；目录名写死，不派生自 bundle id（§5.3.2）。
/// 国际服用的是 "XIV on Mac"，两版 app 装同一台机器时必须分开，否则日志/prefix/插件配置互相污染。
/// </summary>
public static class CnPaths
{
    public static string ApplicationSupport { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "XIV on Mac CN");
}
