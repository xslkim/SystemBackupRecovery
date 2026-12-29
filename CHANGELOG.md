# 变更记录（Changelog）

本文件记录 SysBack 各重要版本的里程碑功能、架构安全改进与兼容性变更说明。

---

## [1.0.0-rc1] - 2026-12-30（未签名测试版 / 候选验收版）

> **发布性质说明**：`1.0.0-rc1` 为完成全部宿主机模拟单元测试与隔离 VMware 端到端回归（`M0`～`M5`）的候选验收版本，**尚未附加正式 Authenticode 代码签名证书**（未签名测试版）。在维护者完成 `T51` 实体机矩阵与本机换盘验收、确定开源许可证与正式签名证书后，将发布 `1.0.0` 正式稳定版。

### 新增核心功能

- **共享领域契约与安全校验基础（`M1`：`T00`、`T10`～`T15`）**
  - 建立 `sysback/1` 备份清单格式规范、JSON Schema 与抗畸形/越界/XXE 读取校验器；
  - 实现字节精确的容量上限评估、`1 MiB` 对齐分区布局纯函数计算（区分 `512n`/`512e` `200 MiB` 与 `4Kn` `300 MiB` 新建 ESP 下限，以及按实际剩余空间复用旧 `100 MiB` ESP）；
  - 实现物理磁盘、分区、卷及备份文件句柄身份（`VolumeSerialNumber` + `128 位 FileId`）只读枚举；
  - 实现源盘/启动盘/备份盘/挂载点穿透保护规则、纯函数 `OperationPlan` 生成与绑定枚举 ID + 源身份 + 布局摘要 + 计划摘要的 `Confirmation` 机制；
  - 实现强制位于写入范围外的写前意图日志（`IOperationJournal`）与屏幕可预览脱敏诊断导出（`DiagnosticBundle`）；
  - 建立面向初级用户的简体中文共用无障碍 WinForms 控件库（支持纯键盘导航、`1024×768` 分辨率与 `100%`～`200%` DPI 缩放）。
- **Windows 在线热备份与备份管理（`M2`：`T20`～`T24`）**
  - 实现静态 CRT x64 原生 VSS 组件 `SysBack.Vss.Native.dll`（完整 `IVssBackupComponents` 协议，严格检查全部 VSS 写入器状态，仅删除自身创建的快照）；
  - 实现封装 `wimgapi.dll` 的 WIM 引擎（LZX 压缩、传入 `WIM_FLAG_NO_RP_FIX` 保护系统目录联接原始目标、保留 ACL/硬链接/ADS/稀疏/压缩/`340+` 长中文路径、预扫描拦截 EFS 单文件加密）；
  - 实现 `.partial` 暂存写入、强制全量 SHA-256 读回校验与原子转正的在线备份协调器，以及 Windows 端三入口主界面（“备份这台电脑”、“制作救援 U 盘”、“查看我的备份”）和按需 UAC 提权流程。
- **WinPE 救援介质构建、U 盘写入与救援外壳（`M3`：`T30`～`T33`）**
  - 实现 `build/pe/Build-SysBackPeMedia.ps1` 定制救援介质构建脚本（支持默认 2011 与可选 `-UseBootEx` 2023 安全启动签名链、驱动预注入、精简 `SysBack.RE` 与 `PostRestore` 负载及生成独立 `payload.sha256`）；
  - 实现支持微软官方 ADK/WinPE HTTPS 下载与 Authenticode 签名强校验、离线 `payload` 导入、MBR + 动态大小 FAT32 启动分区 + 可选 NTFS/exFAT 数据分区写入及逐文件 SHA-256 回读核验的 U 盘制作向导；
  - 实现 `SysBack.RE` WinPE 救援中心外壳（UEFI 启动模式自检、基于 `UpdateBootInfo` 与 `media-marker.json` 的启动盘锁定、BitLocker 密码/48 位恢复密钥解锁、现场 `.inf` 存储驱动加载与自绘中文文件夹浏览器）。
- **系统恢复（模式 A/B）、只读演练、离线备份、独立启动修复与恢复后检查（`M4`～`M5`：`T40`～`T45`、`T50`）**
  - 实现逐步复核磁盘身份、排他锁卷（`FSCTL_LOCK_VOLUME` / `FSCTL_DISMOUNT_VOLUME`）且只接收已确认计划的 `IStorageExecutor`；
  - 实现更新前归档原 ESP、`bcdboot`（支持 `/bootex`）重建引导、离线修正目标 `SYSTEM\MountedDevices` 注册表盘符映射及配置独立恢复分区 `Winre.wim` 的引导服务；
  - 实现模式 A（同盘只覆盖 Windows 分区、保留个人数据分区）与模式 B（整盘清空重建 GPT 布局、未知/加密锁定分区逐项勾选 + 4 位随机码确认）完整恢复协调器与向导；
  - 实现零写接口注入的“先检查，不改动硬盘”只读演练向导、救援环境离线系统备份向导、独立启动修复向导，以及首次开机桌面的“SysBack 恢复后检查”一键启用 WinRE 与 BitLocker 重新加密指引；
  - 完成隔离 VMware（UEFI + Secure Boot + vTPM 2.0）全套端到端正常、冲突拒绝、I/O 故障注入与拔盘断网独立冷启动回归（`M5-01`～`M5-34`）。

### 已知限制与待完成验收项

- `4Kn`（`4096/4096`）物理盘真盘冷启动、物理 VMD/RAID 主板、实体 USB 2.0/3.x 介质制作及 5 名初级用户真机易用性测试留待 **`T51` 实体机与最终本机换盘验收** 完成后更新入 [docs/compatibility.md](docs/compatibility.md)。
