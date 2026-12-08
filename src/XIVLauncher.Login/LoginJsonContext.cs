using System.Text.Json.Serialization;
using XIVLauncher.Login.Client;

namespace XIVLauncher.Login;

/// <summary>
/// CN fork (macOS NativeAOT)：反射式 JsonSerializer 被禁用（开发计划附录 A 的旧版教训），
/// 登录链的 STJ 全部走 source-gen；新增反射式调用点前先在这里注册类型。
/// </summary>
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(PicCodeRequest))]
internal partial class LoginJsonContext : JsonSerializerContext
{
}

/// <summary>checkCodeLogin.json 的请求体（原为匿名对象，匿名类型无法进 source-gen）。</summary>
public sealed record PicCodeRequest(string picCode);
