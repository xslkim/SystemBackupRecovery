# E01 验收记录：VMware Workstation Pro 隔离环境与关机快照回退

- **日期**：2026-12-29
- **状态**：完成
- **原始运行产物位置**：`.local/vmware/`、`.local/media/`、`.local/runs/e01/`（均已通过 `.git/info/exclude` 排除在版本控制之外）

## 1. 工具链与隔离配置核对

1. **版本与本地空间**：
   - `.NET SDK`：`10.0.405`
   - `Visual Studio 2022` C++ x64 工具链 + `Windows SDK`：`10.0.26100.0`
   - `Windows ADK` 与 `WinPE Add-on (amd64)`：`10.0.26100.9457`（含 33 个可选组件 CAB、`zh-cn\lp.cab`、2011 与 2023 `/bootex` EFI 启动管理器）
   - `VMware Workstation Pro`：`17.6.0`（`virtualHW.version = 21`）
   - 宿主工作分区剩余可用空间：约 `597.5 GiB`，充足容纳稀疏虚拟磁盘、快照增量与测试备份。
2. **Git 排除验证**：
   - 已将 `/.local/` 加入 `.git/info/exclude`，经 `git check-ignore -v` 逐项验证 `.vmx`、`.vmdk`、`.nvram`、`.vmsd`、`.vmsn`、`.log`、`.iso` 全部命中排除规则。
3. **宿主隔离策略**：
   - 仅挂载项目专用文件型 `.vmdk` 与只读 `.iso` 虚拟光驱；
   - 已禁用 USB 控制器与自动连接（`usb.present = "FALSE"`）、禁用虚拟网卡（`ethernet0.present = "FALSE"`）、禁用宿主共享目录（`isolation.tools.hgfs.disable = "TRUE"`、`sharedFolder.maxNum = "0"`）及拖放/剪贴板（`isolation.tools.dnd/copy/paste.disable = "TRUE"`）；宿主机全程不挂载任何来宾虚拟磁盘。

## 2. 来宾硬件、三盘布局与双环境启动核验

- **固件与安全特性**：4 vCPU、6 GiB 内存、UEFI 固件、`SecureBootEnabled = true`（`SECUREBOOT: Image APPROVED`）、虚拟机本地加密与软件 `vTPM 2.0`（`TpmPresent = true`、`TpmReady = true`）。
- **来宾系统基线**：Windows 11 专业版 24H2 x64（Build `26100`），已部署 VMware Tools，**未安装 ADK**（`AdkInstalled = false`，供 T33 干净环境使用）。

| 来宾磁盘 | 控制器与扇区（逻辑/物理） | 分区表与分区布局 | 用途与核验结果 |
| --- | --- | --- | --- |
| Disk 0（系统盘，`128 GiB`） | NVMe，`512 / 4096`（512e） | GPT：1. ESP `200 MiB` FAT32；2. MSR `16 MiB`；3. `C:` Windows `84.31 GiB` NTFS（`> 80 GiB`）；4. WinRE `704 MiB`；5. `D:` `PreservedData` `42.79 GiB` NTFS | 已在 `D:\PreservedSamples\`（含中文子目录）写入合成文本与二进制样本及 `SHA256SUMS.txt` |
| Disk 1（备份盘，`128 GiB`） | NVMe，`512 / 4096`（512e） | GPT：1. MSR `16 MiB`；2. `BackupStore` `127.98 GiB` NTFS | 专供保存测试备份、日志、暂存与 ESP 留档，禁止作为恢复目标 |
| Disk 2（换盘目标，`160 GiB`） | NVMe，`512 / 4096`（512e） | `RAW` 未初始化（`0` 分区） | 空白换盘恢复目标 |

- **参考 WinPE ISO 启动核验**：
  - 由 ADK `10.0.26100.9457` 生成参考镜像 `.local/media/e01-ref-winpe-amd64.iso`（`380.64 MiB`，`bootx64.efi` 微软签名有效）。
  - 在开启 Secure Boot 下从虚拟光驱成功以 UEFI 模式启动：执行 `wpeutil UpdateBootInfo` 后实测 `PEFirmwareType = 0x2`（UEFI）、`PEBootType = Ramdisk:OpticalDrive`（注：光驱启动时系统不生成 `PEBootRamdiskSourceDrive` 键值，与 `PLAN.md` §5.1 预期一致），且仅可见上述 3 块虚拟硬盘。

## 3. 关机快照与三盘回退验收

- **基准关机快照**：弹出虚拟光盘并正常关机后创建 `E01-Clean-Win11-NoADK`（三块可写 VMDK 均未设 `independent`，全部纳入快照）。
- **合成破坏与回退对照**：
  1. **回退前注入改动**：在系统盘写入 `C:\E01-MUTATION.txt` 并改写保留分区 `D:\PreservedSamples\sample-alpha.txt`（摘要变为 `71016f16...`）；在备份盘写入 `E01-BACKUP-MUTATION.txt`；将 `160 GiB` 空白盘初始化为 GPT 并新建分区（分区数变为 `2`）。导出回退前证据后关机。
  2. **执行 `revertToSnapshot "E01-Clean-Win11-NoADK"` 并重启核对**：
     - 系统盘标记文件消失（`SystemMarkerExists = false`）；
     - 保留分区 `sample-alpha.txt` 摘要恢复为基线值 `d4025d59b1ae736ab03821ea41ae42396a4f125e5400750d903f0e6fa7977337`，与 `SHA256SUMS.txt` 完全一致；
     - 备份盘标记文件消失（`BackupMarkerExists = false`）；
     - `160 GiB` 目标盘恢复为 `RAW` 且分区数为 `0`。
  3. 核验完毕后关机并再次回退至 `E01-Clean-Win11-NoADK`，保持干净初始状态。
