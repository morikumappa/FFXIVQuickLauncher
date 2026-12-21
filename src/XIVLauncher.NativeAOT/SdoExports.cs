using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarshalUTF8Extensions;
using Serilog;
using XIVLauncher.Common;
using XIVLauncher.Common.Dalamud;
using XIVLauncher.Common.Unix;
using XIVLauncher.Accounts.DeviceProfiles;
using XIVLauncher.Core;
using XIVLauncher.Game;
using XIVLauncher.Login.Channels;
using XIVLauncher.Login.Client;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.Login.Models;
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
[JsonSerializable(typeof(SdoExports.SdoQrStartResult))]
[JsonSerializable(typeof(SdoExports.SdoPushStartResult))]
[JsonSerializable(typeof(SdoExports.SdoPollResult))]
[JsonSerializable(typeof(SdoExports.SdoCancelResult))]
[JsonSerializable(typeof(SdoExports.SdoStartGameResult))]
[JsonSerializable(typeof(SdoIntegrityResult))]
[JsonSerializable(typeof(SdoIntegrityProblem[]))]
[JsonSerializable(typeof(SdoRepairResult))]
[JsonSerializable(typeof(SdoRepairFileResult[]))]
[JsonSerializable(typeof(SdoRepairProgress))]
[JsonSerializable(typeof(SdoVerifySlot))]
[JsonSerializable(typeof(SdoV3PlanResult))]
[JsonSerializable(typeof(SdoV3PackageInfo[]))]
[JsonSerializable(typeof(SdoV3UpdateResult))]
[JsonSerializable(typeof(SdoV3UpdateProgress))]
[JsonSerializable(typeof(SdoExports.SdoDalamudStatusResult))]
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

    /// <summary>扫码登录 Start 返回：二维码 PNG 的 base64 + 后续 Poll/Cancel 用的会话句柄</summary>
    public record SdoQrStartResult(string QrPngBase64, int Handle);

    /// <summary>推送确认 Start 返回：序列号（手机上显示的确认码）+ 会话句柄</summary>
    public record SdoPushStartResult(string SerialNum, int Handle);

    /// <summary>Poll 统一返回：State = waiting（继续轮询）/ expired（二维码或推送超时，需重新 Start）/ ok（其余字段为登录结果）</summary>
    public record SdoPollResult(string State, string SndaId, string SessionId, string QuickLoginSecret, string Tgt, string Guid, string InputUserId);

    public record SdoCancelResult(bool Ok);

    /// <summary>启动游戏返回：wine 侧进程 PID（0 = 未知，如游戏窗口等待已越过）</summary>
    public record SdoStartGameResult(int Pid);

    /// <summary>卫月状态（P3 §7.3-4 UI 五项之三）：当前版本/目标版本/兼容性</summary>
    public record SdoDalamudStatusResult(string State, string CurrentVersion, string TargetVersion, string SupportedGameVer, string GameVer, bool Compatible);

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
        // 复查第4轮 L4：Swift 侧从不传非 nil 的 otp（动态密码走密码框，形参保留占位、ABI 不动）。
        // SDO 静态登录的验证码/风控分支由 channel 内部处理；真接独立动态码时在
        // StaticLoginChannel 的 showVerificationCode 回调接线，不要走这个形参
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

    // ---------- 扫码 / 推送（有状态，Start/Poll/Cancel 三段式，会话在托管侧持句柄） ----------

    /// <summary>
    /// 跨 ABI 会话：轮询细节（QRCodeLoginChannel.WaitForScanAsync / SlideLoginChannel.WaitForSlideAsync 是私有方法）
    /// 在这里按 channel 语义重写为非阻塞单次查询，Swift 侧定时调 Poll。会话短生命周期，句柄即字典键。
    /// </summary>
    private sealed class SdoInteractiveSession
    {
        public required LoginChannelContext   Context;
        public required DeviceProfileSnapshot Profile;
        public required string                Guid;
        public required CancellationTokenSource Expiration;
        public string CodeKey        = string.Empty; // QR
        public string PushSessionKey = string.Empty; // 推送
        public string Account        = string.Empty; // 推送登录的账号（Start 入参回带）
    }

    private static readonly ConcurrentDictionary<int, SdoInteractiveSession> InteractiveSessions = new();
    private static int interactiveSessionId;

    private const int QR_CODE_EXPIRATION_TIME = 300 * 1000;
    private const int SLIDE_EXPIRATION_TIME   = 30 * 1000;
    private const int AUTO_LOGIN_KEEP_DAYS    = 30;

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginStart")]
    public static nint TrySdoQrLoginStart() => Run(() =>
    {
        var profile = CnDeviceProfile.Load();
        var context = new LoginChannelContext(profile);
        var guid    = context.GetGUIDAsync().GetAwaiter().GetResult();
        var qr      = context.GetQRCodeAsync(QR_CODE_EXPIRATION_TIME).GetAwaiter().GetResult();

        var session = new SdoInteractiveSession
        {
            Context = context, Profile = profile, Guid = guid,
            CodeKey = qr.CodeKey, Expiration = qr.CTS
        };
        var handle = Interlocked.Increment(ref interactiveSessionId);
        InteractiveSessions[handle] = session;
        Log.Information("SDO QR start: handle={Handle}", handle);
        return new SdoQrStartResult(Convert.ToBase64String(qr.QRCode), handle);
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginPoll")]
    public static nint TrySdoQrLoginPoll(nint handle) => Run(() =>
    {
        var session = GetSession(handle);
        if (session.Expiration.IsCancellationRequested)
        {
            RemoveSession((int)handle);
            return new SdoPollResult("expired", "", "", "", "", "", "");
        }

        var result = session.Context.GetJSONAsync
        (
            "codeKeyLogin.json",
            [$"codeKey={session.CodeKey}", $"guid={session.Guid}", "autoLoginFlag=1", $"autoLoginKeepTime={AUTO_LOGIN_KEEP_DAYS}", "maxsize=97"]
        ).GetAwaiter().GetResult();

        if (result.ReturnCode == 0 && result.Data.NextAction == 0)
        {
            if (!TryBuildInteractiveLogin(session, result, LoginType.QRCode, null, out var poll))
            {
                RemoveSession((int)handle);
                throw new LoginException(result.ReturnCode, NoSessionMessage(result));
            }

            RemoveSession((int)handle);
            return poll;
        }

        if (result.ReturnCode == (int)LoginExceptionCode.QrCodeVerifyFailed)
            return new SdoPollResult("waiting", "", "", "", "", "", "");

        RemoveSession((int)handle);
        if (result.Data.FailReason == "二维码不存在或已过期，请重试")
            return new SdoPollResult("expired", "", "", "", "", "", "");

        // 错误走统一 {"Error":...} 出口（Run 捕获 LoginException），Swift 侧已映射中文
        throw new LoginException(result.ReturnCode, result.Data.FailReason);
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoQrLoginCancel")]
    public static nint TrySdoQrLoginCancel(nint handle) => Run(() => CancelSession(handle));

    [UnmanagedCallersOnly(EntryPoint = "trySdoPushLoginStart")]
    public static nint TrySdoPushLoginStart(nint account) => Run(() =>
    {
        var accountName = Marshal.PtrToStringUTF8(account) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(accountName))
            return new SdoErrorResult("推送登录需要先填写盛趣通行证账号");

        var profile = CnDeviceProfile.Load();
        var context = new LoginChannelContext(profile);
        var guid    = context.GetGUIDAsync().GetAwaiter().GetResult();
        // 先取消上一笔未完成的推送（SlideLoginChannel 同款前置），避免同账号多笔推送互锁
        context.CancelPushMessageLoginAsync(string.Empty, guid).GetAwaiter().GetResult();
        var push = context.SendPushMessageAsync(accountName, SLIDE_EXPIRATION_TIME).GetAwaiter().GetResult();

        var session = new SdoInteractiveSession
        {
            Context = context, Profile = profile, Guid = guid,
            PushSessionKey = push.PushMSGSessionKey, Expiration = push.SlideExpiration,
            Account = accountName
        };
        var handle = Interlocked.Increment(ref interactiveSessionId);
        InteractiveSessions[handle] = session;
        Log.Information("SDO push start: handle={Handle} serial={Serial}", handle, push.PushMSGSerialNum);
        return new SdoPushStartResult(push.PushMSGSerialNum, handle);
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoPushLoginPoll")]
    public static nint TrySdoPushLoginPoll(nint handle) => Run(() =>
    {
        var session = GetSession(handle);
        if (session.Expiration.IsCancellationRequested)
        {
            RemoveSession((int)handle);
            return new SdoPollResult("expired", "", "", "", "", "", "");
        }

        var result = session.Context.GetJSONAsync
        (
            "pushMessageLogin.json",
            [$"pushMsgSessionKey={session.PushSessionKey}", $"guid={session.Guid}"]
        ).GetAwaiter().GetResult();

        switch (result.ReturnCode)
        {
            case 0:
            {
                // ReturnCode==0 只代表这次查询请求成功，不等于登录完成；缺 TGT/SndaID 时
                // BuildOkLoginResult 会产出「形状合法但字段全空」的会话，Swift 侧会当登录成功写进钥匙串
                if (!TryBuildInteractiveLogin(session, result, LoginType.Slide, session.Account, out var poll))
                {
                    RemoveSession((int)handle);
                    throw new LoginException(result.ReturnCode, NoSessionMessage(result));
                }

                RemoveSession((int)handle);
                return poll;
            }
            case -10516808: // 手机端尚未确认（SlideLoginChannel 同款等待码）
                return new SdoPollResult("waiting", "", "", "", "", "", "");
            default:
                RemoveSession((int)handle);
                throw new LoginException(result.ReturnCode, result.Data.FailReason);
        }
    });

    [UnmanagedCallersOnly(EntryPoint = "trySdoPushLoginCancel")]
    public static nint TrySdoPushLoginCancel(nint handle) => Run(() => CancelSession(handle));

    // ---------- 启动游戏（P4：TGT 实时换 SID → 端点解析 → 明文参数 → wine 启动） ----------

    /// <summary>
    /// P4 启动链（§8/§5.2）：登录会话（sndaId/tgt/guid）→ GetSessionIDAsync 实时换一次性
    /// session ticket → GameServerEndpoint 取第一条记录 → GameLauncher 拼明文参数
    /// （-AppID/Dev.*/Dev.TestSID/XL.SndaId，-AreaID 经 additionalArguments 注入保留）
    /// → wine 启动 game/ffxiv_dx11.exe。
    /// 参数走明文（§11.0.1：launcher.ini 的 IsEncryptArgs=true 但游戏命令行实为明文）。
    /// P3 卫月（§7）：设置里的注入开关经 loadConfig 传入（DalamudLoadMethod，关闭时为 ACLonly）——
    /// 开启时改走 DalamudLauncher.Run（Dalamud.Injector.exe 以 EntryPoint 模式在 prefix 内拉起游戏，
    /// 现役 Core 1.63 同款链路，§11.0.1 实录），注入前 HoldForUpdate 确保卫月就绪且版本匹配。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "trySdoStartGame")]
    public static nint TrySdoStartGame(nint loginResultJson) => Run(() =>
    {
        var json = Marshal.PtrToStringUTF8(loginResultJson) ?? string.Empty;
        var login = string.IsNullOrEmpty(json)
            ? null
            : JsonSerializer.Deserialize(json, SdoJsonContext.Default.SdoLoginResult);
        if (login == null || string.IsNullOrEmpty(login.Tgt) || string.IsNullOrEmpty(login.Guid))
            return new SdoErrorResult("缺少 tgt/guid 会话，请先完成登录");

        var gamePath = Program.Config?.GamePath;
        if (gamePath == null || !gamePath.Exists)
            return new SdoErrorResult("未设置国服游戏目录，请先在设置中选择游戏安装路径");

        // TGT 实时换 ticket（单次有效，不复用缓存——AtmoOmen EnsureFreshSessionIDAsync 同款语义）
        var profile = CnDeviceProfile.Load();
        var context = new LoginChannelContext(profile);
        var sessionId = context.GetSessionIDAsync(login.Tgt, login.Guid).GetAwaiter().GetResult();
        Log.Information("SDO start: session ticket len={Len}", sessionId.Length);

        var endpoint = GameServerEndpoint.ResolveAsync().GetAwaiter().GetResult();

        var loadMethod = Program.Config!.DalamudLoadMethod.GetValueOrDefault(DalamudLoadMethod.ACLonly);
        var useDalamud = loadMethod != DalamudLoadMethod.ACLonly;

        var launcher = new GameLauncher();
        var process = launcher.LaunchGame
        (
            request =>
            {
                if (!useDalamud)
                {
                    return Program.CompatibilityTools!.RunInPrefix
                    (
                        $"\"{request.EXEPath}\" {request.Arguments}",
                        request.WorkingDirectory,
                        request.Environment,
                        writeLog: true
                    );
                }

                // P3 卫月注入（§7.3-1/2）：注入器自己以 wine 拉起 ffxiv_dx11.exe；
                // DXMT 等 wine 环境变量经进程环境继承，DALAMUD_RUNTIME/DOTNET_ROOT 由 UnixDalamudRunner 注入
                var dalamudLauncher = BuildDalamudLauncher();

                // §7.2：版本不匹配给明确提示，绝不静默启动
                var installState = dalamudLauncher.HoldForUpdate(gamePath);
                if (installState == DalamudLauncher.DalamudInstallState.OutOfDate)
                {
                    var gameVer = XIVLauncher.Common.Repository.Ffxiv.GetVer(gamePath);
                    var targetVer = Program.DalamudUpdater?.ResolvedBranch?.SupportedGameVer ?? "未知";
                    throw new Exception($"卫月支持的客户端版本（{targetVer}）与当前游戏版本（{gameVer}）不一致，暂不注入。请等待 ottercorp 更新卫月后再开启。");
                }

                Log.Information("SDO start: Dalamud injection via {Method}", loadMethod);
                return dalamudLauncher.Run(new FileInfo(request.EXEPath), request.Arguments, request.Environment);
            },
            sessionId,
            login.SndaId,
            endpoint,
            // §5.2：UI 不做大区选择但参数保留 -AreaID（取第一条记录）；regex 按 key=value 捕获
            $"-AreaID={endpoint.AreaID}",
            gamePath,
            encryptArguments: false,
            DPIAwareness.Unaware
        );

        Log.Information("SDO start: game launched, pid={Pid}", process?.ProcessID ?? 0);
        return new SdoStartGameResult(process?.ProcessID ?? 0);
    });

    /// <summary>
    /// 卫月启动器（P3）：与 LaunchServices.StartGameAndAddon 同构。
    /// 语言传 ClientLanguage(4)=ChineseSimplified——国服 sqpack 部分表（Recipe 等）没有 en，
    /// 传 English 会让 RecipeData/FontAtlasFactory/NetworkHandlers 服务初始化失败（2026-12-11 真机实测）。
    /// 注意：injector 必须是 aonyx 2026-12-11 重发的 15.0.4.2 包（md5 47af903e…）——
    /// 12-05 的旧构建（46996be5…）枚举无 ChineseSimplified，数字 4 直接 CommandLineException。
    /// updater 只在目录缺失或完整性不过时重下，旧目录自洽不会自动刷新（删 Hooks/15.0.4.2 即触发重下）。
    /// 卫月 UI 中文另由 EnsureDalamudConfig 的 LanguageOverride:"zh" 控制。
    /// </summary>
    private static DalamudLauncher BuildDalamudLauncher()
    {
        EnsureDalamudConfig();
        return new DalamudLauncher
        (
            new UnixDalamudRunner(Program.CompatibilityTools!, Program.DotnetRuntime),
            Program.DalamudUpdater!,
            Program.Config!.DalamudLoadMethod.GetValueOrDefault(DalamudLoadMethod.DllInject),
            Program.Config.GamePath,
            Program.Storage!.Root,
            Program.Storage.GetFolder("logs"),
            (ClientLanguage)4,
            Program.Config.DalamudLoadDelay,
            fakeLogin: false,
            noPlugin: false,
            noThirdPlugin: false,
            Troubleshooting.GetTroubleshootingJson()
        );
    }

    /// <summary>
    /// 首次注入前确保 dalamudConfig.json 存在且带 LanguageOverride:"zh"（卫月 UI 中文的唯一正确入口）。
    /// 文件已存在则不动——那是 Dalamud 自己管理的文件（插件仓库、FTUE 等状态都在里面），只在缺失时写最小配置。
    /// </summary>
    private static void EnsureDalamudConfig()
    {
        var configPath = Path.Combine(Program.Storage!.Root.FullName, "dalamudConfig.json");
        if (File.Exists(configPath))
            return;

        const string minimalConfig =
            "{\n" +
            "  \"$type\": \"Dalamud.Configuration.Internal.DalamudConfiguration, Dalamud\",\n" +
            "  \"LanguageOverride\": \"zh\"\n" +
            "}";
        File.WriteAllText(configPath, minimalConfig);
        Log.Information("[CN] Wrote minimal dalamudConfig.json with LanguageOverride=zh");
    }

    /// <summary>
    /// 卫月状态（P3 §7.3-4）：当前已装版本（dalamud/Hooks/*/version.json 最新一份）、目标版本（aonyx VersionInfo）、
    /// 兼容性（SupportedGameVer == game/ffxivgame.ver）。供设置页展示，不做插件市场。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tryDalamudStatus")]
    public static nint TryDalamudStatus() => Run(() =>
    {
        var updater = Program.DalamudUpdater;
        var gamePath = Program.Config?.GamePath;
        var gameVer = gamePath is { Exists: true } ? XIVLauncher.Common.Repository.Ffxiv.GetVer(gamePath) : string.Empty;

        var target = updater?.ResolvedBranch;
        var supportedGameVer = target?.SupportedGameVer ?? string.Empty;
        var compatible = !string.IsNullOrEmpty(supportedGameVer)
                         && !string.IsNullOrEmpty(gameVer)
                         && supportedGameVer == gameVer;

        return new SdoDalamudStatusResult
        (
            State:            updater?.State.ToString() ?? "Unknown",
            CurrentVersion:   GetInstalledDalamudVersion(),
            TargetVersion:    target?.AssemblyVersion ?? string.Empty,
            SupportedGameVer: supportedGameVer,
            GameVer:          gameVer,
            Compatible:       compatible
        );
    });

    /// <summary>已安装卫月版本：dalamud/Hooks/&lt;版本&gt;/version.json 里最新写入的一份</summary>
    private static string GetInstalledDalamudVersion()
    {
        try
        {
            var hooks = new DirectoryInfo(Path.Combine(Program.Storage!.GetFolder("dalamud").FullName, "Hooks"));
            if (!hooks.Exists)
                return string.Empty;

            FileInfo? newest = null;
            var newestTime = DateTime.MinValue;
            foreach (var dir in hooks.GetDirectories())
            {
                var versionJson = new FileInfo(Path.Combine(dir.FullName, "version.json"));
                if (versionJson.Exists && versionJson.LastWriteTimeUtc > newestTime)
                {
                    newestTime = versionJson.LastWriteTimeUtc;
                    newest = versionJson;
                }
            }

            return newest == null ? string.Empty : (DalamudVersionInfo.Load(newest).AssemblyVersion ?? string.Empty);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[CN] Could not read installed Dalamud version");
            return string.Empty;
        }
    }

    // ---------- 内部 ----------

    private static SdoInteractiveSession GetSession(nint handle)
    {
        if (!InteractiveSessions.TryGetValue((int)handle, out var session))
            throw new LoginException(0, "会话不存在或已结束，请重新发起登录");
        return session;
    }

    private static void RemoveSession(int handle)
    {
        if (InteractiveSessions.TryRemove(handle, out var session))
            session.Expiration.Dispose();
    }

    private static SdoCancelResult CancelSession(nint handle)
    {
        if (InteractiveSessions.TryRemove((int)handle, out var session))
            session.Expiration.Cancel();
        return new SdoCancelResult(true);
    }

    private static SdoPollResult PollOk(SdoLoginResult login) =>
        new("ok", login.SndaId, login.SessionId, login.QuickLoginSecret, login.Tgt, login.Guid, login.InputUserId);

    /// <summary>
    /// 扫码/推送轮询成功分支的统一收口：必须真的拿到 TGT 与 SndaID 才算登录完成。
    /// 两条通道的成功判定原先各写各的（推送只判 ReturnCode==0），缺 TGT 时会把空会话当成功返回。
    /// </summary>
    private static bool TryBuildInteractiveLogin
    (
        SdoInteractiveSession session,
        LoginResponse         result,
        LoginType             loginType,
        string?               accountOverride,
        out SdoPollResult     poll
    )
    {
        poll = null!;

        var sndaId = result.Data.SndaID;
        var tgt    = result.Data.Tgt;
        if (string.IsNullOrEmpty(sndaId) || string.IsNullOrEmpty(tgt))
            return false;

        var account = accountOverride;
        if (string.IsNullOrEmpty(account))
            account = !string.IsNullOrEmpty(result.Data.InputUserID)
                          ? result.Data.InputUserID
                          : session.Context.GetAccountGroupAsync(tgt, sndaId).GetAwaiter().GetResult() ?? sndaId;

        var login = LoginChannelContext.BuildOkLoginResult
        (
            account, sndaId, null, result.Data.QuickLoginSecret,
            loginType, tgt, session.Guid, session.Profile
        );
        poll = PollOk(ToSdoLoginResult(login));
        return true;
    }

    private static string NoSessionMessage(LoginResponse result) =>
        string.IsNullOrEmpty(result.Data.FailReason) ? "登录未返回有效会话，请重试" : result.Data.FailReason;

    /// <summary>
    /// 正式占位而非未实现：mac 上 WeGame 依赖 version.dll 劫持 + NamedPipe，不可行（开发计划 §0）。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "trySdoWeGameLogin")]
    public static nint TrySdoWeGameLogin(nint sid, bool repair) =>
        Return(new SdoErrorResult("unsupported on macOS"));

    /// <summary>P5 修复工具地基（§9.2）：V3 官方清单逐文件校验，deep=false 只比 size，deep=true 全量 MD5</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameIntegrityCheck")]
    public static nint TryGameIntegrityCheck(nint gamePath, bool deep) => Run(() =>
    {
        var path = Marshal.PtrToStringUTF8(gamePath) ?? string.Empty;
        var gamePathDir = new DirectoryInfo(path);
        if (!gamePathDir.Exists)
            return new SdoErrorResult("游戏目录无效，请检查设置中的游戏安装路径");

        var result = SdoV3Services.CheckIntegrityAsync(gamePathDir, deep).GetAwaiter().GetResult();
        return result;
    });

    /// <summary>
    /// V3 按清单修复：校验 → mismatch 文件签名下载 → MD5 校验 → 原子替换。
    /// 阻塞式（耗时 = mismatch 总字节数 / CDN 速度）；进度用 tryGameRepairProgress 轮询。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameRepairFiles")]
    public static nint TryGameRepairFiles(nint gamePath, int concurrentCount) => Run(() =>
    {
        var path = Marshal.PtrToStringUTF8(gamePath) ?? string.Empty;
        var gamePathDir = new DirectoryInfo(path);
        if (!gamePathDir.Exists)
            return new SdoErrorResult("游戏目录无效，请检查设置中的游戏安装路径");

        var result = SdoV3Services.RepairFilesAsync(gamePathDir, Math.Max(1, concurrentCount)).GetAwaiter().GetResult();
        return result;
    });

    /// <summary>修复进度轮询：{"Phase":"verify|download|idle","Done":n,"Total":n,"Slots":[{"File":"…","Done":n,"Total":n},…]}；
    /// Done/Total 为当前阶段总进度，Slots 为各并发槽正在校验/下载的文件及单文件字节进度（两阶段同构）</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameRepairProgress")]
    public static nint TryGameRepairProgress() => Run(() =>
    {
        var phase = SdoV3Services.RepairPhase;
        var done = phase == "verify"
            ? Volatile.Read(ref SdoV3Services.RepairVerifyDoneBytes)
            : Volatile.Read(ref SdoV3Services.RepairDoneBytes);
        var total = phase == "verify"
            ? Volatile.Read(ref SdoV3Services.RepairVerifyTotalBytes)
            : Volatile.Read(ref SdoV3Services.RepairTotalBytes);

        // 复查 P1-4：三个数组在 verify→download 切换时会被整体替换（4 槽 → 8~16 槽），
        // 边读边被换会长度与索引不一致（IndexOutOfRangeException 被吞成错误 JSON，UI 进度闪断）。
        // 先快照引用到局部变量，再按三者最小长度读取——最多显示切相瞬间的旧快照，不会崩
        var slotFiles = SdoV3Services.RepairSlotFiles;
        var slotDone  = SdoV3Services.RepairSlotDone;
        var slotTotal = SdoV3Services.RepairSlotTotal;
        var slotCount = Math.Min(slotFiles.Length, Math.Min(slotDone.Length, slotTotal.Length));
        var slots = new SdoVerifySlot[slotCount];
        for (var i = 0; i < slotCount; i++)
            slots[i] = new SdoVerifySlot(slotFiles[i] ?? "",
                Volatile.Read(ref slotDone[i]),
                Volatile.Read(ref slotTotal[i]));
        return new SdoRepairProgress(phase, done, total, slots);
    });

    /// <summary>取消进行中的修复/全量下载：进行中的连接尽快中断，已替换文件保留（幂等续传）。tryGameRepairFiles 返回 State="cancelled"</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameRepairCancel")]
    public static nint TryGameRepairCancel() => Run(() =>
    {
        SdoV3Services.CancelRepair();
        return new SdoCancelResult(true);
    });

    /// <summary>设置全局下载限速（MB/s，0=不限）：作用于 SdoSignedDownloader 全部连接。
    /// Swift 设置页的「限制下载速度」原先只管 xom 自己的 cURL 下载路径，V3 全量下载不走那条路。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameSetDownloadSpeedLimit")]
    public static nint TryGameSetDownloadSpeedLimit(double mbPerSec) => Run(() =>
    {
        GamePatch.Patching.SdoFileDownload.SdoSignedDownloader.SetSpeedLimit(mbPerSec);
        return new SdoCancelResult(true);
    });

    /// <summary>V3 版本检查（AtmoOmen 架构）：读 ffxivgame.ver → ver2.dat 版本图 → 更新计划或 up-to-date</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameV3CheckUpdate")]
    public static nint TryGameV3CheckUpdate(nint gamePath) => Run(() =>
    {
        var path = Marshal.PtrToStringUTF8(gamePath) ?? string.Empty;
        var gamePathDir = new DirectoryInfo(path);
        if (!gamePathDir.Exists)
            return new SdoErrorResult("游戏目录无效，请检查设置中的游戏安装路径");

        var result = SdoV3Services.CheckV3UpdateAsync(gamePathDir).GetAwaiter().GetResult();
        return result;
    });

    /// <summary>
    /// V3 增量更新执行（AtmoOmen 架构）：版本图计划 → 增量 zip 下载 → vcdiff 应用。
    /// 需要 app 内有 libxivlauncher_xdelta_shim.dylib。阻塞式，进度用 tryGameV3UpdateProgress 轮询。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameV3Update")]
    public static nint TryGameV3Update(nint gamePath) => Run(() =>
    {
        var path = Marshal.PtrToStringUTF8(gamePath) ?? string.Empty;
        var gamePathDir = new DirectoryInfo(path);
        if (!gamePathDir.Exists)
            return new SdoErrorResult("游戏目录无效，请检查设置中的游戏安装路径");

        // 复查 P0-1：patchstore 按游戏目录隔离（完整路径规范化后 SHA256 前 16 位十六进制子目录），
        // 多个安装共存时续跑标记/包缓存互不污染；旧的全局 patchstore 不再读取（自然弃用）
        var normalized = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var storeHash  = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..16];
        var patchStore = Path.Combine(CnPaths.ApplicationSupport, "patchstore", storeHash);

        // 复查 P2-8：旧全局 patchstore（patchstore 下直接放包，不经隔离子目录）已随 P0-1 弃用，
        // 在入口处顺手清理：新布局的隔离子目录名一律是 16 位十六进制，只删除不匹配该形态的
        // 子目录（.done 标记等都在隔离子目录内，不会误删）。本机无旧残留时空跑，开销可忽略
        try
        {
            var patchStoreRoot = Path.Combine(CnPaths.ApplicationSupport, "patchstore");
            if (Directory.Exists(patchStoreRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(patchStoreRoot))
                {
                    var name = Path.GetFileName(dir);
                    if (name.Length == 16 && name.All(char.IsAsciiHexDigit))
                        continue;
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        Log.Information("SDO: 已清理旧全局 patchstore 条目 {Entry}", name);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "SDO: 清理旧 patchstore 条目失败 {Entry}", name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SDO: 扫描旧 patchstore 失败，跳过清理");
        }

        var result = SdoV3Services.RunV3UpdateAsync(gamePathDir, patchStore).GetAwaiter().GetResult();
        return result;
    });

    /// <summary>V3 增量更新进度轮询：{"Phase":…,"File":…,"Progress":n,"Total":n,"Speed":n,"IsByteProgress":bool}
    /// IsByteProgress=true 时 Progress/Total 为字节数（下载阶段）；false 时为包数/差分文件数（应用阶段，Speed 无效）</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameV3UpdateProgress")]
    public static nint TryGameV3UpdateProgress() => Run(() => new SdoV3UpdateProgress(
        SdoV3Services.V3Phase, SdoV3Services.V3File,
        Volatile.Read(ref SdoV3Services.V3Progress), Volatile.Read(ref SdoV3Services.V3Total),
        Volatile.Read(ref SdoV3Services.V3Speed), SdoV3Services.V3IsByteProgress));

    /// <summary>取消进行中的 V3 增量更新（P0-2）：RunV3UpdateAsync 会以 State="cancelled" 返回，
    /// 已完成的包保留在 patchstore（含 .done 标记）以支持续跑。取消粒度：停止派发新任务并中断
    /// 进行中的下载，当前正在合并的文件完成后才停（shim 无取消接口）。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tryGameV3UpdateCancel")]
    public static nint TryGameV3UpdateCancel() => Run(() =>
    {
        SdoV3Services.CancelV3Update();
        return new SdoCancelResult(true);
    });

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

    private static nint Return(object result)
    {
        var json = result switch
        {
            SdoErrorResult e       => JsonSerializer.Serialize(e, SdoJsonContext.Default.SdoErrorResult),
            SdoEndpointResult r    => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoEndpointResult),
            SdoLoginResult r       => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoLoginResult),
            SdoQrStartResult r     => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoQrStartResult),
            SdoPushStartResult r   => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoPushStartResult),
            SdoPollResult r        => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoPollResult),
            SdoCancelResult r      => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoCancelResult),
            SdoStartGameResult r   => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoStartGameResult),
            SdoIntegrityResult r   => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoIntegrityResult),
            SdoRepairResult r      => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoRepairResult),
            SdoRepairProgress r    => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoRepairProgress),
            SdoV3PlanResult r      => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoV3PlanResult),
            SdoV3UpdateResult r    => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoV3UpdateResult),
            SdoV3UpdateProgress r  => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoV3UpdateProgress),
            SdoDalamudStatusResult r => JsonSerializer.Serialize(r, SdoJsonContext.Default.SdoDalamudStatusResult),
            _                      => throw new InvalidOperationException($"Unknown result type {result.GetType().Name}")
        };
        return MarshalUtf8.StringToHGlobal(json);
    }
}
