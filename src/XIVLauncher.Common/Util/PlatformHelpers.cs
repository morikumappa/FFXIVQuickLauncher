using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Serilog;
using SharpCompress.Readers;

namespace XIVLauncher.Common.Util;

public static class PlatformHelpers
{
    public static bool IsMac { get; set; } = false;

    public static Platform GetPlatform()
    {
        return IsMac ? Platform.Mac : Platform.Win32;
    }

    /// <summary>
    ///     Generates a temporary file name.
    /// </summary>
    /// <returns>A temporary file name that is almost guaranteed to be unique.</returns>
    public static string GetTempFileName()
    {
        // https://stackoverflow.com/a/50413126
        return Path.Combine(Path.GetTempPath(), "xivlauncher_" + Guid.NewGuid());
    }

    public static void DeleteAndRecreateDirectory(DirectoryInfo dir)
    {
        if (!dir.Exists)
        {
            dir.Create();
        }
        else
        {
            dir.Delete(true);
            dir.Create();
        }
    }

    /// <summary>
    /// CN（ottercorp CN 同款）：解 7z 格式的卫月组件包（SharpCompress 纯托管，BCJ2 支持）。
    /// 上游 ZipFile 只认 zip，对 aonyx 的 latest.….7z 必报 "End of Central Directory record could not be found"。
    /// 用 SevenZipArchive.OpenArchive 静态引用而非 ArchiveFactory.Open（后者按格式反射探测，NativeAOT 裁剪后
    /// MissingMethodException，2026-12-11 真机实测）；本路径只处理 aonyx 的 7z，无需多格式探测。
    /// 注意三点：①版本必须与 XIVLauncher-CN 的 CPM（Directory.Packages.props 锁 0.50.12）一致；
    /// ②0.50.x 的 API 是 OpenArchive(path, ReaderOptions)；③aonyx 包的 LZMA2 字典 >64MB，须放开
    /// DictionarySizeLimits.Lzma2（错误消息明确提示 trusted input 放开）。
    /// </summary>
    public static void Un7za(string path, string output)
    {
        Log.Information("[DUPDATE] Extracting 7z dalamud fastly.");
        SharpCompress.Common.DictionarySizeLimits.Lzma2 = 256 * 1024 * 1024;
        Directory.CreateDirectory(output);

        var root = Path.GetFullPath(output);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;

        using (var archive = SharpCompress.Archives.SevenZip.SevenZipArchive.OpenArchive(path, new SharpCompress.Readers.ReaderOptions()))
        using (var reader = archive.ExtractAllEntries())
        {
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory)
                    continue;

                // 归档条目名不可信：Path.Combine 遇到绝对路径会直接丢掉前半段，条目名以 / 开头或含 ..
                // 都能写到 output 之外（zip-slip），解出来再判断是否仍在 root 内
                var target = Path.GetFullPath(Path.Combine(root, reader.Entry.Key!.Replace('\\', '/')));
                if (!target.StartsWith(root, StringComparison.Ordinal))
                {
                    Log.Warning("[DUPDATE] 跳过越界条目：{Entry}", reader.Entry.Key);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var entryStream = reader.OpenEntryStream();
                using var fileStream = new FileStream(target, FileMode.Create);
                entryStream.CopyTo(fileStream);
            }
        }

        Log.Information("[DUPDATE] Extracting finished.");
    }

    public static void CopyFilesRecursively(DirectoryInfo source, DirectoryInfo target)
    {
        foreach (var dir in source.GetDirectories())
            CopyFilesRecursively(dir, target.CreateSubdirectory(dir.Name));

        foreach (var file in source.GetFiles())
            file.CopyTo(Path.Combine(target.FullName, file.Name));
    }

    public static void OpenBrowser(string url)
    {
        // https://github.com/dotnet/corefx/issues/10361
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            url = url.Replace("&", "^&");
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            Process.Start("xdg-open", url);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Process.Start("open", url);
        }
        else
        {
            throw new NotImplementedException();
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    public static bool IsElevated()
    {
        switch (Environment.OSVersion.Platform)
        {
            case PlatformID.Win32NT:
                return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

            case PlatformID.Unix:
                return geteuid() == 0;

            default:
                return false;
        }
    }

    /// <summary>
    /// Recursively create all directories in the specified path.
    /// </summary>
    /// <param name="dir"></param>
    public static void CreateDirectoryHierarchy(DirectoryInfo dir)
    {
        if (dir.Parent != null)
            CreateDirectoryHierarchy(dir.Parent);

        if (!dir.Exists)
            dir.Create();
    }

    /// <summary>
    /// Check if elevation is required to write to the specified directory.
    /// This is done by attempting to write a temporary file to the directory.
    ///
    /// Creates the directory if it does not exist.
    /// </summary>
    /// <param name="dir">The directory to check.</param>
    /// <returns>Whether elevation is required.</returns>
    public static bool IsElevationRequiredForWrite(DirectoryInfo dir)
    {
        string tempFn;

        do
        {
            tempFn = Path.Combine(dir.FullName, Guid.NewGuid().ToString());
        }
        while (File.Exists(tempFn));

        try
        {
            CreateDirectoryHierarchy(dir);
            File.WriteAllText(tempFn, "");
            File.Delete(tempFn);
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        return false;
    }

    public static void Untar(string path, string output)
    {
        var psi = new ProcessStartInfo("tar")
        {
            Arguments = $"-xf \"{path}\" -C \"{output}\""
        };

        var tarProcess = Process.Start(psi);

        if (tarProcess == null)
            throw new Exception("Could not start tar.");

        tarProcess.WaitForExit();

        if (tarProcess.ExitCode != 0)
            throw new Exception("Could not untar.");
    }

    private static readonly IPEndPoint DefaultLoopbackEndpoint = new(IPAddress.Loopback, port: 0);

    public static int GetAvailablePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        socket.Bind(DefaultLoopbackEndpoint);
        return ((IPEndPoint)socket.LocalEndPoint).Port;
    }

#if WIN32
    /*
     * WINE: The APIs DriveInfo uses are buggy on Wine. Let's just use the kernel32 API instead.
     */

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public static extern bool GetDiskFreeSpaceEx(string lpDirectoryName,
                                                 out ulong lpFreeBytesAvailable,
                                                 out ulong lpTotalNumberOfBytes,
                                                 out ulong lpTotalNumberOfFreeBytes);

    public static long GetDiskFreeSpace(DirectoryInfo info)
    {
        if (info == null)
        {
            throw new ArgumentNullException(nameof(info));
        }

        ulong dummy = 0;

        if (!GetDiskFreeSpaceEx(info.Root.FullName, out ulong freeSpace, out dummy, out dummy))
        {
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }

        return (long)freeSpace;
    }
#else
        public static long GetDiskFreeSpace(DirectoryInfo info)
        {
            if (info == null)
            {
                throw new ArgumentNullException(nameof(info));
            }

            DriveInfo drive = new DriveInfo(info.FullName);

            return drive.AvailableFreeSpace;
        }
#endif
}
