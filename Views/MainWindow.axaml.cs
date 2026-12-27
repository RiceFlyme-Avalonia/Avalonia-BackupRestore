using System.Collections.Generic;
using System.IO;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BackupRestore.Core;

namespace BackupRestore.Views;

public partial class MainWindow : Window
{
    private BackupConfig _config = new();
    private List<DiskVolume> _vols = new();
    private List<DiskInfo> _disks = new();

    /// <summary>是否正在后台执行备份/还原任务（执行期间禁用任务按钮）。</summary>
    private bool _busy;
    private CancellationTokenSource? _cts;

    private static string LogPath => Path.Combine(SettingsStore.ResolveOutputRoot(), "br.log");

    public MainWindow()
    {
        InitializeComponent();
        LoadPersistedConfig();
        FillCompress(cboCompress);
        FillCompress(cboDiskCompress);
        RefreshVolumes();
        WireEvents();
        LoadLogTail();
    }

    // ===================== 初始化与回填 =====================

    private void LoadPersistedConfig()
    {
        var saved = SettingsStore.Load();
        if (saved == null) return;
        _config = saved;
    }

    private void FillCompress(ComboBox box)
    {
        box.Items.Clear();
        foreach (var label in CompressKind.Labels) box.Items.Add(label);
        box.SelectedIndex = CompressKind.None;
    }

    /// <summary>枚举分区与磁盘并填充下拉，回填上次选择。</summary>
    private void RefreshVolumes()
    {
        (_vols, _disks) = DiskService.Enumerate();

        cboSrcVol.Items.Clear();
        cboDstVol.Items.Clear();
        cboSrcDisk.Items.Clear();
        cboDstDisk.Items.Clear();

        foreach (var v in _vols)
        {
            cboSrcVol.Items.Add(v.DisplayText);
            cboDstVol.Items.Add(v.DisplayText);
        }
        foreach (var d in _disks)
        {
            cboSrcDisk.Items.Add(d.DisplayText);
            cboDstDisk.Items.Add(d.DisplayText);
        }

        // 回填配置
        if (!string.IsNullOrEmpty(_config.SourceVolumeText) && cboSrcVol.Items.Contains(_config.SourceVolumeText))
            cboSrcVol.SelectedItem = _config.SourceVolumeText;
        txtImageFile.Text = _config.ImageFile;
        if (cboCompress.Items.Count > _config.Compress) cboCompress.SelectedIndex = _config.Compress;

        if (!string.IsNullOrEmpty(_config.TargetVolumeText) && cboDstVol.Items.Contains(_config.TargetVolumeText))
            cboDstVol.SelectedItem = _config.TargetVolumeText;

        if (!string.IsNullOrEmpty(_config.SourceDiskText) && cboSrcDisk.Items.Contains(_config.SourceDiskText))
            cboSrcDisk.SelectedItem = _config.SourceDiskText;
        txtImageDir.Text = _config.ImageDir;

        if (!string.IsNullOrEmpty(_config.TargetDiskText) && cboDstDisk.Items.Contains(_config.TargetDiskText))
            cboDstDisk.SelectedItem = _config.TargetDiskText;

        txtRestoreImage.Text = _config.VerifyImage;
        txtVerifyImage.Text = _config.VerifyImage;
        txtInfoImage.Text = _config.VerifyImage;

        UpdateVolumeFs(cboSrcVol, lblSrcFs);
        UpdateVolumeFs(cboDstVol, lblDstFs);
        UpdateVolumeWarn();
        UpdateDiskWarn();
    }

    private void WireEvents()
    {
        btnBrowseImage.Click += async (_, _) => await PickImageFileAsync(txtImageFile);
        btnBrowseRestoreImage.Click += async (_, _) => await PickImageFileAsync(txtRestoreImage);
        btnBrowseVerify.Click += async (_, _) => await PickImageFileAsync(txtVerifyImage);
        btnBrowseInfo.Click += async (_, _) => await PickImageFileAsync(txtInfoImage);
        btnBrowseDir.Click += async (_, _) => await PickFolderAsync(txtImageDir);
        btnBrowseRestoreDir.Click += async (_, _) => await PickFolderAsync(txtRestoreDir);

        btnBackupVol.Click += OnBackupVolClick;
        btnRestoreVol.Click += OnRestoreVolClick;
        btnBackupDisk.Click += OnBackupDiskClick;
        btnRestoreDisk.Click += OnRestoreDiskClick;
        btnVerify.Click += OnVerifyClick;
        btnInfo.Click += OnInfoClick;
    }

    // ===================== 选择联动 =====================

    private void OnSrcVolChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateVolumeFs(cboSrcVol, lblSrcFs);
        UpdateVolumeWarn();
        UpdateEstimate();
    }

    private void OnDstVolChanged(object? sender, SelectionChangedEventArgs e) =>
        UpdateVolumeFs(cboDstVol, lblDstFs);

    private void OnCompressChanged(object? sender, SelectionChangedEventArgs e) => UpdateEstimate();

    private void OnSrcDiskChanged(object? sender, SelectionChangedEventArgs e) => UpdateDiskWarn();

    private void UpdateVolumeFs(ComboBox box, TextBlock label)
    {
        var vol = DiskService.FindVolume(_vols, box.SelectedItem as string ?? "");
        label.Text = vol == null ? "文件系统：-" : $"文件系统：{vol.FileSystem}";
    }

    /// <summary>热卷检测：系统/引导分区或 C: → 红字提示并禁用备份按钮。</summary>
    private void UpdateVolumeWarn()
    {
        var vol = DiskService.FindVolume(_vols, cboSrcVol.SelectedItem as string ?? "");
        if (vol == null)
        {
            lblVolWarn.Text = "";
            btnBackupVol.IsEnabled = true;
            return;
        }
        if (vol.IsHotVolume)
        {
            var kind = vol.IsSystem ? "系统分区" : vol.IsBoot ? "引导分区" : "系统盘(C:)";
            lblVolWarn.Text = $"⚠ {kind}（{vol.DriveLetter}:）正在使用中，无 VSS 快照，热卷镜像可能不一致！已禁用备份按钮，建议 PE 环境或卷离线后备份。";
            btnBackupVol.IsEnabled = false;
        }
        else
        {
            lblVolWarn.Text = "";
            btnBackupVol.IsEnabled = true;
        }
    }

    /// <summary>磁盘含系统分区 → 红字提示并禁用整盘备份按钮。</summary>
    private void UpdateDiskWarn()
    {
        int idx = DiskService.FindDiskIndex(_disks, cboSrcDisk.SelectedItem as string ?? "");
        if (idx < 0)
        {
            lblDiskWarn.Text = "";
            btnBackupDisk.IsEnabled = true;
            return;
        }
        var sys = _vols.FirstOrDefault(v => v.DiskIndex == idx.ToString() && v.IsSystem && v.DriveLetter != "");
        if (sys != null)
        {
            lblDiskWarn.Text = $"⚠ 该磁盘包含系统分区（{sys.DriveLetter}:），整盘备份将复制正在使用的系统卷，镜像可能不一致！已禁用备份按钮。";
            btnBackupDisk.IsEnabled = false;
        }
        else
        {
            lblDiskWarn.Text = "";
            btnBackupDisk.IsEnabled = true;
        }
    }

    /// <summary>按已用空间与压缩方式估算镜像大小与耗时（复刻 AU3 _PCLEST）。</summary>
    private void UpdateEstimate()
    {
        var vol = DiskService.FindVolume(_vols, cboSrcVol.SelectedItem as string ?? "");
        if (vol == null || string.IsNullOrEmpty(vol.DriveLetter)) { lblEst.Text = ""; return; }

        int kind = cboCompress.SelectedIndex < 0 ? CompressKind.None : cboCompress.SelectedIndex;
        try
        {
            var di = new DriveInfo(vol.DriveLetter + ":");
            double freeGb = di.AvailableFreeSpace / 1024.0 / 1024 / 1024;
            double used = vol.SizeGb - freeGb;
            if (used < 0.5) { lblEst.Text = "已用数据过少，无需预估"; return; }

            double[] rateMin = [8, 4, 2], rateMax = [20, 8, 4];
            double[] ratioMin = [1.0, 0.5, 0.4], ratioMax = [1.0, 0.7, 0.6];
            double tMin = used / rateMax[kind], tMax = used / rateMin[kind];
            double sMin = used * ratioMin[kind], sMax = used * ratioMax[kind];
            lblEst.Text = $"已用 {used:0.#}GB → 镜像约 {sMin:0.#}~{sMax:0.#}GB，预计耗时约 {System.Math.Ceiling(tMin)}~{System.Math.Ceiling(tMax)} 分钟";
        }
        catch { lblEst.Text = ""; }
    }

    // ===================== 文件/目录对话框 =====================

    private async Task PickImageFileAsync(TextBox target)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择镜像文件",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Partclone 镜像 (*.img;*.pcl;*.zst)") { Patterns = ["*.img", "*.pcl", "*.zst"] },
                new FilePickerFileType("所有文件") { Patterns = ["*.*"] },
            },
        });
        if (files.Count > 0) target.Text = files[0].Path.LocalPath;
    }

    private async Task PickFolderAsync(TextBox target)
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择镜像目录",
            AllowMultiple = false,
        });
        if (dirs.Count > 0) target.Text = dirs[0].Path.LocalPath;
    }

    // ===================== 备份分区 =====================

    private async void OnBackupVolClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var vol = DiskService.FindVolume(_vols, cboSrcVol.SelectedItem as string ?? "");
        string img = (txtImageFile.Text ?? "").Trim();

        if (vol == null) { AppendLog("请先选择源分区。"); return; }
        if (img == "") { AppendLog("请先填写镜像文件保存路径。"); return; }

        await EnsureComponentsAsync();
        string bin = PartcloneService.ResolveBin(vol.FileSystem);
        if (bin == "") { AppendLog($"未找到支持 {vol.FileSystem} 的 partclone 组件，请将对应二进制放入 config\\partclone。"); return; }

        if (vol.IsHotVolume)
        {
            bool ok = await AskConfirm("备份确认",
                $"源分区 {vol.DisplayText}\n可能是正在使用的系统/引导分区，无 VSS 快照，热卷映像可能不一致。\n建议 PE 环境或卷离线后执行。确定继续备份吗？");
            if (!ok) return;
        }

        int kind = cboCompress.SelectedIndex < 0 ? CompressKind.None : cboCompress.SelectedIndex;
        if (kind != CompressKind.None)
        {
            if (!await EnsureZstdAsync()) return;
        }

        string dev = PartcloneService.DevPath(vol.DiskIndex, vol.PartitionNo);
        var plan = new RunPlan { Bin = bin, Image = img, Title = $"备份 {dev} → {img}" };
        if (kind == CompressKind.None)
        {
            plan.Mode = "plain";
            plan.Args = $"-c -s \"{dev}\" -o \"{img}\"";
        }
        else
        {
            plan.Mode = "zstdout";
            plan.Level = CompressKind.Level(kind);
            plan.Args = $"-c -s \"{dev}\" -o -";
        }

        await RunTaskAsync(plan);
    }

    // ===================== 还原分区 =====================

    private async void OnRestoreVolClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string img = (txtRestoreImage.Text ?? "").Trim();
        var vol = DiskService.FindVolume(_vols, cboDstVol.SelectedItem as string ?? "");

        if (img == "") { AppendLog("请先选择镜像文件。"); return; }
        if (!File.Exists(img)) { AppendLog($"镜像文件不存在：{img}"); return; }
        if (vol == null) { AppendLog("请先选择目标分区。"); return; }

        await EnsureComponentsAsync();
        string bin = PartcloneService.ResolveBin(vol.FileSystem);
        if (bin == "") { AppendLog($"未找到支持 {vol.FileSystem} 的 partclone 组件，请将对应二进制放入 config\\partclone。"); return; }

        bool confirm = await AskConfirm("还原分区确认",
            $"即将把镜像还原到目标分区：\n{vol.DisplayText}\n\n目标分区全部数据将被覆盖，且此操作不可撤销！\n确定继续吗？");
        if (!confirm) return;

        string dev = PartcloneService.DevPath(vol.DiskIndex, vol.PartitionNo);
        var plan = new RunPlan { Bin = bin, Image = img, Title = $"还原 {img} → {dev}" };
        if (PartcloneService.IsZstdImage(img))
        {
            plan.Mode = "zstdin";
            plan.Args = $"-r -s - -o \"{dev}\"";
        }
        else
        {
            plan.Mode = "plain";
            plan.Args = $"-r -s \"{img}\" -o \"{dev}\"";
        }

        await RunTaskAsync(plan);
    }

    // ===================== 备份磁盘（逐分区队列） =====================

    private async void OnBackupDiskClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        int idx = DiskService.FindDiskIndex(_disks, cboSrcDisk.SelectedItem as string ?? "");
        string dir = (txtImageDir.Text ?? "").Trim();

        if (idx < 0) { AppendLog("请先选择源磁盘。"); return; }
        if (dir == "") { AppendLog("请先填写镜像保存目录。"); return; }

        int kind = cboDiskCompress.SelectedIndex < 0 ? CompressKind.None : cboDiskCompress.SelectedIndex;
        await EnsureComponentsAsync();
        if (kind != CompressKind.None && !await EnsureZstdAsync()) return;

        bool confirm = await AskConfirm("备份磁盘确认",
            $"将枚举磁盘 磁盘{idx} 所有带盘符分区逐个备份到镜像目录。\n注意：正在使用的卷（尤其系统盘）无 VSS 快照，热卷映像可能不一致；建议 PE 环境或卷离线后执行。\n确定开始备份吗？");
        if (!confirm) return;

        Directory.CreateDirectory(dir);
        var targets = _vols.Where(v => v.DiskIndex == idx.ToString() && v.DriveLetter != "").ToList();
        if (targets.Count == 0) { AppendLog("该磁盘未检测到带盘符分区，无可备份项。"); return; }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        int done = 0, fail = 0;

        foreach (var vol in targets)
        {
            if (_cts.IsCancellationRequested) break;
            string bin = PartcloneService.ResolveBin(vol.FileSystem);
            if (bin == "") { AppendLog($"分区 {vol.DriveLetter}: 无对应 partclone 组件（{vol.FileSystem}），跳过。"); fail++; continue; }

            string dev = PartcloneService.DevPath(vol.DiskIndex, vol.PartitionNo);
            string ext = kind == CompressKind.None ? "img" : "zst";
            string img = Path.Combine(dir, $"磁盘{idx}分区{vol.PartitionNo}.{ext}");
            var plan = new RunPlan { Bin = bin, Image = img, Title = $"备份 {dev} → {img}" };

            if (kind == CompressKind.None)
            {
                plan.Mode = "plain";
                plan.Args = $"-c -s \"{dev}\" -o \"{img}\"";
            }
            else
            {
                plan.Mode = "zstdout";
                plan.Level = CompressKind.Level(kind);
                plan.Args = $"-c -s \"{dev}\" -o -";
            }

            var r = await PartcloneService.RunAsync(plan, AppendLog, _cts.Token);
            if (r.Ok) done++; else fail++;
        }

        AppendLog($"磁盘备份结束：成功 {done} 个分区，失败/跳过 {fail} 个。");
        SetBusy(false);
        SaveConfig();
    }

    // ===================== 还原磁盘（逐分区队列） =====================

    private async void OnRestoreDiskClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string dir = (txtRestoreDir.Text ?? "").Trim();
        int idx = DiskService.FindDiskIndex(_disks, cboDstDisk.SelectedItem as string ?? "");

        if (dir == "" || !Directory.Exists(dir)) { AppendLog("请先选择有效的镜像目录。"); return; }
        if (idx < 0) { AppendLog("请先选择目标磁盘。"); return; }

        var images = Directory.GetFiles(dir, "*.img")
            .Concat(Directory.GetFiles(dir, "*.zst"))
            .OrderBy(Path.GetFileName)
            .ToList();
        if (images.Count == 0) { AppendLog("镜像目录内未找到 .img/.zst 镜像文件。"); return; }

        var list = string.Join("\n", images.Select((f, i) => $"{i + 1}. {Path.GetFileName(f)}  →  目标分区{i + 1}"));
        bool confirm = await AskConfirm("还原磁盘确认",
            $"镜像将按以下顺序还原到目标磁盘分区：\n{list}\n\n目标磁盘：磁盘{idx}\n目标分区数据将被覆盖，不可撤销！\n确定继续吗？");
        if (!confirm) return;

        await EnsureComponentsAsync();
        SetBusy(true);
        _cts = new CancellationTokenSource();
        int done = 0, fail = 0;

        for (int i = 0; i < images.Count; i++)
        {
            if (_cts.IsCancellationRequested) break;
            int partNo = i + 1;
            var vol = _vols.FirstOrDefault(v => v.DiskIndex == idx.ToString() && v.PartitionNo == partNo.ToString());
            string fs = vol?.FileSystem ?? "ntfs";
            string bin = PartcloneService.ResolveBin(fs);
            if (bin == "") { AppendLog($"目标分区{partNo}：无对应 partclone 组件（{fs}），跳过。"); fail++; continue; }

            string dev = PartcloneService.DevPath(idx.ToString(), partNo.ToString());
            string img = images[i];
            var plan = new RunPlan { Bin = bin, Image = img, Title = $"还原 {Path.GetFileName(img)} → 磁盘{idx}分区{partNo}" };

            if (PartcloneService.IsZstdImage(img))
            {
                plan.Mode = "zstdin";
                plan.Args = $"-r -s - -o \"{dev}\"";
            }
            else
            {
                plan.Mode = "plain";
                plan.Args = $"-r -s \"{img}\" -o \"{dev}\"";
            }

            var r = await PartcloneService.RunAsync(plan, AppendLog, _cts.Token);
            if (r.Ok) done++; else fail++;
        }

        AppendLog($"磁盘还原结束：成功 {done} 个，失败/跳过 {fail} 个。");
        SetBusy(false);
        SaveConfig();
    }

    // ===================== 校验镜像 / 镜像信息 =====================

    private async void OnVerifyClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string img = (txtVerifyImage.Text ?? "").Trim();
        if (img == "") { AppendLog("请先选择镜像文件。"); return; }
        if (!File.Exists(img)) { AppendLog($"镜像文件不存在：{img}"); return; }

        await EnsureComponentsAsync();
        string bin = Path.Combine(PartcloneService.RootDir, "partclone.chkimg.exe");
        if (!File.Exists(bin)) { AppendLog("缺少 partclone.chkimg.exe，请放入 config\\partclone。"); return; }
        if (PartcloneService.IsZstdImage(img))
        {
            AppendLog("该镜像是 zstd 压缩流，校验功能需先解压：zstd -d \"镜像.zst\" -o 临时.img，或用还原验证镜像完整性。");
            return;
        }

        var plan = new RunPlan { Bin = bin, Image = img, Mode = "plain", Args = $"-s \"{img}\"", Title = $"校验镜像 {img}" };
        await RunTaskAsync(plan);
    }

    private async void OnInfoClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string img = (txtInfoImage.Text ?? "").Trim();
        if (img == "") { AppendLog("请先选择镜像文件。"); return; }
        if (!File.Exists(img)) { AppendLog($"镜像文件不存在：{img}"); return; }

        await EnsureComponentsAsync();
        string bin = Path.Combine(PartcloneService.RootDir, "partclone.info.exe");
        if (!File.Exists(bin)) { AppendLog("缺少 partclone.info.exe，请放入 config\\partclone。"); return; }
        if (PartcloneService.IsZstdImage(img))
        {
            AppendLog("该镜像是 zstd 压缩流，信息功能需先解压：zstd -d \"镜像.zst\" -o 临时.img。");
            return;
        }

        var plan = new RunPlan { Bin = bin, Image = img, Mode = "plain", Args = $"-s \"{img}\"", Title = $"查看镜像信息 {img}" };
        await RunTaskAsync(plan);
    }

    // ===================== 组件与任务执行 =====================

    private async Task EnsureComponentsAsync()
    {
        if (!PartcloneService.IsReady())
        {
            SetBusy(true);
            _cts = new CancellationTokenSource();
            await PartcloneService.EnsurePartcloneAsync(AppendLog, _cts.Token);
            SetBusy(false);
        }
    }

    private async Task<bool> EnsureZstdAsync()
    {
        if (PartcloneService.ZstdPath() != "") return true;
        SetBusy(true);
        _cts = new CancellationTokenSource();
        bool ok = await PartcloneService.EnsureZstdAsync(AppendLog, _cts.Token);
        SetBusy(false);
        return ok;
    }

    private async Task RunTaskAsync(RunPlan plan)
    {
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var r = await PartcloneService.RunAsync(plan, AppendLog, _cts.Token);
        AppendLog(r.Ok ? "执行结束：成功（退出码 0）。" : $"执行结束，退出码 {r.ExitCode}（非 0 表示失败）。");
        SetBusy(false);
        SaveConfig();
    }

    private async Task<bool> AskConfirm(string title, string message)
    {
        var dlg = new ConfirmDialog { Title = title, Message = message };
        return await dlg.ShowDialog<bool>(this);
    }

    // ===================== 日志与配置 =====================

    private void AppendLog(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            txtLog.Text += message + Environment.NewLine;
            try { File.AppendAllText(LogPath, message + Environment.NewLine, new UTF8Encoding(false)); }
            catch { /* 日志写入失败不阻断主流程 */ }
        });
    }

    private void LoadLogTail()
    {
        try
        {
            if (!File.Exists(LogPath)) return;
            string data = File.ReadAllText(LogPath, Encoding.UTF8);
            if (data.Length > 40000) data = data[^40000..];
            txtLog.Text = data;
        }
        catch { /* 日志读取失败忽略 */ }
    }

    private void SaveConfig()
    {
        _config.SourceVolumeText = cboSrcVol.SelectedItem as string ?? "";
        _config.ImageFile = txtImageFile.Text ?? "";
        _config.Compress = cboCompress.SelectedIndex < 0 ? CompressKind.None : cboCompress.SelectedIndex;
        _config.TargetVolumeText = cboDstVol.SelectedItem as string ?? "";
        _config.SourceDiskText = cboSrcDisk.SelectedItem as string ?? "";
        _config.ImageDir = txtImageDir.Text ?? "";
        _config.TargetDiskText = cboDstDisk.SelectedItem as string ?? "";
        _config.VerifyImage = txtVerifyImage.Text ?? "";
        SettingsStore.Save(_config);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        btnBackupVol.IsEnabled = !busy;
        btnRestoreVol.IsEnabled = !busy;
        btnBackupDisk.IsEnabled = !busy;
        btnRestoreDisk.IsEnabled = !busy;
        btnVerify.IsEnabled = !busy;
        btnInfo.IsEnabled = !busy;
        lblStatus.Text = busy ? "正在执行任务…" : "";
    }
}
