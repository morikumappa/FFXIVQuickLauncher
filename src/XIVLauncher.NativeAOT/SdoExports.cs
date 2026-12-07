using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarshalUTF8Extensions;
using Serilog;

namespace XIVLauncher.NativeAOT;

/// <summary>
/// 国服导出契约（开发计划附录 A）。返回 JSON 用 MarshalUtf8.StringToHGlobal，Swift 侧 decode 后必须 free；
/// 错误统一 {"Error":"..."}，不用 null。
/// 本文件为骨架：登录/补丁实现自 AtmoOmen Login 移植后逐个落地（P1/P5）。
/// </summary>
[JsonSerializable(typeof(SdoExports.SdoErrorResult))]
[JsonSerializable(typeof(SdoExports.SdoEndpointResult))]
internal partial class SdoJsonContext : JsonSerializerContext
{
}

public static class SdoExports
{
    public record SdoErrorResult(string Error);

    public record SdoEndpointResult(string Areaid, string LobbyHost, string GmHost, string DbHost, string AreaName);

    [UnmanagedCallersOnly(EntryPoint = "trySdoGetEndpoint")]
    public static nint TrySdoGetEndpoint() =>
        NotImplemented(nameof(TrySdoGetEndpoint), "登录内核移植中（P1：AtmoOmen GameServerEndpoint.ResolveAsync）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoLogin")]
    public static nint TrySdoLogin(nint username, nint password, nint otp, bool repair) =>
        NotImplemented(nameof(TrySdoLogin), "登录内核移植中（P1：静态密码 + OTP）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoOneClickLogin")]
    public static nint TrySdoOneClickLogin(nint sessionKey, nint sndaId, bool repair) =>
        NotImplemented(nameof(TrySdoOneClickLogin), "登录内核移植中（P1：session 复用）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginStart")]
    public static nint TrySdoQrLoginStart() =>
        NotImplemented(nameof(TrySdoQrLoginStart), "扫码登录移植中（P1）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginPoll")]
    public static nint TrySdoQrLoginPoll() =>
        NotImplemented(nameof(TrySdoQrLoginPoll), "扫码登录移植中（P1）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginComplete")]
    public static nint TrySdoQrLoginComplete(bool repair) =>
        NotImplemented(nameof(TrySdoQrLoginComplete), "扫码登录移植中（P1）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginCancel")]
    public static nint TrySdoQrLoginCancel() =>
        NotImplemented(nameof(TrySdoQrLoginCancel), "扫码登录移植中（P1）");

    /// <summary>
    /// 正式占位而非未实现：mac 上 WeGame 依赖 version.dll 劫持 + NamedPipe，不可行（开发计划 §0）。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "trySdoWeGameLogin")]
    public static nint TrySdoWeGameLogin(nint sid, bool repair) =>
        Return(new SdoErrorResult("unsupported on macOS"));

    [UnmanagedCallersOnly(EntryPoint = "trySdoDiagnoseLaunch")]
    public static nint TrySdoDiagnoseLaunch() =>
        NotImplemented(nameof(TrySdoDiagnoseLaunch), "诊断拆分中（旧 SdoLaunchDiagnostics → C#）");

    [UnmanagedCallersOnly(EntryPoint = "trySdoRepairLaunch")]
    public static nint TrySdoRepairLaunch() =>
        NotImplemented(nameof(TrySdoRepairLaunch), "修复流程待 P5");

    [UnmanagedCallersOnly(EntryPoint = "tryGameCheckUpdate")]
    public static nint TryGameCheckUpdate(nint gamePath) =>
        NotImplemented(nameof(TryGameCheckUpdate), "版本检查走国服 POST {AreaPatch}/http/win32/shanda_release_chs_game/{ver}（P5，§9.1）");

    [UnmanagedCallersOnly(EntryPoint = "tryGameApplyPatch")]
    public static nint TryGameApplyPatch(nint gamePath) =>
        NotImplemented(nameof(TryGameApplyPatch), "ZiPatch 四补丁移植中（P5，§9.1）");

    private static nint NotImplemented(string export, string note)
    {
        Log.Warning("Sdo export {Export} called but not implemented yet: {Note}", export, note);
        return Return(new SdoErrorResult($"{export} not implemented: {note}"));
    }

    private static nint Return(SdoErrorResult result) =>
        MarshalUtf8.StringToHGlobal(JsonSerializer.Serialize(result, SdoJsonContext.Default.SdoErrorResult));
}
