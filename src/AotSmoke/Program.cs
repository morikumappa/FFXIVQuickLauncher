using XIVLauncher.Login.Models;

// AOT 冒烟：仅触碰类型触发链接器保留 Login 依赖图，验证 publish 全链路
var t = typeof(LoginType);
Console.WriteLine($"AOT smoke OK: {t.FullName}");
