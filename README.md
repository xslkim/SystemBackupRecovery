# SysBack — Windows 10/11 x64 系统备份与恢复工具

> **当前公开版本：`v1.0.0`（免编译自包含绿色版，未附加商业代码签名证书）**
> 普通用户无需安装 `.NET SDK` 或自行编译源码，直接前往 **[GitHub Releases 发布页](https://github.com/xslkim/SystemBackupRecovery/releases/latest)** 下载 `SysBack-v1.0.0-win-x64.zip`，完整解压到本地文件夹后双击 `启动 SysBack.cmd`（或 `App\SysBack.App.exe`）即可开箱使用（首次运行若遇 Windows SmartScreen 提示，点击“更多信息 → 仍要运行”）。

SysBack 是一款面向 **Windows 10 / Windows 11 64 位（UEFI + GPT）** 个人与办公电脑的系统备份与恢复工具。我们的设计目标是：**让完全不懂磁盘分区、系统引导和命令行的普通用户，也能安全、零误判地把电脑系统备份好、在系统崩溃或换新硬盘时独立救回来。**

---

## 核心特性

1. **双引擎极速备份（整分区块级 `.sbk` + 文件级兼容 `.wim`）**
   - **极速整分区备份（默认推荐）**：针对未加密 NTFS 系统盘，直接读取有效簇位图、智能剔除 `pagefile.sys`/`hiberfil.sys`/`swapfile.sys` 无效占用并执行多核 Zstd 大块顺序流压缩，彻底告别数十万小文件逐个打包瓶颈；恢复到更大容量新硬盘时自动修正引导扇区几何并无损扩容分区；
   - **文件级兼容备份**：支持已开启 BitLocker 磁盘加密的系统盘解锁明文备份，以及未来缩容恢复到总容量更小硬盘（如 `512 GB -> 256 GB`）的跨几何场景；两种引擎均支持 Windows 在线热备份（VSS）与救援 U 盘纯净离线备份，并在写完后执行 SHA-256 完整性校验。
2. **引导制作并读回核验“救援 U 盘”**
   - 自动引导获取并校验微软官方签名 ADK / WinPE 组件（或离线导入已有 `payload` 目录），在写入 U 盘后重新打开设备逐文件校验 SHA-256，并提供一页纸救机说明与“现在试启动”入口。
3. **零误写防呆保护与双重确认机制**
   - 从物理设备唯一身份（`UniqueId` / `DiskGuid` / 分区 GUID / 卷身份）到底层存储执行器逐层复核：外置备份盘、当前救援启动盘自动整盘锁定保护；确认页默认不预选目标、默认焦点停在“取消”、整盘清空需输入屏幕随机 4 位确认码；确认期间拔插设备或拓扑变化立即自动作废。
4. **“先检查，不改动硬盘”只读演练（Dry Run）**
   - 从代码架构层物理隔离所有写盘组件，在不触碰目标硬盘一字节的前提下跑通备份完整校验、目标布局计算与引导检查，适合平时演练救援 U 盘和恢复前摸底。
5. **双恢复模式 + 离线备份 + 独立启动修复 + 恢复后检查**
   - **模式 A（只恢复 Windows，保留其他分区）**：原盘救系统首选，绝不触碰同盘 D 盘、E 盘个人资料，更新前自动归档原 ESP 启动文件；
   - **模式 B（清空整块硬盘并恢复）**：换新固态硬盘或彻底重分盘使用，自动重建 GPT + ESP + MSR + Windows + WinRE 布局并离线修正 `MountedDevices` 系统盘符，避免新旧盘 GUID 变化导致进不了桌面；
   - **更多工具**：内置救援环境**离线备份**、无需重装系统的**独立启动修复**、**BitLocker 48 位密钥解锁**、**主板 VMD/RAID 存储驱动现场加载**、**自绘中文文件夹浏览器**及**可预览脱敏诊断导出**；
   - **恢复后首次启动检查**：离线自动部署桌面“SysBack 恢复后检查”快捷入口，首次开机登录后一键核对并启用系统自带 WinRE 恢复环境、提醒重新开启 BitLocker 加密。

---

## v1 支持边界速览

- **支持**：64 位 Windows 10（22H2 / LTSC 2021）与 Windows 11（24H2 及后续已登记批次），**UEFI 固件启动 + 基本 GPT 磁盘**（模式 B 支持将空白盘或旧 MBR 盘整盘清空转为 GPT），支持开启 Secure Boot（含 2011 UEFI CA 及可选 2023 `/bootex` 签名链），支持 `512n` / `512e` / `4Kn` 扇区与 BitLocker 解锁捕获。
- **不支持**：32 位 / ARM64 系统、Legacy BIOS / CSM 传统启动写盘、动态磁盘 / 存储空间（Storage Spaces）/ 跨盘卷、网络共享路径备份、NTFS 单文件加密（EFS，备份前自动检测并提示解密）、WSL 1 的 `LXATTRB` 扩展属性（底层 `wimgapi.dll` 限制，WSL 2 `.vhdx` 不受影响），且不做跨异构主板的通用化迁移（`sysprep`）。
- 完整实测状态与待实机验证矩阵请查阅 **[软硬件与固件兼容性清单](docs/compatibility.md)**。

---

## 文档导航

| 文档 | 适合谁看 | 内容简介 |
| --- | --- | --- |
| **[新手完整使用手册](docs/user-guide.md)** | 所有用户 / 实机测试者 | 零术语图文式步骤：日常备份、做救援 U 盘、各品牌电脑开机启动快捷键、两种恢复模式对比、常见问题与 **`T51` 本机换盘安全测试清单** |
| **[软硬件与固件兼容性清单](docs/compatibility.md)** | 用户 / 维护者 | Windows / ADK 组合、UEFI Secure Boot（2011/2023）、扇区（`512e`/`4Kn`）、控制器与文件属性支持矩阵 |
| **[干净环境构建与验签说明](docs/build-and-reproducibility.md)** | 开发者 / 安全审计人员 | 固定 `.NET SDK 10.0.405` 与 VS 2022 C++ 构建步骤、自包含发布、本地 WinPE 介质生成、候选版 SHA-256 基线与 Authenticode 签名/验签方法 |
| **[数据格式规范与样本索引](docs/format-index.md)** | 开发者 / 集成测试 | `sysback/1` 备份清单 Schema、合成样本索引、运行期日志/诊断格式与跨版本兼容规范 |
| **[M5 虚拟机端到端回归记录](docs/testing/m5-regression-matrix.md)** | 维护者 / 质量审计 | `M5-01`～`M5-34` 全量模拟、隔离 VMware 正常/拒绝/故障注入与独立冷启动验收记录 |
| **[交互规范与错误目录](docs/ux/README.md)** | UI/UX 贡献者 | Windows 端与救援端全流程交互线框稿及初级用户中文错误文案目录 |
| **[设计基线 `PLAN.md`](PLAN.md)** | 核心开发者 | 完整架构设计、威胁模型、存储与引导规则及里程碑验收标准 |
| **[第三方组件与合规声明](THIRD-PARTY-NOTICES.md)** | 所有分发者 | NuGet 依赖许可证清单与微软 ADK / WinPE 禁止再分发合规边界 |
| **[贡献指南](CONTRIBUTING.md)** / **[安全策略](SECURITY.md)** / **[变更记录](CHANGELOG.md)** | 社区贡献者 | 开发机磁盘安全红线、提交流程、漏洞私下报告方式与版本演进记录 |

---

## 快速构建与测试（开发者）

本仓库固定使用 **`.NET SDK 10.0.405`**（由 `global.json` 锁定）与 **Visual Studio 2022 C++ x64 工具链 + Windows SDK `10.0.26100.0`**。所有默认单元测试均采用内存模拟设备与合成数据，**普通权限即可安全运行，绝不触碰宿主机物理磁盘**：

```powershell
# 1. 构建原生 VSS 组件 (Release | x64)
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" `
    -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
& $msbuild src\SysBack.Vss.Native\SysBack.Vss.Native.vcxproj /p:Configuration=Release /p:Platform=x64

# 2. 锁定还原、编译解决方案与运行三套模拟测试
dotnet restore --locked-mode
dotnet build SysBack.slnx -c Release
dotnet test tests/SysBack.Core.Tests -c Release
dotnet test tests/SysBack.Windows.Tests -c Release
dotnet test tests/SysBack.UI.Tests -c Release

# 3. 发布 Windows 端与 WinPE 救援端自包含程序目录
dotnet publish src\SysBack.App\SysBack.App.csproj -c Release --self-contained true
dotnet publish src\SysBack.RE\SysBack.RE.csproj -c Release --self-contained true
```

本地生成定制 WinPE 救援 ISO 与 `payload` 目录的详细步骤请见 [干净环境构建与验签说明](docs/build-and-reproducibility.md)。

---

## 隐私承诺与许可证说明

- **零遥测、零暗网联网**：SysBack 默认不上传任何遥测、日志或备份数据；诊断信息仅在用户主动点击导出时经屏幕完整预览脱敏后保存至本地。
- **许可证状态**：正式公开版本前由维护者选定开源许可证并提交 `LICENSE` 文件，详见 [LICENSE-NOTICE.md](LICENSE-NOTICE.md)。
