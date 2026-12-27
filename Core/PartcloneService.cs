using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace BackupRestore.Core;

/// <summary>单条 partclone 执行计划。</summary>
public sealed class RunPlan
{
    /// <summary>partclone 变体 exe 路径。</summary>
    public string Bin { get; set; } = "";

    /// <summary>执行参数（不含设备/镜像的 -c / -r 部分由命令拼接）。</summary>
    public string Args { get; set; } = "";

    /// <summary>模式：plain / zstdout / zstdin。</summary>
    public string Mode { get; set; } = "plain";

    /// <summary>镜像文件路径（备份输出 / 还原输入）。</summary>
    public string Image { get; set; } = "";

    /// <summary>zstd 压缩级别（zstdout 用）。</summary>
    public int Level { get; set; } = 3;

    /// <summary>日志标题。</summary>
    public string Title { get; set; } = "";
}

/// <summary>执行结果。</summary>
public sealed class RunResult
{
    public int ExitCode { get; set; } = 1;
    public string Output { get; set; } = "";
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Partclone 备份还原执行服务：组件定位 / 在线下载 / 变体选择 / 三模式管道执行 /
/// 队列串行 / 英文输出翻译 / zstd 压缩流识别。复刻 AU3 <c>_PCLONEROOT / _PCLONEEXE /
/// _PCLASYNCSTART / _PCLQSTART / _PCLTRANS / _PCLISZST</c>。
/// </summary>
public static class PartcloneService
{
    private const string PartcloneZip1 = "https://github.com/fiddyschmitt/partclone-for-windows/releases/download/v0.3.50-win1/partclone-0.3.50-win-x64.zip";
    private const string PartcloneZip2 = "https://github.com/fiddyschmitt/partclone-for-windows/releases/download/v0.3.47-win1/partclone-0.3.47-win-x64.zip";
    private const string PartcloneZip3 = "https://mirror.ghproxy.com/https://github.com/fiddyschmitt/partclone-for-windows/releases/download/v0.3.50-win1/partclone-0.3.50-win-x64.zip";
    private const string ZstdZip1 = "https://github.com/facebook/zstd/releases/download/v1.5.6/zstd-v1.5.6-win64.zip";
    private const string ZstdZip2 = "https://mirror.ghproxy.com/https://github.com/facebook/zstd/releases/download/v1.5.6/zstd-v1.5.6-win64.zip";

    /// <summary>partclone 二进制目录（config\partclone）。</summary>
    public static string RootDir => Path.Combine(SettingsStore.ResolveOutputRoot(), "config", "partclone");

    private static readonly string[] PartcloneExes =
    [
        "partclone.ntfs.exe", "partclone.fat.exe", "partclone.exfat.exe", "partclone.extfs.exe",
        "partclone.dd.exe", "partclone.chkimg.exe", "partclone.info.exe", "mkntfs.exe", "ntfsfix.exe", "ntfsinfo.exe",
    ];

    private static readonly string[] PartcloneDlls =
    [
        "cygblkid-1.dll", "cygcom_err-2.dll", "cygcrypto-3.dll", "cygext2fs-2.dll", "cyggcc_s-seh-1.dll",
        "cygiconv-2.dll", "cygintl-8.dll", "cygncursesw-10.dll", "cygntfs-3g-89.dll", "cygurcu-8.dll",
        "cyguuid-1.dll", "cygwin1.dll", "cygxxhash-0.dll", "cygz.dll",
    ];

    /// <summary>组件是否已就位（ntfs 变体或 partclone.exe 存在）。</summary>
    public static bool IsReady()
    {
        try
        {
            return File.Exists(Path.Combine(RootDir, "partclone.ntfs.exe"))
                || File.Exists(Path.Combine(RootDir, "partclone.exe"));
        }
        catch { return false; }
    }

    /// <summary>设备路径：/dev/sdXN（X = 磁盘号对应字母，N = 分区号）。</summary>
    public static string DevPath(string diskIndex, string partitionNo)
    {
        char letter = (char)('a' + (int.TryParse(diskIndex, out var d) ? d : 0));
        return $"/dev/sd{letter}{partitionNo}";
    }

    /// <summary>按文件系统返回对应 partclone 变体路径；找不到兜底 dd.exe，仍缺返回空串。</summary>
    public static string ResolveBin(string fileSystem)
    {
        string root = RootDir;
        if (!Directory.Exists(root)) return "";
        string fs = (fileSystem ?? "").ToLowerInvariant();

        var map = new (string Key, string Exe)[]
        {
            ("ntfs", "partclone.ntfs.exe"), ("fat", "partclone.fat.exe"), ("exfat", "partclone.exfat.exe"),
            ("ext2", "partclone.extfs.exe"), ("ext3", "partclone.extfs.exe"), ("ext4", "partclone.extfs.exe"),
            ("ext", "partclone.extfs.exe"),
        };
        foreach (var (key, exe) in map)
        {
            if (fs.Contains(key) && File.Exists(Path.Combine(root, exe))) return Path.Combine(root, exe);
        }
        if (File.Exists(Path.Combine(root, "partclone.dd.exe"))) return Path.Combine(root, "partclone.dd.exe");
        return "";
    }

    /// <summary>zstd.exe 路径；不存在返回空串。</summary>
    public static string ZstdPath() =>
        File.Exists(Path.Combine(RootDir, "zstd.exe")) ? Path.Combine(RootDir, "zstd.exe") : "";

    /// <summary>
    /// 在线下载 partclone 组件（多源 + 解压提取 exe/dll/协议文档到 config\partclone）。
    /// 返回 true 表示组件已就位。
    /// </summary>
    public static async Task<bool> EnsurePartcloneAsync(Action<string> log, CancellationToken ct)
    {
        if (IsReady()) return true;
        Directory.CreateDirectory(RootDir);

        string zip = Path.Combine(Path.GetTempPath(), "partclone_dl.zip");
        string extract = Path.Combine(Path.GetTempPath(), "partclone_dl");
        try
        {
            log("首次使用备份还原组件，正在自动下载（约 11MB）…");
            if (!await DownloadAnyAsync([PartcloneZip1, PartcloneZip2, PartcloneZip3], zip, ct))
            {
                log("Partclone 组件下载失败：网络不可用或所有源均不可达。可手动将 partclone.*.exe 放入 config\\partclone。");
                return false;
            }

            if (Directory.Exists(extract)) Directory.Delete(extract, true);
            ZipFile.ExtractToDirectory(zip, extract);

            // 定位版本子目录（形如 partclone-0.3.50-win-x64\）
            string? src = null;
            foreach (var dir in Directory.GetDirectories(extract))
            {
                if (File.Exists(Path.Combine(dir, "partclone.ntfs.exe"))) { src = dir; break; }
            }
            if (src == null)
            {
                // 根目录直接散放
                if (File.Exists(Path.Combine(extract, "partclone.ntfs.exe"))) src = extract;
            }
            if (src == null) { log("Partclone 压缩包结构无法识别。"); return false; }

            foreach (var exe in PartcloneExes)
            {
                string s = Path.Combine(src, exe);
                if (File.Exists(s)) File.Copy(s, Path.Combine(RootDir, exe), true);
            }
            foreach (var dll in PartcloneDlls)
            {
                string s = Path.Combine(src, dll);
                if (File.Exists(s)) File.Copy(s, Path.Combine(RootDir, dll), true);
            }
            foreach (var doc in new[] { "COPYING", "README.md", "SOURCES.txt" })
            {
                string s = Path.Combine(src, doc);
                if (File.Exists(s)) File.Copy(s, Path.Combine(RootDir, doc), true);
            }

            log("Partclone 组件下载并解压完成。");
            return IsReady();
        }
        catch (Exception ex)
        {
            log($"Partclone 组件获取异常：{ex.Message}");
            return false;
        }
        finally
        {
            TryDelete(zip);
            if (Directory.Exists(extract)) TryDeleteDir(extract);
        }
    }

    /// <summary>在线获取 zstd.exe（官方 win64 包平铺提取）。</summary>
    public static async Task<bool> EnsureZstdAsync(Action<string> log, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(RootDir, "zstd.exe"))) return true;
        Directory.CreateDirectory(RootDir);

        string zip = Path.Combine(Path.GetTempPath(), "zstd_dl.zip");
        try
        {
            log("首次使用压缩功能，正在自动获取 zstd 组件（约 1MB）…");
            if (!await DownloadAnyAsync([ZstdZip1, ZstdZip2], zip, ct))
            {
                log("zstd 组件下载失败；压缩备份/还原不可用。");
                return false;
            }
            // 官方包根目录即 zstd.exe（可能在 zstd-v1.5.6-win64\ 子目录）
            string extract = Path.Combine(Path.GetTempPath(), "zstd_dl");
            if (Directory.Exists(extract)) Directory.Delete(extract, true);
            ZipFile.ExtractToDirectory(zip, extract);
            var found = Directory.GetFiles(extract, "zstd.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (found != null) File.Copy(found, Path.Combine(RootDir, "zstd.exe"), true);
            return File.Exists(Path.Combine(RootDir, "zstd.exe"));
        }
        catch (Exception ex)
        {
            log($"zstd 组件获取异常：{ex.Message}");
            return false;
        }
        finally
        {
            TryDelete(zip);
            if (Directory.Exists(Path.Combine(Path.GetTempPath(), "zstd_dl")))
                TryDeleteDir(Path.Combine(Path.GetTempPath(), "zstd_dl"));
        }
    }

    /// <summary>检测镜像是否 zstd 压缩流（魔数 28 B5 2F FD）。</summary>
    public static bool IsZstdImage(string image)
    {
        try
        {
            if (!File.Exists(image)) return false;
            using var fs = File.OpenRead(image);
            var buf = new byte[4];
            int n = fs.Read(buf, 0, 4);
            if (n < 4) return false;
            return buf[0] == 0x28 && buf[1] == 0xB5 && buf[2] == 0x2F && buf[3] == 0xFD;
        }
        catch { return false; }
    }

    /// <summary>
    /// 执行单条计划：构造三模式 cmd 包装命令 → 临时文件重定向 → 轮询回填翻译输出 → 解析退出码。
    /// </summary>
    public static async Task<RunResult> RunAsync(RunPlan plan, Action<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetTempPath());
        string tmp = Path.Combine(Path.GetTempPath(), $"pcl_out_{Guid.NewGuid():N}.txt");
        string cmd = BuildCommand(plan, tmp);

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = cmd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        var result = new RunResult();
        using var p = Process.Start(psi);
        if (p == null)
        {
            result.Output = "进程启动失败。";
            return result;
        }

        log(plan.Title);
        string last = "";
        var watch = new Stopwatch();
        watch.Start();

        while (!p.HasExited)
        {
            await Task.Delay(200, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            string data = ReadTmp(tmp);
            if (data != last)
            {
                last = data;
                if (data.Length > 0) log(Translate(data));
            }
        }

        string final = ReadTmp(tmp);
        int rc = ParseExitCode(final);
        result.ExitCode = rc;
        result.Output = Translate(StripExitMarker(final, rc));
        if (result.Output.Length > 0) log(result.Output);

        TryDelete(tmp);
        return result;
    }

    /// <summary>构造三模式 cmd 命令行（复刻 AU3 _PCLASYNCSTART）。</summary>
    private static string BuildCommand(RunPlan plan, string tmp)
    {
        string sbin = $"\"{plan.Bin}\"";
        string zstd = $"\"{ZstdPath()}\"";
        string img = $"\"{plan.Image}\"";

        switch (plan.Mode)
        {
            case "zstdout":
                return $"/c \"\"{sbin}\" {plan.Args} 2> \"{tmp}\" | \"{zstd.Trim('"')}\" -q -T0 -{plan.Level} -o {img} & echo __PCLRC_%ERRORLEVEL% >> \"{tmp}\"\"\"";
            case "zstdin":
                return $"/c \"\"{zstd.Trim('"')}\" -q -d -c {img} | \"{sbin}\" {plan.Args} 2> \"{tmp}\" & echo __PCLRC_%ERRORLEVEL% >> \"{tmp}\"\"\"";
            default:
                return $"/c \"\"{sbin}\" {plan.Args} > \"{tmp}\" 2>&1 & echo __PCLRC_%ERRORLEVEL% >> \"{tmp}\"\"\"";
        }
    }

    private static string ReadTmp(string tmp)
    {
        try { return File.Exists(tmp) ? File.ReadAllText(tmp, Encoding.UTF8) : ""; }
        catch { return ""; }
    }

    private static int ParseExitCode(string data)
    {
        var m = Regex.Match(data, "__PCLRC_(\\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var rc) ? rc : 1;
    }

    private static string StripExitMarker(string data, int rc) =>
        Regex.Replace(data, $"__PCLRC_{rc}", "").Trim();

    private static async Task<bool> DownloadAnyAsync(string[] urls, string dest, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        foreach (var url in urls)
        {
            try
            {
                var bytes = await http.GetByteArrayAsync(url, ct);
                File.WriteAllBytes(dest, bytes);
                if (bytes.Length > 0) return true;
            }
            catch { /* 换下一源 */ }
        }
        return false;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    /// <summary>partclone 英文输出 → 中文（显示层替换，复刻 AU3 _PCLTRANS 表）。</summary>
    public static string Translate(string s)
    {
        var map = new (string From, string To)[]
        {
            ("Partclone successfully checked the image", "Partclone 成功校验镜像"),
            ("Partclone successfully cloned the image", "Partclone 成功备份镜像"),
            ("Partclone successfully restored the image", "Partclone 成功还原镜像"),
            ("Calculating bitmap... Please wait...", "正在计算位图... 请稍候..."),
            ("Starting to check image", "开始校验镜像"),
            ("Starting to restore", "开始还原"),
            ("Starting to clone", "开始备份"),
            ("Reading bitmap", "读取位图"),
            ("Writing bitmap", "写入位图"),
            ("Checked successfully.", "校验成功。"),
            ("No space left on device", "磁盘空间不足"),
            ("Device or resource busy", "设备或资源忙"),
            ("Read error", "读取错误"),
            ("Write error", "写入错误"),
            ("Invalid argument", "参数无效"),
            ("File system:", "文件系统："),
            ("Device size:", "设备大小："),
            ("Space in use:", "已用空间："),
            ("Free Space:", "空闲空间："),
            ("Block size:", "块大小："),
            ("image format:", "镜像格式："),
            ("created on a:", "创建平台："),
            ("with partclone:", "partclone 版本："),
            ("bitmap mode:", "位图模式："),
            ("checksum algo:", "校验算法："),
            ("checksum size:", "校验和大小："),
            ("blocks/checksum:", "每校验和块数："),
            ("reseed checksum:", "重新播种校验和："),
            ("Label:", "卷标："),
            ("64 bits platform", "64 位平台"),
            (" Blocks", " 块"),
            (" Byte", " 字节"),
            ("Elapsed:", "已用时间："),
            ("Remaining:", "剩余时间："),
            ("Completed:", "完成进度："),
            ("Current block:", "当前块："),
            ("Total block:", "总块数："),
            ("Total Time:", "总时间："),
            ("Ave. Rate:", "平均速率："),
            ("Rate:", "速率："),
            ("Complete:", "完成："),
            ("Please wait", "请稍候"),
            ("done!", "完成！"),
            ("completed!", "已完成！"),
            ("Error", "错误"),
            ("Failed", "失败"),
            ("successfully", "成功"),
        };
        foreach (var (from, to) in map)
            s = s.Replace(from, to);
        return s;
    }
}
