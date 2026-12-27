namespace BackupRestore.Core;

/// <summary>单个磁盘分区（复刻 AU3 <c>_WMIPARTITIONS</c> 字段口径）。</summary>
public class DiskVolume
{
    /// <summary>盘符（无盘符为空串）。</summary>
    public string DriveLetter { get; set; } = "";

    /// <summary>磁盘号（Win32_DiskPartition 所属 Disk Index）。</summary>
    public string DiskIndex { get; set; } = "";

    /// <summary>分区号（1 起始，对应 partclone /dev/sdXN）。</summary>
    public string PartitionNo { get; set; } = "";

    /// <summary>分区类型描述（Win32_DiskPartition Type）。</summary>
    public string Type { get; set; } = "";

    /// <summary>分区大小（GB）。</summary>
    public double SizeGb { get; set; }

    /// <summary>是否引导分区（BootPartition / ESP）。</summary>
    public bool IsBoot { get; set; }

    /// <summary>是否系统分区（盘符与 SystemDrive 匹配，装有 Windows 的卷）。</summary>
    public bool IsSystem { get; set; }

    /// <summary>文件系统（ntfs / fat32 / exfat / ext4 / ESP / 未知）。</summary>
    public string FileSystem { get; set; } = "未知";

    /// <summary>下拉显示文本：磁盘X分区Y 盘符:（FS，大小，系统/引导分区）。</summary>
    public string DisplayText { get; set; } = "";

    /// <summary>是否为正在使用的热卷（系统/引导分区或盘符 C:）。</summary>
    public bool IsHotVolume => IsSystem || IsBoot || string.Equals(DriveLetter, "C", StringComparison.OrdinalIgnoreCase);
}

/// <summary>物理磁盘（复刻 AU3 <c>Win32_DiskDrive</c> 枚举）。</summary>
public class DiskInfo
{
    /// <summary>磁盘号。</summary>
    public string Index { get; set; } = "";

    /// <summary>型号。</summary>
    public string Model { get; set; } = "";

    /// <summary>容量（字节）。</summary>
    public long SizeBytes { get; set; }

    /// <summary>接口类型（ATA / USB / NVMe…）。</summary>
    public string InterfaceType { get; set; } = "";

    /// <summary>下拉显示文本：磁盘X 型号（大小，接口）。</summary>
    public string DisplayText { get; set; } = "";
}

/// <summary>压缩方式：0 无压缩，1 zstd 快速（level 3），2 zstd 高压缩（level 19）。</summary>
public static class CompressKind
{
    public const int None = 0;
    public const int ZstdFast = 1;
    public const int ZstdHigh = 2;

    /// <summary>下拉条目（显示文本 → 索引），顺序与 AU3 一致。</summary>
    public static readonly string[] Labels = ["无压缩", "zstd 快速", "zstd 高压缩"];

    /// <summary>按文本取索引；无法识别返回 0。</summary>
    public static int Parse(string text)
    {
        if (text.StartsWith("z", StringComparison.Ordinal))
            return text.Contains("高") ? ZstdHigh : ZstdFast;
        return None;
    }

    /// <summary>zstd 压缩级别。</summary>
    public static int Level(int kind) => kind == ZstdHigh ? 19 : 3;
}

/// <summary>备份还原持久化配置：回填上次选择的路径与目标，避免重进重填。</summary>
public class BackupConfig
{
    /// <summary>备份分区：源分区显示文本。</summary>
    public string SourceVolumeText { get; set; } = "";

    /// <summary>备份分区：镜像文件路径。</summary>
    public string ImageFile { get; set; } = "";

    /// <summary>备份分区：压缩方式索引。</summary>
    public int Compress { get; set; } = CompressKind.None;

    /// <summary>还原分区：目标分区显示文本。</summary>
    public string TargetVolumeText { get; set; } = "";

    /// <summary>备份磁盘：源磁盘显示文本。</summary>
    public string SourceDiskText { get; set; } = "";

    /// <summary>备份磁盘：镜像保存目录。</summary>
    public string ImageDir { get; set; } = "";

    /// <summary>还原磁盘：目标磁盘显示文本。</summary>
    public string TargetDiskText { get; set; } = "";

    /// <summary>校验/信息：镜像文件路径。</summary>
    public string VerifyImage { get; set; } = "";
}
