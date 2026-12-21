using System.Runtime.InteropServices;
using Serilog;

namespace XIVLauncher.GamePatch;

internal sealed class NativeXdeltaBridge : IDisposable
{
    private const int FLAG_ALLOW_IN_PLACE = 1 << 0;
    private const int FLAG_COMPUTE_MD5    = 1 << 1;
    private const int MD5_SIZE            = 16;

    private readonly nint                 libraryHandle;
    private readonly ApplyPatchDelegate   applyPatch;
    private readonly GetLastErrorDelegate getLastError;
    private readonly ProgressDelegate     progressDelegate;

    private bool isDisposed;

    public NativeXdeltaBridge
    (
        string libraryPath
    )
    {
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException("缺少 V3 差分模块", libraryPath);

        libraryHandle    = NativeLibrary.Load(libraryPath);
        applyPatch       = Marshal.GetDelegateForFunctionPointer<ApplyPatchDelegate>(NativeLibrary.GetExport(libraryHandle,   "xdelta_apply_patch"));
        getLastError     = Marshal.GetDelegateForFunctionPointer<GetLastErrorDelegate>(NativeLibrary.GetExport(libraryHandle, "xdelta_bridge_get_last_error_utf8"));
        progressDelegate = OnProgress;
    }

    public static string ResolveLibraryPath
    (
        string directory
    )
    {
        var candidate = Path.Combine(directory, LIBRARY_FILE_NAME);

        return File.Exists(candidate) ?
                   candidate :
                   Path.Combine(AppContext.BaseDirectory, LIBRARY_FILE_NAME);
    }

    public void Dispose()
    {
        if (isDisposed)
            return;

        isDisposed = true;
        NativeLibrary.Free(libraryHandle);
    }

    public unsafe VCDIFFApplyResult Apply
    (
        string             sourcePath,
        ReadOnlySpan<byte> delta,
        string             targetPath,
        long               expectedSize,
        bool               allowInPlace,
        bool               computeMd5,
        IProgress<double>? progress,
        CancellationToken  cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tempPath  = string.Concat(targetPath, TEMP_EXTENSION);
        var directory = Path.GetDirectoryName(targetPath);
        var flags = (uint)((allowInPlace ?
                                FLAG_ALLOW_IN_PLACE :
                                0) |
                           (computeMd5 ?
                                FLAG_COMPUTE_MD5 :
                                0));
        var digest      = new byte[MD5_SIZE];
        var stats       = new NativeApplyStats();
        var relay       = new ProgressRelay(progress);
        var relayHandle = GCHandle.Alloc(relay);

        int result;

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        if (!allowInPlace && expectedSize > 0)
            EnsureFreeSpace(targetPath, expectedSize);

        try
        {
            fixed (byte* deltaPointer = delta)
            {
                result = applyPatch
                (
                    sourcePath,
                    deltaPointer,
                    (nuint)delta.Length,
                    targetPath,
                    tempPath,
                    expectedSize,
                    flags,
                    Marshal.GetFunctionPointerForDelegate(progressDelegate),
                    GCHandle.ToIntPtr(relayHandle),
                    digest,
                    ref stats
                );
            }
        }
        finally
        {
            relayHandle.Free();
        }

        if (result != 0)
        {
            SafeDelete(tempPath);

            var message = Marshal.PtrToStringUTF8(getLastError()) ?? $"返回码 {result}";
            throw new IOException($"V3 差分合并失败: {message}");
        }

        if (stats.UsedInPlace == 0)
            File.Move(tempPath, targetPath, true);

        var appliedInfo = new FileInfo(targetPath);

        if (expectedSize > 0 && appliedInfo.Length != expectedSize)
            throw new InvalidDataException($"V3 差分产物大小不匹配: 期望 {expectedSize}, 实际 {appliedInfo.Length}, 目标 {targetPath}");

        if (!computeMd5)
            return new VCDIFFApplyResult
            {
                UsedInPlace      = stats.UsedInPlace != 0,
                TotalTargetBytes = (long)stats.TotalTargetBytes,
                SkippedBytes     = (long)stats.SkippedBytes,
                WrittenBytes     = (long)stats.WrittenBytes,
                TotalWindows     = (int)stats.TotalWindows,
                ModifiedWindows  = (int)stats.ModifiedWindows,
                Digest           = []
            };

        return new VCDIFFApplyResult
        {
            UsedInPlace      = stats.UsedInPlace != 0,
            TotalTargetBytes = (long)stats.TotalTargetBytes,
            SkippedBytes     = (long)stats.SkippedBytes,
            WrittenBytes     = (long)stats.WrittenBytes,
            TotalWindows     = (int)stats.TotalWindows,
            ModifiedWindows  = (int)stats.ModifiedWindows,
            Digest           = digest
        };
    }

    public static bool DigestMatches
    (
        byte[] digest,
        string expectedMd5
    )
    {
        if (digest.Length < MD5_SIZE || string.IsNullOrWhiteSpace(expectedMd5))
            return false;

        return string.Equals(Convert.ToHexString(digest.AsSpan(0, MD5_SIZE)), expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    // 复查 P1-3：挂载点查找统一走 UnixVolume（Path.GetPathRoot 在 macOS 只返回 "/"，
    // 会错查系统卷造成外置盘误报空间不足/系统盘预检失效）
    private static void EnsureFreeSpace
    (
        string targetPath,
        long   expectedSize
    )
        => UnixVolume.EnsureFreeSpace(targetPath, expectedSize, FREE_SPACE_RESERVE_BYTES);

    private static void SafeDelete
    (
        string path
    )
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "[VCDIFFClient] 无法删除差分临时文件 {Path}", path);
        }
    }

    private static void OnProgress
    (
        ulong processed,
        ulong total,
        nint  userData
    )
    {
        if (userData == nint.Zero)
            return;

        if (GCHandle.FromIntPtr(userData).Target is ProgressRelay relay)
            relay.Report(processed, total);
    }

    private sealed class ProgressRelay
    (
        IProgress<double>? progress
    )
    {
        private double lastReported = -1;

        public void Report
        (
            ulong processed,
            ulong total
        )
        {
            if (progress == null || total == 0)
                return;

            var fraction = Math.Clamp((double)processed / total, 0, 1);

            if (Math.Abs(fraction - lastReported) < PROGRESS_EPSILON)
                return;

            lastReported = fraction;
            progress.Report(fraction);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeApplyStats
    {
        public uint  UsedInPlace;
        public uint  Reserved;
        public ulong TotalTargetBytes;
        public ulong SkippedBytes;
        public ulong WrittenBytes;
        public uint  TotalWindows;
        public uint  ModifiedWindows;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressDelegate
    (
        ulong processed,
        ulong total,
        nint  userData
    );

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int ApplyPatchDelegate
    (
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sourcePath,
        byte*                                       deltaData,
        nuint                                       deltaSize,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string targetPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string tempPath,
        long                                        expectedSize,
        uint                                        flags,
        nint                                        progressCallback,
        nint                                        userData,
        [Out] byte[]                                digest,
        ref   NativeApplyStats                      stats
    );

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetLastErrorDelegate();

    #region Constants

    // CN mac：库文件名按平台选择（Windows=.dll，macOS=lib*.dylib），其余平台走 dylib 命名
    private static readonly string LIBRARY_FILE_NAME =
        OperatingSystem.IsWindows() ? "xivlauncher_xdelta_shim.dll" : "libxivlauncher_xdelta_shim.dylib";
    private const string TEMP_EXTENSION           = ".tmp";
    private const long   FREE_SPACE_RESERVE_BYTES = 64L * 1024 * 1024;
    private const double PROGRESS_EPSILON         = 0.001;

    #endregion
}

/// <summary>
/// 按挂载点查找卷与磁盘空间预检（复查 P1-3；复查第3轮 P0-1 补 Windows 分支）。
/// macOS 上 Path.GetPathRoot 只返回 "/"，用它建 DriveInfo 会永远查系统卷——外置盘可用
/// 空间充足却误报不足、系统盘预检反而失效；所以 Unix 走 DriveInfo.GetDrives() 最长前缀匹配。
/// Windows 上 GetPathRoot 直接返回盘根（"C:\"），DriveInfo(root) 合法——上一轮的 Unix 逻辑
/// 在 Windows 上匹配不到任何卷且回退 "/" 非法，会让增量更新必然失败。
/// </summary>
internal static class UnixVolume
{
    public static DriveInfo? FindDriveForPath(string path)
    {
        // 按平台分支，不靠盘名长度/斜杠形态猜（复查第3轮硬约束 10）
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root);
        }

        // —— 以下为 Unix（mac）挂载点匹配：保留根卷、排除 Windows 盘符形态、
        //    分隔符边界、最长前缀，无匹配回退根卷 ——
        DriveInfo? best    = null;
        var        bestLen = 0;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                    continue;
                var name = drive.Name;
                if (string.IsNullOrEmpty(name) || (name.Length == 2 && name[1] == ':'))
                    continue;
                var norm = name == "/"
                    ? "/"
                    : name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (norm.Length == 0)
                    continue;
                var boundary = norm == "/" ? "/" : norm + "/";
                if (!path.Equals(norm, StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (norm.Length > bestLen)
                {
                    best    = drive;
                    bestLen = norm.Length;
                }
            }
            catch
            {
                // 热插拔卷枚举可能抛异常，跳过该卷
            }
        }
        return best ?? new DriveInfo("/");
    }

    public static void EnsureFreeSpace(string targetPath, long expectedSize, long reserveBytes)
    {
        var drive = FindDriveForPath(Path.GetFullPath(targetPath));
        if (drive == null)
        {
            // 找不到卷（极端路径形态）：跳过预检并记日志，绝不抛「空间不足」误伤更新——复查第3轮 P0-1
            Log.Warning("[UnixVolume] 找不到 {Path} 所在卷, 跳过磁盘空间预检", targetPath);
            return;
        }

        var available = drive.AvailableFreeSpace;

        if (available < expectedSize + reserveBytes)
            throw new IOException($"磁盘空间不足, 需要 {expectedSize + reserveBytes} 字节, 可用 {available} 字节, 卷 {drive.Name}");
    }
}
