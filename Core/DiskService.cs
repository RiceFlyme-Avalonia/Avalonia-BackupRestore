using System.Management;
using System.Text.RegularExpressions;

namespace BackupRestore.Core;

/// <summary>
/// 磁盘/分区枚举：经原生 WMI 客户端（Win32_DiskDrive / Win32_DiskPartition /
/// Win32_LogicalDiskToPartition / Win32_LogicalDisk / Win32_OperatingSystem）采集，
/// 字段口径复刻 AU3 <c>_WMIPARTITIONS / _PARTFILLDISK</c>。
/// PE 无 PowerShell 时不再拉起 powershell.exe；WMI 服务不可用时降级返回空列表。
/// </summary>
public static class DiskService
{
    /// <summary>枚举本机分区与磁盘。WMI 不可用时返回空列表，界面降级提示。</summary>
    public static (List<DiskVolume> Volumes, List<DiskInfo> Disks) Enumerate()
    {
        var vols = new List<DiskVolume>();
        var disks = new List<DiskInfo>();

        try
        {
            // 系统盘盘符首字母（大写）
            string sysDrive = "";
            using (var osSearch = new ManagementObjectSearcher("SELECT SystemDrive FROM Win32_OperatingSystem"))
            {
                foreach (ManagementObject os in osSearch.Get())
                {
                    var sd = os["SystemDrive"]?.ToString() ?? "";
                    if (sd.Length > 0) sysDrive = sd[..1].ToUpperInvariant();
                    break;
                }
            }

            // 分区 → 盘符映射：键 "磁盘#分区0"（0 起始）→ 盘符字母
            var map = new Dictionary<string, string>();
            using (var relSearch = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
            {
                foreach (ManagementObject rel in relSearch.Get())
                {
                    var ant = rel["Antecedent"]?.ToString() ?? "";
                    var dep = rel["Dependent"]?.ToString() ?? "";
                    var ma = Regex.Match(ant, @"Disk #(\d+), Partition #(\d+)");
                    var md = Regex.Match(dep, @"DeviceID=""([A-Z]):""");
                    if (ma.Success && md.Success)
                        map[$"{ma.Groups[1].Value}#{ma.Groups[2].Value}"] = md.Groups[1].Value;
                }
            }

            // 盘符 → 文件系统
            var fs = new Dictionary<string, string>();
            using (var ldSearch = new ManagementObjectSearcher("SELECT DeviceID, FileSystem FROM Win32_LogicalDisk"))
            {
                foreach (ManagementObject ld in ldSearch.Get())
                {
                    var dev = ld["DeviceID"]?.ToString() ?? "";
                    var m = Regex.Match(dev, @"^([A-Z]):");
                    if (m.Success) fs[m.Groups[1].Value] = ld["FileSystem"]?.ToString() ?? "";
                }
            }

            // 分区（0 起始分区号 → 1 起始展示号）
            using (var partSearch = new ManagementObjectSearcher("SELECT DeviceID, Type, Size, BootPartition FROM Win32_DiskPartition"))
            {
                foreach (ManagementObject p in partSearch.Get())
                {
                    var dev = p["DeviceID"]?.ToString() ?? "";
                    var m = Regex.Match(dev, @"Disk #(\d+), Partition #(\d+)");
                    if (!m.Success) continue;

                    string disk = m.Groups[1].Value;
                    string part0 = m.Groups[2].Value;
                    map.TryGetValue($"{disk}#{part0}", out string? drive);
                    drive ??= "";

                    string? f = null;
                    if (drive.Length > 0) fs.TryGetValue(drive, out f);
                    if (string.IsNullOrEmpty(f))
                    {
                        var type = p["Type"]?.ToString() ?? "";
                        f = type.Contains("System", StringComparison.OrdinalIgnoreCase) ? "ESP" : "未知";
                    }

                    string part1 = (int.Parse(part0) + 1).ToString();
                    long size = ToLong(p["Size"]);
                    var vol = new DiskVolume
                    {
                        DriveLetter = drive,
                        DiskIndex = disk,
                        PartitionNo = part1,
                        Type = p["Type"]?.ToString() ?? "",
                        SizeGb = Math.Round(size / 1024.0 / 1024 / 1024, 1),
                        IsBoot = p["BootPartition"] is bool b && b,
                        IsSystem = drive.Length > 0 && drive.Equals(sysDrive, StringComparison.OrdinalIgnoreCase),
                        FileSystem = f,
                    };
                    // 过滤 1GB 以下的小分区（ESP / 保留 / 恢复分区等），不进备份还原下拉。
                    if (vol.SizeGb < 1.0) continue;
                    vol.DisplayText = BuildVolumeText(vol);
                    vols.Add(vol);
                }
            }

            // 物理磁盘
            using (var drvSearch = new ManagementObjectSearcher("SELECT Index, Model, Size, InterfaceType FROM Win32_DiskDrive"))
            {
                foreach (ManagementObject d in drvSearch.Get())
                {
                    var disk = new DiskInfo
                    {
                        Index = d["Index"]?.ToString() ?? "",
                        Model = d["Model"]?.ToString() ?? "",
                        SizeBytes = ToLong(d["Size"]),
                        InterfaceType = d["InterfaceType"]?.ToString() ?? "",
                    };
                    disk.DisplayText = BuildDiskText(disk);
                    disks.Add(disk);
                }
            }
        }
        catch
        {
            // WMI 服务不可用（PE 未保留 WMI 提供程序等）：返回空列表，由界面降级提示。
        }

        return (vols, disks);
    }

    /// <summary>WMI 数值字段统一转 long（uint64/int/double 均可能出现）。</summary>
    private static long ToLong(object? v) => v switch
    {
        long l => l,
        ulong u => (long)u,
        int i => i,
        double d => (long)d,
        _ => 0,
    };

    /// <summary>按显示文本反查分区。</summary>
    public static DiskVolume? FindVolume(IEnumerable<DiskVolume> vols, string text) =>
        vols.FirstOrDefault(v => v.DisplayText == text);

    /// <summary>按显示文本反查磁盘，返回磁盘号；找不到返回 -1。</summary>
    public static int FindDiskIndex(IEnumerable<DiskInfo> disks, string text) =>
        disks.FirstOrDefault(d => d.DisplayText == text) is { Index: var idx }
        && int.TryParse(idx, out var n) ? n : -1;

    /// <summary>分区显示文本：磁盘X分区Y 盘符:（FS，大小，系统/引导分区）。</summary>
    private static string BuildVolumeText(DiskVolume v)
    {
        string drive = string.IsNullOrEmpty(v.DriveLetter) ? "无盘符" : $"{v.DriveLetter}:";
        string text = $"磁盘{v.DiskIndex}分区{v.PartitionNo} {drive}（{v.FileSystem}，{FormatSize(v.SizeGb * 1024 * 1024 * 1024)}";
        if (v.IsSystem) text += "，系统分区";
        else if (v.IsBoot) text += "，引导分区";
        text += "）";
        return text;
    }

    /// <summary>磁盘显示文本：磁盘X 型号（大小，接口）。</summary>
    private static string BuildDiskText(DiskInfo d) =>
        $"磁盘{d.Index} {d.Model}（{FormatSize(d.SizeBytes)}，{d.InterfaceType}）";

    /// <summary>字节数友好格式化（GB/MB/KB）。</summary>
    private static string FormatSize(double bytes)
    {
        if (bytes >= 1024.0 * 1024 * 1024) return $"{bytes / 1024 / 1024 / 1024:0.#}GB";
        if (bytes >= 1024.0 * 1024) return $"{bytes / 1024 / 1024:0.#}MB";
        if (bytes >= 1024.0) return $"{bytes / 1024:0.#}KB";
        return $"{bytes:0}B";
    }
}
