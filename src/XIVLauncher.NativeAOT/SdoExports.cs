using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarshalUTF8Extensions;
using Serilog;
using XIVLauncher.Game;
using XIVLauncher.Login.Channels;
using XIVLauncher.Login.Client;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.NativeAOT.Support;

namespace XIVLauncher.NativeAOT;

/// <summary>
/// 国服导出契约（开发计划附录 A）。返回 JSON 用 MarshalUtf8.StringToHGlobal，Swift 侧 decode 后必须 free；
/// 错误统一 {"Error":"..."}，不用 null。
/// 登录内核来自 AtmoOmen（submodule XIVLauncher-CN/source，cn-de-windows）：
/// StaticLoginChannel / SessionKeyLoginChannel 无头可用（UI 回调全是可选委托，不传则验证码/短信分支抛明确 LoginException）。
/// </summary>
[JsonSerializable(typeof(SdoExports.SdoErrorResult))]
[JsonSerializable(typeof(SdoExports.SdoEndpointResult))]
[JsonSerializable(typeof(SdoExports.SdoLoginResult))]
internal partial class SdoJsonContext : JsonSerializerContext
{
}

public static class SdoExports
{
    public record SdoErrorResult(string Error);

    public record SdoEndpointResult(string Areaid, string LobbyHost, string GmHost, string DbHost, string AreaName);

    /// <summary>
    /// 附录 A 的 LoginResult 契约：含 sndaId/tgt/sessionKey。
    /// SessionID 登录阶段为空（启动游戏前一刻经 TGT 实时获取，见 OAuthLoginResult 注释）。
    /// </summary>
    public record SdoLoginResult(string State, string SndaId, string SessionId, string QuickLoginSecret, string Tgt, string Guid, string InputUserId);

    // ---------- 已实现 ----------

    [UnmanagedCallersOnly(EntryPoint = "trySdoGetEndpoint")]
    public static nint TrySdoGetEndpoint() => Run(() =>
    {
        // 合服后四区同 IP，取第一条有效记录（AtmoOmen ResolveAsync 自带缓存）；Areaid 保留 -AreaID 语义（§5.2）
        var ep = GameServerEndpoint.ResolveAsync().GetAwaiter().GetResult();
        return new SdoEndpointResult(ep.AreaID, ep.LobbyHost, ep.GMServerHost, ep.SaveDataBankHost, ep.AreaName);
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoLogin")]
    public static nint TrySdoLogin(nint username, nint password, nint otp, bool repair) => Run(() =>
    {
        // 注：otp（动态码）暂未单独接线——SDO 静态登录的验证码/风控分支由 channel 内部处理，
        // 独立动态码参数待 P1 联调确认其在 AtmoOmen 流程中的位置后再接
        var profile = CnDeviceProfile.Load();
        var request = LoginRequest.Create
        (
            account:              Marshal.PtrToStringUTF8(username) ?? string.Empty,
            secret:               Marshal.PtrToStringUTF8(password) ?? string.Empty,
            quickLoginEnabled:    false,
            deviceProfile:        profile,
            loginCancellationTokenSource: null,
            showQRCode:           null,
            showVerificationCode: null,
            showLoginMessage:     msg => Log.Information("SDO 登录：{Message}", msg),
            promptTextInput:      null,
            promptCaptchaInput:   null
        );

        var result = new StaticLoginChannel(new LoginChannelContext(profile)).LoginAsync(request).GetAwaiter().GetResult();
        return ToSdoLoginResult(result);
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoOneClickLogin")]
    public static nint TrySdoOneClickLogin(nint sessionKey, nint sndaId, bool repair) => Run(() =>
    {
        var profile = CnDeviceProfile.Load();
        var request = LoginRequest.Create
        (
            // quickLogin 只需要 sessionKey；Account 仅用于回显 InputUserID，用 sndaId 占位
            account:              Marshal.PtrToStringUTF8(sndaId) ?? string.Empty,
            secret:               Marshal.PtrToStringUTF8(sessionKey) ?? string.Empty,
            quickLoginEnabled:    true,
            deviceProfile:        profile,
            loginCancellationTokenSource: null,
            showQRCode:           null,
            showVerificationCode: null,
            showLoginMessage:     msg => Log.Information("SDO 一键登录：{Message}", msg),
            promptTextInput:      null,
            promptCaptchaInput:   null
        );

        var result = new SessionKeyLoginChannel(new LoginChannelContext(profile)).LoginAsync(request).GetAwaiter().GetResult();
        return ToSdoLoginResult(result);
    });

    // ---------- 仍为骨架 ----------

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginStart")]
    public static nint TrySdoQrLoginStart() =>
        NotImplemented(nameof(TrySdoQrLoginStart), "扫码登录是有状态流程（Start/Poll/Complete），待 P2 与 SdoQrSheet 一起接");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginPoll")]
    public static nint TrySdoQrLoginPoll() =>
        NotImplemented(nameof(TrySdoQrLoginPoll), "扫码登录是有状态流程（Start/Poll/Complete），待 P2 与 SdoQrSheet 一起接");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginComplete")]
    public static nint TrySdoQrLoginComplete(bool repair) =>
        NotImplemented(nameof(TrySdoQrLoginComplete), "扫码登录是有状态流程（Start/Poll/Complete），待 P2 与 SdoQrSheet 一起接");

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginCancel")]
    public static nint TrySdoQrLoginCancel() =>
        NotImplemented(nameof(TrySdoQrLoginCancel), "扫码登录是有状态流程（Start/Poll/Complete），待 P2 与 SdoQrSheet 一起接");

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

    // ---------- 内部 ----------

    private static SdoLoginResult ToSdoLoginResult(LoginResult result)
    {
        var oauth = result.OAuthLogin;
        return new SdoLoginResult
        (
            State:            result.State.ToString(),
            SndaId:           oauth?.SndaID ?? string.Empty,
            SessionId:        oauth?.SessionID ?? string.Empty,
            QuickLoginSecret: oauth?.QuickLoginSecret ?? string.Empty,
            Tgt:              oauth?.TGT ?? string.Empty,
            Guid:             oauth?.GUID ?? string.Empty,
            InputUserId:      oauth?.InputUserID ?? string.Empty
        );
    }

    /// <summary>
    /// 统一出口：登录失败（LoginException 中文文案）与其他异常都归到 {"Error":...}，绝不让导出抛异常穿透到 Swift。
    /// </summary>
    private static nint Run(Func<object> action)
    {
        try
        {
            return Return(action());
        }
        catch (LoginException ex)
        {
            Log.Warning("SDO export failed: {Message}", ex.Message);
            return Return(new SdoErrorResult(ex.Message));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "SDO export failed unexpectedly");
            return Return(new SdoErrorResult($"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static nint NotImplemented(string export, string note)
    {
        Log.Warning("Sdo export {Export} called but not implemented yet: {Note}", export, note);
        return Return(new SdoErrorResult($"{export} not implemented: {note}"));
    }

    private static nint Return(object result)
    {
        var json = result switch
        {
            SdoErrorResult e    => JsonSerializer.Serialize(e, SdoJsonContext.Default.SdoErrorResult),
            SdoEndpointResult r => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoEndpointResult),
            SdoLoginResult r    => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoLoginResult),
            _                   => throw new InvalidOperationException($"Unknown result type {result.GetType().Name}")
        };
        return MarshalUtf8.StringToHGlobal(json);
    }
}
