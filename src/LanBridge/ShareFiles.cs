using Microsoft.Win32.SafeHandles;

namespace LanBridge;

internal sealed record FileEntry(string Name, bool Directory, long Size, DateTimeOffset Modified, bool Link);
internal sealed record FilePage(FileEntry[] Entries, bool More, int Next);

internal static class ShareFiles
{
    internal const string TemporaryPrefix = ".lanbridge-";
    private static readonly string DataPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanBridge");
    private static bool InPath(string candidate, string root) => candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        candidate.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    public static bool IsLocal(string? path) => path is { Length: >= 3 and <= 4096 } && char.IsAsciiLetter(path[0])
        && path[1] == ':' && path[2] == '\\' && path.AsSpan(2).IndexOfAny(':', '\0', '/') < 0;
    public static string Part(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ')
            || name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase)
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Reserved.Contains(name.Split('.')[0].TrimEnd()))
            throw new IOException(Lang.T("文件名或路径无效。"));
        return name;
    }
    public static Share Add(string directory, string name, bool writable)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!IsLocal(path)) throw new IOException(Lang.T("请选择带盘符的本地文件夹。"));
        string? volume = WindowsInfo.Volume(path);
        if (volume is null) throw new IOException(Lang.T("无法识别此路径所在的本地卷。"));
        var share = new Share(Guid.NewGuid().ToString("D"), name, path, writable, volume);
        using var check = Resolve(share, "", false, true);
        return share;
    }
    public static bool Available(Share share)
    {
        try { using var check = Resolve(share, "", false, true); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
    public static FilePage List(Share share, string relative, int offset)
    {
        if (offset < 0 || offset > 10_000_000) throw new IOException(Lang.T("分页位置无效。"));
        using var path = Resolve(share, relative, false, true);
        var files = new List<FileEntry>(201);
        int index = 0;
        foreach (var item in new DirectoryInfo(path.Full).EnumerateFileSystemInfos())
        {
            if (item.Name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase) || InPath(item.FullName, DataPath)) continue;
            if (index++ < offset) continue;
            try
            {
                bool link = item.Attributes.HasFlag(FileAttributes.ReparsePoint);
                bool directory = item.Attributes.HasFlag(FileAttributes.Directory);
                long size = !link && item is FileInfo file ? file.Length : 0;
                files.Add(new(item.Name, directory, size, item.LastWriteTimeUtc, link));
                if (files.Count == 201) return new(files.Take(200).ToArray(), true, index - 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new(files.ToArray(), false, index);
    }

    public static PathLease Resolve(Share share, string relative, bool forWrite, bool directory,
        bool allowNew = false, bool pinLast = true)
    {
        if (forWrite && !share.Writable) throw new UnauthorizedAccessException(Lang.T("该共享为只读。"));
        if (relative.Length > 4096) throw new IOException(Lang.T("路径过长。"));
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(share.Path));
        if (!IsLocal(fullRoot) || !string.Equals(WindowsInfo.Volume(fullRoot), share.Volume, StringComparison.OrdinalIgnoreCase))
            throw new IOException(Lang.T("共享路径不可用。卷已更换时请在副机重新绑定。"));
        string root = Path.GetPathRoot(fullRoot)!;
        string[] rootParts = fullRoot[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string[] parts = relative.Length == 0 ? [] : relative.Split('/');
        var lease = new PathLease(root);
        try
        {
            lease.Handles.Add(WindowsInfo.PinPath(root, true));
            if (!string.Equals(WindowsInfo.Volume(fullRoot), share.Volume, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Lang.T("共享卷已更换。"));
            foreach (string part in rootParts)
            {
                lease.Full = Path.Combine(lease.Full, Part(part));
                lease.Handles.Add(WindowsInfo.PinPath(lease.Full, true));
            }
            if (parts.Length == 0 && (!directory || allowNew)) throw new IOException(Lang.T("请选择共享内的项目。"));
            for (int i = 0; i < parts.Length; i++)
            {
                lease.Full = Path.Combine(lease.Full, Part(parts[i]));
                if (InPath(lease.Full, DataPath)) throw new UnauthorizedAccessException(Lang.T("程序数据目录无法远程访问。"));
                bool last = i == parts.Length - 1;
                if (last && allowNew) break;
                var handle = WindowsInfo.PinPath(lease.Full, !last || directory);
                if (last && !pinLast) handle.Dispose();
                else lease.Handles.Add(handle);
            }
            if (InPath(lease.Full, DataPath) || (forWrite && directory && InPath(DataPath, lease.Full)))
                throw new UnauthorizedAccessException(Lang.T("程序数据目录无法远程修改。"));
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
    internal sealed class PathLease(string path) : IDisposable
    {
        internal string Full { get; set; } = path;
        internal List<SafeFileHandle> Handles { get; } = [];
        public void Dispose()
        {
            for (int i = Handles.Count - 1; i >= 0; i--) Handles[i].Dispose();
        }
    }
}
