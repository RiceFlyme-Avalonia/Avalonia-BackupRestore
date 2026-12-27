# Avalonia-BackupRestore 备份还原

基于 **Avalonia UI 12 + .NET 10（C#）** 的 Windows 分区/磁盘备份还原工具，提供图形化的磁盘与分区选择、镜像备份/还原、镜像校验与信息查看。

> 当前版本：**v1.0.0**　|　目标框架：`net10.0-windows`　|　平台：Windows 10/11 x64

## 功能特性

- **磁盘 / 分区枚举**：通过原生 WMI（`System.Management`）读取物理磁盘、分区与盘符，不依赖 PowerShell，在 Windows PE 等精简环境下也能列出磁盘。
- **容量显示自适应**：按 B / KB / MB / GB / TB 自动换算，并过滤容量过小的分区，减少干扰项。
- **备份与还原**：选择源/目标磁盘或分区、镜像文件与压缩级别，执行分区/磁盘镜像的备份与还原；支持 zstd 压缩镜像。
- **镜像校验与信息查看**：对镜像文件进行完整性校验，查看镜像内分区、容量等信息。
- **配置持久化**：任务参数保存在 `settings.json`，下次启动自动恢复。
- **权限**：默认请求管理员权限运行，以满足磁盘访问与写入需求。

> 镜像的底层克隆/压缩由相应的分区克隆引擎（如 Partclone）完成，该外部引擎需按实际部署环境放置在程序可访问的工具目录中；本仓库主要包含 Avalonia 界面、WMI 磁盘枚举、任务模型、校验逻辑与配置持久化。

## 技术栈

- .NET 10（`net10.0-windows`）、C#、Avalonia UI 12.1.5
- `System.Management`（原生 WMI）
- 单文件自包含发布（`PublishSingleFile` + 裁剪）

## 环境要求

- Windows 10 / 11（x64）；PE 环境需具备基本的 WMI/存储驱动支持。
- 开发构建需安装 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

## 构建

```powershell
dotnet restore
dotnet build -c Release
```

发布为绿色单文件（参数以仓库内 `发布.ps1` 为准）：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -o publish
```

## 目录结构

```
Avalonia-BackupRestore/
├─ Assets/          # 程序图标等 Avalonia 资源
├─ Core/            # 磁盘枚举(WMI)、备份/还原服务、镜像校验、配置等
├─ Views/           # 主窗口与各页面 AXAML
├─ App.axaml(.cs)
├─ Program.cs
├─ app.manifest
├─ BackupRestore.csproj
└─ 发布.ps1         # 作者本机发布/压缩脚本（含本机路径，仅供参考）
```

## 配置与数据

- `settings.json`：源/目标卷、镜像路径、压缩与校验选项等，首次运行可自动生成。
- 备份镜像与临时文件请放置在容量充足、且不会被还原操作覆盖的磁盘上。

## 免责声明

- 本项目仅供学习与技术交流，按“现状”提供，不提供任何明示或暗示的担保。
- 磁盘备份/还原、分区写入属于高风险操作，可能造成数据丢失或系统无法启动；操作前请务必备份重要数据并确认源盘、目标盘与镜像无误，使用后果由操作者自行承担。
- 第三方引擎、软件与商标版权归各自权利人所有。


<!-- SCREENSHOTS:START -->
## 界面预览

![备份分区](docs/screenshots/01-main.png)

<!-- SCREENSHOTS:END -->

## 许可
本项目基于 [MIT License](LICENSE) 开源，版权所有 © 2026 RiceFlyme。

> 第三方组件（如 Avalonia 等 NuGet 依赖）遵循其各自许可证，具体以各依赖包内的 LICENSE 为准。
