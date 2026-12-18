using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LanBridge;

internal sealed record Disk(string Letter, string Label, string Format, long Total, long Free, string Type);
internal sealed record ShareView(string Id, string Name, bool Writable, bool Available);
internal sealed record MachineDetails(string CpuName, int? CpuPercent, ulong TotalRam, ulong FreeRam,
    DateTimeOffset BootTime, int ProcessCount, string Battery, string Temperature, Disk[] Disks, ShareView[] Shares);

internal static class WindowsInfo
{
    private static readonly object cpuGate = new();
    private static (ulong Idle, ulong Total) lastCpu = ReadCpu();
    private static long lastCpuAt = Environment.TickCount64;
    private static int? cpuPercent;
    public static readonly string Version = ReadVersion();
    private static readonly string Processor = Convert.ToString(Registry.GetValue(
        @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null))?.Trim() ?? "不可用";

    private static string ReadVersion()
    {
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        int build = Environment.OSVersion.Version.Build;
        string display = Convert.ToString(Registry.GetValue(key, "DisplayVersion", "")) ?? "";
        return $"Windows {(build >= 22000 ? "11" : "10")} {display} ({build})".Replace("  ", " ");
    }
    public static bool HardwareAdapter(string id)
    {
        using var net = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}");
        if (net is null) return false;
        foreach (string name in net.GetSubKeyNames().Where(k => k.Length == 4))
        {
            using var adapter = net.OpenSubKey(name);
            if (!string.Equals(adapter?.GetValue("NetCfgInstanceId") as string, id, StringComparison.OrdinalIgnoreCase))
                continue;
            return adapter?.GetValue("Characteristics") is int characteristics && (characteristics & 4) != 0;
        }
        return false;
    }
    public static MachineDetails Snapshot(Settings settings)
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        _ = GlobalMemoryStatusEx(ref memory);
        var processes = Process.GetProcesses();
        int count = processes.Length;
        foreach (var process in processes) process.Dispose();
        var power = SystemInformation.PowerStatus;
        float battery = power.BatteryLifePercent;
        string batteryText = power.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery)
            || power.BatteryChargeStatus == BatteryChargeStatus.Unknown || battery is < 0 or > 1
            ? "不可用" : $"{battery:P0}";
        return new(Processor, Cpu(), memory.TotalPhysical, memory.AvailablePhysical,
            DateTimeOffset.Now.AddMilliseconds(-Environment.TickCount64), count, batteryText, "不可用",
            Disks(), settings.Shares.Select(s => new ShareView(s.Id, s.Name, s.Writable, ShareFiles.Available(s))).ToArray());
    }
    public static Disk[] Disks()
    {
        var disks = new List<Disk>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom) || !drive.IsReady)
                    continue;
                string type = drive.DriveType switch
                {
                    DriveType.Removable => "可移动",
                    DriveType.CDRom => "光驱",
                    _ => Media(drive.Name)
                };
                disks.Add(new(drive.Name, drive.VolumeLabel, drive.DriveFormat, drive.TotalSize, drive.AvailableFreeSpace, type));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return disks.ToArray();
    }
    private static string Media(string root)
    {
        using var handle = Open(@"\\.\" + root[..2], 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return "类型不可用";
        byte[] query = new byte[12];
        BitConverter.GetBytes(7).CopyTo(query, 0); // StorageDeviceSeekPenaltyProperty
        byte[] result = new byte[32];
        return DeviceIoControl(handle, 0x2D1400, query, query.Length, result, result.Length, out int bytes, IntPtr.Zero) && bytes >= 9
            ? result[8] == 0 ? "SSD" : "HDD" : "类型不可用";
    }
    public static string? Volume(string rootedPath)
    {
        string? root = Path.GetPathRoot(rootedPath);
        if (root is null) return null;
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(root, name, name.Capacity)
            || !GetVolumeInformation(root, IntPtr.Zero, 0, out uint serial, out _, out _, IntPtr.Zero, 0))
            return null;
        return $"{name}:{serial:X8}";
    }

    public static SafeFileHandle PinPath(string path, bool directory)
    {
        // Deny rename/deletion while checking and using a parent path. Do not follow junctions or links.
        var handle = Open(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(Lang.T("路径不可用或被占用（Windows {0}）。", error));
        }
        if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x400) != 0
            || ((info.Attributes & 0x10) != 0) != directory || (!directory && info.Links != 1))
        {
            handle.Dispose();
            throw new IOException(Lang.T("此操作需要普通文件或文件夹。链接、挂载点和硬链接不可共享。"));
        }
        return handle;
    }

    private static (ulong Idle, ulong Total) ReadCpu() => GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)
        ? (idle, kernel + user) : default;
    private static int? Cpu()
    {
        lock (cpuGate)
        {
            long now = Environment.TickCount64;
            if (now - lastCpuAt < 1000) return cpuPercent;
            var current = ReadCpu();
            if (current.Total > lastCpu.Total && current.Idle >= lastCpu.Idle)
                cpuPercent = (int)Math.Clamp(100 * (1 - (double)(current.Idle - lastCpu.Idle) / (current.Total - lastCpu.Total)), 0, 100);
            lastCpu = current;
            lastCpuAt = now;
            return cpuPercent;
        }
    }

    public static void Lock()
    {
        if (!LockWorkStation()) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle Open(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int written, IntPtr overlapped);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, IntPtr name, int size, out uint serial,
        out uint maxComponent, out uint flags, IntPtr fs, int fsSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool LockWorkStation();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }
}

internal static class Display
{
    public static string Bytes(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        int unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
        return $"{bytes:0.##} {units[unit]}";
    }
}
