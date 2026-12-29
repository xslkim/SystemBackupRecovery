# `spikes/S3-DiskBoot` — S3 磁盘分区、BitLocker 格式化、引导、盘符修正与 WinRE 实测探针

本目录为 `TASKS.md` M0 阶段 **S3（验证磁盘与引导行为）** 的独立技术验证程序，产品项目（`src/`）严禁引用。

## 安全门禁（遵守 `TASKS.md` 第 2 节）

程序入口强制检查全部三项条件，任一不满足即以非零退出码立即终止，不触发任何磁盘写入：

1. 已显式设置环境变量 `SYSBACK_DESTRUCTIVE_TESTS=1`；
2. 核实当前运行于隔离的 VMware WinPE 来宾环境（`MiniNT` 注册表项存在且固件厂商为 `VMware`）；
3. 目标磁盘硬件唯一标识（`MSFT_Disk.UniqueId`）精确且唯一命中本次测试允许列表（仅允许 `160 GiB` 隔离目标虚拟盘 Disk 2）。

## 覆盖的七项实测

1. `MSFT_Disk.Clear` 与 `Initialize(GPT)` 是否自动创建 `16 MiB` MSR，以及连续 3 轮删除并按计划重建的可靠性；
2. `MSFT_Disk.CreatePartition` 指定明确 `Offset` 与 `Size` 时的实际字节落点（`512/4096` 512e 实测，以及 VMware `4096/4096` 4Kn 呈现能力核对）；
3. 对已解锁与仍锁定的 BitLocker 卷执行 `MSFT_Volume.Format` 后的返回码、引导扇区签名与加密状态；
4. `bcdboot W:\Windows /s S: /f UEFI` 对 `\EFI\Boot\bootx64.efi`、第三方 EFI 目录和固件 NVRAM 启动项的影响，以及 `/bootex` 行为；
5. 模式 B 更换新分区 GUID 后，不修正与按 `PLAN.md` §5.4 离线修正 `SYSTEM\MountedDevices`（24 字节 `DMIO:ID:`）在旧盘在位与旧盘/备份盘/光驱全部断开独立冷启动下的对比；
6. `100 MiB` FAT32 ESP 上 `bcdboot` 实际占用的字节数与簇对齐空间，校准 `PLAN.md` §5.3 的 `8 MiB` 余量；
7. 离线执行 `reagentc /setreimage` 与 `/enable /osguid` 的实际返回结果及独立冷启动首次进入桌面时的 WinRE 状态。
