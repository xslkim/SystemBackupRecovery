# T50 验收记录：M5 端到端回归矩阵与附录 B 脱敏证据账本

- **任务编号**：T50（虚拟机端到端回归）
- **设计依据**：`PLAN.md` §8 M5 端到端回归矩阵、附录 B；`TASKS.md` §2、§8 T50
- **执行日期**：2026-12-30
- **候选版本基线**：`SysBack v1.0.0-rc1`（源码提交 `6b59f81`）
- **本地原始运行证据（已由 `.git/info/exclude` 排除，不入库）**：`.local/runs/t50/results/`、`.local/runs/t42/results/`、`.local/runs/t43/results/`、`.local/runs/t44/results/`、`.local/runs/t33/guest-results/`

---

## 1. 统一候选版本输入与隔离环境基线（附录 B 公共记录）

### 1.1 候选构建产物与 SHA-256 校验值

| 组件 | 构建命令 / 方式 | 架构与运行库 | SHA-256 校验值（小写十六进制） |
| --- | --- | --- | --- |
| `SysBack.Vss.Native.dll` | VS 2022 `MSBuild.exe /p:Configuration=Release /p:Platform=x64` | `win-x64` C++17 静态 CRT（`/MT`） | `a841e4c69e43bbe319f9caf572207725817e35951796f71d158c0a46e65bd57e` |
| `SysBack.App.exe`（含 `PostRestore`） | `dotnet publish src/SysBack.App -c Release --self-contained true` | `.NET 10.0` `win-x64` 自包含（未单文件、未裁剪，附带 `SysBack.Vss.Native.dll`） | `7611ff810a3021a4b7973b342a07cc6e044619748e581107cb2c19824cab71eb` |
| `SysBack.App.dll` | 同上 | `net10.0-windows` | `84001d14070a49bd5f62c82f19dc90d077d6b0fdaf1a3d0072575110d35890bc` |
| `SysBack.RE.exe` | `dotnet publish src/SysBack.RE -c Release --self-contained true` | `.NET 10.0` `win-x64` 自包含（未单文件、未裁剪，**不含**任何 VSS 组件） | `35631ea80dc85b296e39a5276012e6e0ecabc7be3f5a74259719ef1b8ec6f2ab` |
| `SysBack.RE.dll` | 同上 | `net10.0-windows` | `e28540e9a1b60e1262e299029061efe7cca460c6f821f8be06d64ecec03ddae7` |
| `sysback-rescue-rc1.iso` | `build/pe/Build-SysBackPeMedia.ps1`（同时注入 `SysBack.RE` 与 `PostRestore`，`664,735,744` B） | WinPE `10.0.26100.1`（ADK `10.1.26100.9457`，`amd64`，`zh-CN`，ScratchSpace `512 MiB`） | `e7fba2ffa43cc27170db584116b712a1b059735f527fc4e3eff6b4c58ebf8c50` |
| `payload/payload.json` | 同上（独立传递清单摘要 `payload.sha256`） | JSON UTF-8（无构建机盘符绑定） | `77f3916462198c9aaeef864dcddb97bc764320490e820ce50b4f93fcc2ac092e` |

### 1.2 VMware 隔离环境与写入门禁复核

- **虚拟化平台**：VMware Workstation Pro `17.6.0`（`virtualHW.version = 21`），UEFI 固件、`SecureBootEnabled = true`（固件日志 `SECUREBOOT: Image APPROVED`）、软件 `vTPM 2.0`、本地加密。
- **隔离配置（`TASKS.md` §2）**：仅挂载项目文件型 `.vmdk` 与只读 `.iso` 虚拟光驱；`usb.present = "FALSE"`（无物理盘/USB 直通）、`ethernet0.present = "FALSE"`（写入与恢复全程断网）、`hgfs/dnd/copy/paste` 全部禁用；宿主机未挂载任何来宾磁盘。
- **破坏性测试三重门禁**：`DestructiveVmSafetyGuard.AssertThreeConditionsOrThrow` 同时核实 `SYSBACK_DESTRUCTIVE_TESTS=1`、来宾 BIOS `VMware` 身份及目标盘 NVMe EUI-64 唯一硬件标识命中本轮允许列表；正式产品 `SysBack.App` 与 `SysBack.RE` 均不含任何测试环境变量或命令行跳过确认开关。
- **来宾存储与起始快照**：
  - 控制器与扇区：虚拟 NVMe（`BusType = 17`），逻辑/物理扇区均为 `512 / 4096` B（`512e`）；NTFS 簇 `4096` B，`100 MiB` FAT32 ESP 簇 `1024` B。
  - 来宾操作系统：Windows 11 专业版 24H2 x64（Build `26100`）。
  - 关机快照基线：`E01-Clean-Win11-NoADK`（无 ADK 干净系统，用于 T33）与 `T23-Win11-WithVerifiedBackups`（含已校验在线双映像备份、保留分区合成样本 `SHA256SUMS.txt` 与独立备份盘副本，用于 T42/T43/T44/T50 各轮起始与结束回退）。

---

## 2. M5 端到端回归矩阵全量编号与跨环境分责表（`M5-01` – `M5-34`）

说明：按 `TASKS.md` T50 要求，`PLAN.md` §8 M5 矩阵每一行均分配唯一编号；跨环境用例按**模拟单元测试**、**VMware 隔离虚拟机自动/系统测试**、**T51 实机手动验收**和 **T60 构建与打包检查**分别记录结果与责任任务，绝不以模拟结果冒充实机硬件结论。

| 编号 | M5 矩阵用例（对应 `PLAN.md` §8） | 执行层级与责任分类 | 本阶段结果 | 证据与后续责任说明 |
| --- | --- | --- | --- | --- |
| `M5-01` | 目标盘大 / 等大 / 小但够用 / 差一个对齐单位 | 模拟自动（T11）+ VMware 自动（T42） | **通过** | `PartitionLayoutCalculatorTests` 覆盖恰好够与差 `1 MiB` 对齐单位边界；T42 WinPE 实测 `160 GiB`（更大）、`128 GiB`（等大）、`64 GiB`（较小但够用）建出完整 GPT 布局，`20 GiB`（不足）写前拒绝且目标盘 `0` 字节改动 |
| `M5-02` | 空白盘 + B（只建系统所需分区，移除其他启动盘后独立启动） | VMware 自动（S3、T42、T50） | **通过** | `160 GiB` `RAW` 空白盘执行模式 B 重建 ESP → MSR → Windows → WinRE，关机物理断开旧系统盘、备份盘与虚拟光驱后，仅留新盘在 UEFI + Secure Boot + vTPM 2.0 下独立冷启动并以 `C:` 正常登录 |
| `M5-03` | A + 同盘 D/E 有数据 + 备份在 D | 模拟自动（T13、T40）+ VMware 自动（T42） | **通过** | T42 在 `Disk 0` 使用同盘保留分区 `PreservedData` 上的备份执行模式 A：仅 `Windows` 分区被格式化重装、指定 `ESP` 先独立留档再更新；恢复并冷启动后 `PreservedData` 分区 GUID、偏移、长度、属性及样本 SHA-256（`d4025d59...`）逐字节不变 |
| `M5-04` | A 误选 D、备份经挂载点指向目标、B 误选备份盘或启动盘 | 模拟自动（T12、T13、T23）+ VMware 自动（T50） | **通过** | `OperationPlanAndConfirmationTests`、`OnlineBackupCoordinatorTests` 与 T50 WinPE 实测验证：备份卷/挂载点别名冲突、模式 A 写入区间与备份重叠、模式 B 选备份盘（`Disk 1`）或启动盘均在破坏性写入前返回 `SourceConflict` / `BootDiskConflict`，目标盘布局摘要前后完全一致 |
| `M5-05` | 热插拔、盘号复用、序列号为空或重复、加载驱动后重扫 | 模拟自动（T12、T13、T33、T44）+ T51 实机 | **模拟/UI 通过；实机移交 T51** | `WindowsDeviceEnumeratorTests` 覆盖空/重复序列号与盘号复用；`MediaMakerWizardTests` 与 `ReWizardsAndDryRunTests` 验证热插拔、`EnumerationId` 变更及 `drvload` 递增 `HardwareEpoch` 后确认立即作废；无序列号物理桥接芯片实机留在 `T51` |
| `M5-06` | USB 含非默认目录备份、锁定卷、正在运行的工具或 payload | 模拟自动（T13、T32、T33） | **通过** | `UsbMediaWriterTests` 与 `MediaMakerWizardTests` 覆盖候选 U 盘含非默认子目录备份、`.partial` 残留、无盘符/BitLocker 锁定卷、运行程序/临时目录/payload 所在盘，全部在清盘前拒绝 |
| `M5-07` | 介质目录超过 1 GiB、单文件达到 4 GiB、清单被改 | 模拟自动（T11、T30、T32） | **通过** | `PartitionLayoutCalculatorTests` 验证 `> 1 GiB` 自动扩大 FAT32 启动分区、单文件 `>= 4 GiB`（`4,294,967,296` B）拒绝；`test-t30-unit.ps1` 与 `UsbMediaWriterTests` 验证构建端与写入端双重拦截单文件 `>= 4 GiB` 及 `payload.json` / 文件摘要篡改 |
| `M5-08` | 备份在移动硬盘（USB3 / USB2） | 模拟自动（T12）+ T51 实机 | **模拟通过；实机移交 T51** | `WindowsDeviceEnumerator` 完整支持 `StorageBusType.Usb` 枚举与卷范围解析；根据 `TASKS.md` §2 宿主禁止将实体 USB 存储直通测试虚拟机，实体 USB 3.0 / USB 2.0 移动硬盘读写与供电稳定性由维护者在 `T51` 专用测试机与本机验收 |
| `M5-09` | 多台电脑各自备份并由另一台电脑制作介质 | 模拟/VMware 自动（T30、T32、T33）+ T51 实机 | **VMware 通过；跨机实机移交 T51** | T30 构建的 `BCD` 采用 `[boot]`/`[locate]` 可移植 ramdisk 设备（无构建机盘符/GUID 绑定），T33 在无 ADK 干净来宾离线导入独立校验的 `payload` 成功；多台实体机跨机制作与启动在 `T51` 验收 |
| `M5-10` | 源/目标 BitLocker（备份可捕获；备份卷可解锁；恢复后提示重新加密） | 模拟自动（T23、T40、T45）+ VMware 自动（S2、S3、T50） | **通过** | S2 与 T50 在 WinPE 中用 48 位恢复密钥通过 `Win32_EncryptableVolume` 解锁真实 BitLocker 锁定卷并读回校验证据；T23 明文捕获记录 `UnlockedCaptured`；S3/T40 核实格式化后转为未加密明文；T45 恢复后检查在源卷曾加密而当前未加密时明确提示重新开启 BitLocker 并另存新恢复密钥 |
| `M5-11` | 目标盘 MBR（模式 A 拒绝；模式 B 转 GPT 并警告） | 模拟自动（T13、T40、T44） | **通过** | `OperationPlanAndConfirmationTests` 与 `WindowsStorageExecutorTests` 验证模式 A 遇 MBR 目标盘返回 `RepartitionRequired` 绝不自动切换，模式 B 显式清盘执行 `Initialize(GPT)` 并提示整盘清空 |
| `M5-12` | 空间不足（预检拒绝并给出所需容量） | 模拟自动（T11、T15、T23）+ VMware 自动（T42） | **通过** | 容量预算包含展开上限、文件系统开销与 `16 GiB` 运行余量；`ErrorMessageCatalog` 展示预算与缺口；T42 `20 GiB` 目标盘在写盘前返回 `InsufficientSpace` 且 `0` 字节改动 |
| `M5-13` | 目标盘含 Linux 分区或丢失密钥的 BitLocker 分区 | 模拟自动（T13、T44） | **通过** | `OperationPlanAndConfirmationTests` 与 `ReWizardsAndDryRunTests` 验证：模式 A 非目标未识别分区标为 `[✓ 保持不变]` 放行，待覆盖目标分区锁定时停止并提示解锁或手动改选模式 B；模式 B 为每个未识别/锁定分区生成独立确认复选框，未全部勾选前禁止继续，且绝不绕过 §5.1 受保护盘 |
| `M5-14` | 仅用键盘，在 1024×768 和 200% 缩放下完成演练与恢复 | 模拟/UI 自动（T15、T33、T44、T45）+ VMware 实拍（S2、T33、T44） | **通过** | `SharedUiControlsTests`、`MediaMakerWizardTests`、`PostRestoreCheckTests` 与 `ReWizardsAndDryRunTests` 在 `1024×768` 的 `100%` 与 `200%` 缩放下验证纯键盘（`Tab`/`Space`/方向键/助记键）无截断完成演练与恢复向导，默认焦点均锁定在“取消/返回” |
| `M5-15` | 缺 JSON、索引错配、WIM 中段改动、校验后替换文件 | 模拟自动（T10、T22）+ VMware 自动（T50） | **通过** | `BackupRepositoryTests` 覆盖缺 JSON、名称不符、XML 索引/角色错配、WIM 中段字节篡改、`.partial` 忽略；T50 WinPE 实测 `VerifiedBackup` 持有 `FileShare.Read` 锁定句柄期间外部写打开被 `IOException`（共享冲突）直接拦截，原目标盘保持完好 |
| `M5-16` | 捕获、写 JSON、改名时断电，VSS 写入器失败 | 模拟自动（T20、T22、T23）+ VMware 自动（S1、T20、T23） | **通过** | 备份全程在 `<备份名>.partial\` 内捕获、关闭重开核对 SHA-256、写回并回读 JSON 后才原子改名为正式目录；半成品 `.partial` 被扫描器自动忽略；任一 VSS 写入器失败立即中止并提示离线备份，且不误删系统既有其他卷影副本 |
| `M5-17` | 跳过 ESP 捕获但保留恢复分区、无 WinRE、A 保留原恢复分区 | 模拟自动（T10、T11、T23、T41、T42）+ VMware 自动（T42、T43） | **通过** | 默认跳过 ESP 入 WIM 时独立恢复分区记录为 `index = 2` 并按角色精确应用；无匹配 WinRE 时模式 B 只建 3 分区（不建空恢复分区）并提示缺失；模式 A 完整保留原盘恢复分区不覆盖 |
| `M5-18` | 更新引导失败、恢复时拔盘或断电 | 模拟自动（T41、T42、T44）+ VMware 自动（T42、T44、T50） | **通过** | `RestoreCoordinatorTests`、`ReWizardsAndDryRunTests` 及 T42/T50 WinPE 故障注入验证：应用或 `bcdboot` 失败时立即停止、绝不自动重试、绝不误报成功；重进救援环境启动即触发 `R_INT` 中断提示页，准确展示上次中断步骤与已改动范围 |
| `M5-19` | 512e 与 4Kn，100 MiB 旧 ESP，现有 ESP 空间不足，多 ESP | 模拟自动（T11、T13、T40）+ VMware 自动（S3：`512e` + `100 MiB` ESP）+ T51 实机（`4Kn`） | **`512e` / `100 MiB` / 多 ESP 通过；`4Kn` 实机移交 T51** | `PartitionLayoutCalculatorTests` 覆盖 `512n`/`512e`（新建 `200 MiB`）与 `4Kn`（新建 `300 MiB`）、`100 MiB` 旧 ESP 剩余空间充足/不足及多 ESP 必须显式指定；S3 在 `512e` 虚拟盘实测 `100 MiB` FAT32 ESP `bcdboot` 占 `33.14 MiB` 并成功冷启动；因 `512e` 宿主机上 VMware 拒绝挂载 `4096/4096` VMDK，真实 `4Kn` 磁盘冷启动移交 `T51` 实体机验收 |
| `M5-20` | B 恢复后分区 GUID 改变，旧盘在位与移除两种情况 | VMware 自动（S3、T42、T43、T50） | **通过** | S3 四组对照与 T42 模式 B 实测：离线写入固定 24 字节 `DMIO:ID:` + 新分区 GUID 后，（1）旧系统盘仍在位时新盘以 `C:` 正常启动登录、旧盘顺延为其他盘符无跨盘污染；（2）关机移除旧盘、备份盘与光驱后新盘独自以 `C:` 冷启动并正常登录 |
| `M5-21` | 系统联接与指向其他盘的符号链接 | 模拟自动（T21、T42）+ VMware 自动（S1、T42、T50） | **通过** | 捕获与应用全程强制 `WIM_FLAG_NO_RP_FIX`，还原后以不跟随重解析点方式复核 `C:\Documents and Settings` → `C:\Users` 等系统联接及跨盘符号链接均保持原始目标，未出现 `W:` 等临时盘符改写 |
| `M5-22` | Secure Boot 开关、2011/2023 信任与撤销组合、无 NVRAM 项 | VMware 自动（E01、S2、S3、T30、T42、T50）+ T51 实机 | **VMware 通过；2023 撤销固件实机移交 T51** | T30 验证标准 2011 签名链与 `-UseBootEx`（Windows UEFI CA 2023）双模式构建；S3/T41/T42 验证 `\EFI\Boot\bootx64.efi` 默认启动路径补写与校验；T50 实测 `sysback-rescue-rc1.iso` 与恢复后新盘均在 `SecureBootEnabled = true` 下通过 `Image APPROVED` 启动；含 DBX 2011 撤销的实体主板固件组合在 `T51` 实测登记 |
| `M5-23` | 缺 NVMe/VMD 驱动（PE 加载后可见磁盘，另验目标 Windows 能独立启动） | 模拟自动（T30、T31、T44）+ T51 实机 | **代码与 PE 接口通过；VMD 实机移交 T51** | T30 支持构建期注入已签名驱动（禁 `/ForceUnsigned`），T31/T44 支持现场 `drvload.exe` 加载 `.inf` 后自动重扫并作废旧确认；VMware 来宾使用标准收件箱 `stornvme.sys` 启动通过，Intel VMD / OEM RAID 硬件控制器实机验证移交 `T51` |
| `M5-24` | 中文界面（无乱码） | UI 自动（T15、T33、T44、T45）+ VMware 实拍（S2、T33、T44） | **通过** | 注入 `zh-cn\lp.cab` 与 `WinPE-FontSupport-ZH-CN.cab`（`Microsoft YaHei UI`），S2 像素差分检测与 T33/T44 实拍截图均确认简体中文清晰无乱码、无方块字，主界面零专业英文缩写 |
| `M5-25` | 恢复后首次启动（拔掉 U 盘并断开其他启动盘，验证盘符、登录、驱动、BitLocker、WinRE） | UI 自动（T45）+ VMware 自动（S3、T42、T43、T50）+ T51 实机 | **VMware 通过；实机进入 WinRE 移交 T51** | T42/T43/T50 每次恢复后均关机移除光驱、备份盘与旧系统盘，仅留目标盘独立冷启动登录 `C:`，核对离线投放的 `C:\ProgramData\SysBack\PostRestore\SysBack.App.exe` 与公共桌面快捷入口 `SysBack 恢复后检查.cmd`，运行 `reagentc /enable` 返回 `0` 启用恢复分区；实体机首次启动及实际重启进入 WinRE 界面在 `T51` 复核 |
| `M5-26` | 重复恢复（覆盖已有系统） | VMware 自动（T42 模式 A 覆盖原系统 + T50 模式 B 连续两次覆盖已有系统） | **通过** | T42 模式 A 在已有 Windows 11 上覆盖重装并冷启动成功；T50 在 `160 GiB` `Disk 2` 完成首次模式 B 恢复后，立即对同一已有系统的 `Disk 2` 执行第二次模式 B 重复恢复，断开其他盘后独立冷启动并验证成功 |
| `M5-27` | 大文件 / 非 ASCII 路径 / 长路径 / ADS / 硬链接 / ACL | 模拟自动（T21、T23）+ VMware 自动（S1、T21、T50） | **通过** | S1 与 T21 在来宾内实测中文与 340 字符超长路径、ACL（含 Owner/DACL/SACL）、文件与目录 ADS、硬链接、稀疏与压缩文件 100% 一致；EFS 加密文件在快照前明确拦截提示，WSL 1 `LXATTRB` 扩展属性限制已在手册与兼容性文档明示 |
| `M5-28` | 断网、无账号、系统盘已更换 | VMware 自动（T42、T43、T50） | **通过** | VMware 来宾全程 `ethernet0.present = "FALSE"` 物理断网、无需任何在线账号或激活，原系统盘 `Disk 0` 物理移除后从独立备份盘 `Disk 1` 完整校验并恢复至新盘 `Disk 2` 独立冷启动登录 |
| `M5-29` | 只读演练，日志目录不可写 | UI/架构自动（T44）+ VMware 自动（T44） | **通过** | `ReWizardsAndDryRunTests` 通过反射与 Spy 证明 `DryRunWizardView` 零写入服务注入（不含 `IStorageExecutor`/`RestoreCoordinator`/`UefiBootService`），`Journal.Location == null` 时自动降级内存与屏幕提示、不在目标卷写任何文件，完成页固定显示“演练检查已完成（未对任何硬盘做改动）”，绝不显示“恢复成功”；T44 真机 WinPE 实拍通过 |
| `M5-30` | 新恢复程序读旧版备份，旧程序读未知格式 | 模拟自动（T10）+ VMware 自动（T50） | **通过** | `BackupManifestSerializerTests` 与 T50 WinPE 回归核实：`schemaVersion = 1, minReaderVersion = 1` 历史样本完整兼容读取；未知 `schemaVersion = 2` 或过高 `minReaderVersion = 99` 在写盘前以 `VersionUnsupported` 严格拒绝 |
| `M5-31` | A 的备份在保留分区，B 选用外置副本但目标盘仍有备份 | 模拟自动（T13）+ VMware 自动（T42、T50） | **通过** | T42 实测备份在 `Disk 0` `PreservedData` 时模式 A 允许恢复并保留数据；`OperationPlanAndConfirmationTests` 与 T50 WinPE 实测当选用外置盘 `Disk 1` 备份但目标盘 `Disk 2` 仍留有备份或疑似残留时，模式 B 以 `SourceConflict` 拒绝清盘，前后磁盘布局完全不变 |
| `M5-32` | 从干净环境按文档构建，检查源码包和二进制包 | T60 构建与发布包检查 | **移交 T60 执行并核验** | 由 `T60` 按构建文档执行干净锁定还原、全套编译发布与公开包排他审计（排除 `.local/`、`payload/`、微软 PE/引导二进制、ADK、私钥与个人数据） |
| `M5-33` | 原机模式 B 换盘，控制器不变，UEFI 启动项仍指向旧盘 | VMware 自动（S3、T41、T42、T50）+ T51 实机 | **VMware 通过；本机实测移交 T51** | `UefiBootService` 在指定 `/s` 重建 BCD 后强制核对并补写目标 ESP 默认启动路径 `\EFI\Boot\bootx64.efi`；移除旧盘后新盘即使无预先 NVRAM 项也能通过 UEFI 标准默认路径直接冷启动，本机同控制器换盘在 `T51` 最后一步验收 |
| `M5-34` | 同盘备份，源盘掉线，或恢复应用阶段返回 IO 错误 | 模拟自动（T23、T40、T42）+ VMware 自动（T42、T50） | **通过** | T23 同盘备份强制弹出单盘故障强警告并需显式确认；`RestoreCoordinatorTests` 与 T50 WinPE 注入 `ERROR_IO_DEVICE (1117)` 验证应用阶段 I/O 错误立即停止后续步骤、不误报成功、在操作记录保留已写范围与失败阶段，重试前必须重新枚举与预检 |

---

## 3. T50 统一候选版本端到端执行记录（按 `PLAN.md` 附录 B）

| 附录 B 记录项 | 实测内容 |
| --- | --- |
| **用例与环境** | `T50`（覆盖官方候选救援 ISO 构建与启动复核、`M5-04`/`M5-10`/`M5-15`/`M5-18`/`M5-25`/`M5-26`/`M5-28`/`M5-30`/`M5-31`/`M5-34` 综合回归）；VMware Workstation Pro `17.6.0` 隔离来宾；起始与结束均回退至 `T23-Win11-WithVerifiedBackups` 关机快照 |
| **工具与版本** | `SysBack 1.0.0-rc1`（commit `6b59f81`）；来宾 Windows 11 24H2 x64（Build `26100`）；Windows ADK & WinPE Add-on `10.1.26100.9457`（PE 内核 `10.0.26100.1`）；UEFI + `SecureBootEnabled = true` + `vTPM 2.0` |
| **设备** | `Disk 0`（原系统盘，虚拟 NVMe，`128 GiB`，`512/4096` 512e，GPT 5 分区）；`Disk 1`（独立备份盘 `BackupStore`，虚拟 NVMe，`128 GiB`，`512/4096` 512e，NTFS）；`Disk 2`（恢复目标盘，虚拟 NVMe，`160 GiB`，`512/4096` 512e，起始建立 `2 GiB` BitLocker 完全加密测试卷后在 WinPE 冷启动锁定）；虚拟 SATA 光驱加载 `sysback-rescue-rc1.iso` |
| **备份** | 存放在 `BackupStore\中文备份回归目录\<备份名>\` 下的 T23 真实在线备份（含 `windows` image 1 与 `winre` image 2，LZX 压缩），在 WinPE 内经 `BackupRepository.VerifyFullAsync` 顺序完整读取校验 SHA-256 通过，并验证持有只读句柄期间外部写替换被操作系统共享锁阻断 |
| **预检、拒绝与故障注入** | 1. **官方候选 ISO 启动**：未做任何改动的 `sysback-rescue-rc1.iso` 在 Secure Boot 开启下通过 `SECUREBOOT: Image APPROVED` 启动，自动拉起 `SysBack.RE.exe` 并在写范围外 `BackupStore\SysBackLogs\` 建立会话操作记录；<br>2. **BitLocker 解锁**：在 WinPE 中通过 48 位恢复密钥成功解锁 `Disk 2` 上锁定的 BitLocker 卷并读回密文校验文件；<br>3. **拒绝测试**：误选备份盘 `Disk 1`（`SourceConflict`）、启动源不明（`BootDiskConflict`）、目标盘残留备份（`SourceConflict`）、未知高版本清单（`VersionUnsupported`）均在写前拦截且 `0` 字节越界写入；<br>4. **I/O 故障注入**：在 `Disk 2` 应用映像阶段注入 `ERROR_IO_DEVICE (1117)`，立即终止且 `ApplyCallCount == 1` 无自动重试，`RestoreJournalRecoveryInspector` 准确还原 `apply-windows-image` 失败阶段与已改动范围 |
| **还原与重复恢复** | 在全程断网（`ethernet0.present = "FALSE"`）条件下，对 `160 GiB` `Disk 2` 先执行第 1 次完整模式 B 恢复至 `AwaitingFirstBoot`，随即在同一已有系统的 `Disk 2` 上直接执行**第 2 次完整模式 B 重复恢复**，并使用候选介质自带的 `PostRestore` 目录完成离线投放（`PostRestoreDeployed = true`） |
| **冷启动** | 关机后物理断开原系统盘 `Disk 0`、备份盘 `Disk 1` 与全部虚拟光驱，**仅留重复恢复后的 `160 GiB` `Disk 2`**（整机磁盘数 `1`）独立冷启动：UEFI + Secure Boot 正常登录 Windows 11，系统盘符为 `C:`，`C:\Documents and Settings` 联接仍指向 `C:\Users`，`C:\ProgramData\SysBack\PostRestore\SysBack.App.exe`、`post-restore-context.json` 与 `C:\Users\Public\Desktop\SysBack 恢复后检查.cmd` 均就位，`reagentc.exe /enable` 退出码 `0` |
| **结论** | **通过**（模拟与 VMware 隔离虚拟机范围内的用例全部通过；实体 USB/4Kn/VMD 控制器/5 名初级用户易用性/本机换盘已明确移交 `T51`，干净环境构建与公开包排他检查移交 `T60`；测试结束后虚拟机已回退至 `T23-Win11-WithVerifiedBackups` 并复核三盘初始状态） |
