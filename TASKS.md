# SysBack v1 执行任务

设计依据是 `PLAN.md`，本文负责拆分、依赖、接口归属和验收。文中 `§x.y` 均指 `PLAN.md` 章节。两者冲突时以 `PLAN.md` 为准，并在任务结果中报告冲突。

## 1. 执行方法

1. 只领取依赖全部为“完成”的任务。先读本文第 2–4 节、任务条目和它引用的 `PLAN.md` 章节，再动手。
2. 开工时把第 5 节状态改为“进行中”，只改自己那一行。
3. 只修改任务“文件”栏列出的路径。需要改共享契约或其他任务的文件时，先停下并报告，不自行扩大范围。
4. 先写失败用例，再实现。提交前运行第 4 节命令。
5. 完成后更新状态，并按第 9 节格式交付。验收项没有实际运行的，写“未执行”和原因，状态记为“待验证”，不能写“完成”。
6. `PLAN.md` 的假设被实测推翻时，在 `docs/decisions/` 记录证据，状态改为“阻塞”，等待维护者修订方案。不要自行选择绕过办法。

状态取值：`待办`、`进行中`、`待验证`、`阻塞`、`完成`。

## 2. 安全规则（所有任务必须遵守）

**当前开发机是日常使用的 Windows 11，只有一块物理盘，上面有系统和数据分区。** 对它误写无法挽回。

- 禁止在开发机上对任何物理盘、分区、ESP、BCD、固件启动项、`MountedDevices` 或 WinRE 配置执行写操作。包括 `diskpart`、`Clear-Disk`、`Initialize-Disk`、`Format-Volume`、`bcdboot`、`bcdedit` 写入、`reagentc` 写入。
- 破坏性测试只在隔离虚拟机的虚拟磁盘上运行，虚拟机不直通宿主物理盘。开发机上也不挂载 VHD 来代替虚拟机。
- 破坏性测试程序必须同时满足三个条件才执行，缺一即退出：环境变量 `SYSBACK_DESTRUCTIVE_TESTS=1`；检测到虚拟机；目标盘的唯一标识在测试配置的允许列表中。这套开关只存在于测试程序，不得进入 `SysBack.App` 或 `SysBack.RE`。
- 单元测试只用模拟设备和合成数据，普通权限可运行，不访问真实磁盘。
- 产品代码不得提供跳过确认的命令行参数、环境变量或配置项。
- 不提交 ADK/PE 文件、WIM、ISO、VHDX、驱动、密钥、真实设备序列号或个人路径。
- 安装系统级软件、启用 Windows 功能、重启、制作实体 U 盘、操作实体测试机，都由维护者执行或逐项批准。

## 3. 环境

2026-12-28 在开发机上只读检查的结果：

| 项 | 现状 | 需要 |
| --- | --- | --- |
| 仓库 | `main` 分支，无提交，只有文档 | T00 建立骨架 |
| .NET SDK | 9.0.318 | **缺 .NET 10 SDK** |
| Visual Studio 2022 | 已装 x64 C++ 工具 | 用于 `SysBack.Vss.Native` |
| Windows SDK | 10.0.26100.0，含 `vsbackup.h` | 可用 |
| ADK + WinPE 附加组件 | **未安装** | 10.1.26100.9457 及适用补丁，两者版本一致 |
| 虚拟机 | 未找到 Hyper-V PowerShell 命令 | 维护者选择虚拟机软件并准备 |
| 终端权限 | 普通权限 | VSS、WIM 捕获和 ADK 构建测试需要管理员终端 |

工具链固定：

- `global.json` 固定 .NET 10 SDK 的具体版本，NuGet 用中央包管理和锁文件，不用浮动版本。选用发布满 7 天的包版本。
- 测试框架用 xUnit。JSON 用 `System.Text.Json`。WMI 默认用 `Microsoft.Management.Infrastructure`，由 S2 在 PE 中确认。
- C# 启用 nullable、把警告视为错误。界面文字为简体中文，标识符、错误标识和日志键为英文。

## 4. 项目结构与共享契约

```text
SysBack.slnx
global.json  Directory.Build.props  Directory.Packages.props
src/SysBack.Core/         net10.0，无 Windows API、无 P/Invoke、无 WMI
src/SysBack.Windows/      net10.0-windows，引用 Core
src/SysBack.Vss.Native/   C++ x64 DLL，静态 CRT
src/SysBack.UI/           WinForms 共用控件，只引用 Core
src/SysBack.App/          WinForms，引用 Core、Windows、UI
src/SysBack.RE/           WinForms，引用 Core、Windows、UI，不引用 VSS
tests/SysBack.Core.Tests/
tests/SysBack.Windows.Tests/
tests/SysBack.UI.Tests/
tests/SysBack.VmTests/    破坏性测试，默认不运行
spikes/                   M0 代码，产品项目不得引用
build/pe/                 PowerShell 介质构建脚本
docs/format/              JSON Schema、字段说明、合成样本
docs/decisions/           M0 结论与设计变更
```

T00 建立下列契约的命名空间和签名，后续任务只实现。签名细节可在 T00 调整，T00 完成后变更须由维护者同意。

| 契约 | 位置 | 要点 | 实现任务 |
| --- | --- | --- | --- |
| `BackupManifest` | `Core/Manifest` | 对应 §3.2，不可变，大小用 `long` 字节 | T10 |
| `DeviceSnapshot`、`DiskInfo`、`PartitionInfo`、`VolumeInfo` | `Core/Devices` | 一次枚举的完整结果，带枚举 ID。标识不可得时为空并标明原因，不用默认值代替 | 模型 T00，填充 T12 |
| `IDeviceEnumerator` | `Core/Devices` | 只读枚举，返回 `DeviceSnapshot` | T12 |
| `OperationPlan`、`PlanStep` | `Core/Planning` | 有序写入步骤，每步带目标标识、字节区间和前置条件。计划由纯函数生成 | T11、T13 |
| `Confirmation` | `Core/Planning` | 绑定枚举 ID、备份文件身份、初始布局摘要和计划摘要，任一变化即失效 | T13 |
| `IStorageExecutor` | `Core/Execution` | 只接收已确认的计划，逐步复核并执行 | T40 |
| `IWimEngine` | `Core/Imaging` | 捕获、追加、读取信息、应用，支持进度和 `CancellationToken` | T21 |
| `ISnapshotProvider` | `Core/Imaging` | 创建快照，返回设备路径，释放时按 VSS 协议收尾 | T20 |
| `IOperationJournal` | `Core/Diagnostics` | 每步先记意图，再记结果。写入位置须在计划范围外 | T14 |
| `SysBackError` | `Core/Diagnostics` | 固定错误标识、原生错误码、阶段、处理建议 | T00、T14 |

错误标识至少包含：`DeviceIdentityChanged`、`SourceConflict`、`BootDiskConflict`、`VolumeInUse`、`InsufficientSpace`、`BackupInvalid`、`VersionUnsupported`、`UnsupportedFile`、`VssFailed`、`WimFailed`、`DriveLetterFixFailed`、`CloudSyncGuardFailed`、`RepartitionRequired`、`BootRepairRequired`、`Canceled`。

每个任务提交前运行：

```powershell
dotnet restore --locked-mode
dotnet build SysBack.slnx -c Release
dotnet test tests/SysBack.Core.Tests -c Release
dotnet test tests/SysBack.Windows.Tests -c Release
dotnet test tests/SysBack.UI.Tests -c Release
```

原生组件由 T00 确定单独的 MSBuild 命令，并写入仓库根目录的 `AGENTS.md`。需要管理员或虚拟机的测试用 xUnit `Trait` 标记，默认排除。

## 5. 任务总表

| ID | 任务 | 依赖 | 执行者 | 状态 |
| --- | --- | --- | --- | --- |
| E01 | 准备 SDK、ADK、虚拟机 | 无 | 维护者 | 待办 |
| T00 | 解决方案骨架与共享契约 | E01 的 .NET 10 SDK | agent | 完成 |
| S1 | 验证 VSS 与 WIMGAPI | T00、E01 | agent，需管理员虚拟机 | 待办 |
| S2 | 验证 PE 运行环境 | T00、E01 | agent，需 ADK 与虚拟机 | 待办 |
| S3 | 验证磁盘与引导行为 | S2 | agent，需虚拟机 | 待办 |
| S4 | 验证云文件跳过与 OneDrive 暂停 | S1、S2 | agent，维护者提供测试账号 | 待办 |
| T10 | 清单格式与读取校验 | T00 | agent | 待办 |
| T11 | 容量与分区布局计算 | T00 | agent | 待办 |
| T12 | 设备枚举与文件身份 | T00 | agent | 待办 |
| T13 | 保护规则、操作计划与确认 | T11、T12 | agent | 待办 |
| T14 | 操作记录与诊断 | T00 | agent | 待办 |
| T15 | 交互规范、文案与共用控件 | T00 | agent，维护者审阅 | 待办 |
| T20 | VSS 组件 | S1 | agent | 待办 |
| T21 | WIM 引擎 | S1 | agent | 待办 |
| T22 | 备份读取与完整校验 | T10、T12、T21 | agent | 待办 |
| T23 | 在线备份流程 | S4、T13、T14、T20、T22 | agent | 待办 |
| T24 | Windows 端备份界面 | T15、T23 | agent | 待办 |
| T30 | PE 介质构建脚本 | S2 | agent | 待办 |
| T31 | PE 程序外壳、卷访问与解锁 | T12、T14、T15、T30 | agent | 待办 |
| T40 | 存储执行器 | S3、T13、T14 | agent | 待办 |
| T32 | U 盘写入器 | T30、T40 | agent | 待办 |
| T33 | 介质制作界面 | T24、T32 | agent | 待办 |
| T41 | 盘符映射、引导与 WinRE | S3、T12、T14 | agent | 待办 |
| T45 | 云同步保护与恢复后检查 | S4、T24、T41 | agent | 待办 |
| T42 | 恢复流程 A/B | T22、T30、T40、T41、T45 | agent | 待办 |
| T43 | 离线备份 | T23、T31 | agent | 待办 |
| T44 | 恢复向导、只读演练与引导修复 | T31、T42、T43 | agent | 待办 |
| T50 | 虚拟机端到端回归 | T33、T44 | agent，需虚拟机 | 待办 |
| T51 | 实体机与易用性验收 | T50 | 维护者 | 待办 |
| T60 | 文档、CI 与发布材料 | T50 | agent，许可证由维护者定 | 待办 |

可并行的组：

1. T00 之后：S1、S2、T10、T11、T12、T14、T15。
2. S1 之后：T20、T21。S2 之后：S3、T30。S1 和 S2 都完成后：S4，它是 T23 的前置，应尽早做。
3. T13、T14 与 S3 完成后：T40、T41 可与 T22、T23 同时进行。

S1–S4 争用同一虚拟机时，各用独立的虚拟机副本或检查点。

## 6. M0：准备与技术验证

### E01 准备环境（维护者）

- 安装 .NET 10 SDK、ADK 10.1.26100.9457、同版本 WinPE 附加组件和适用补丁。
- 准备支持 UEFI、Secure Boot、vTPM、检查点和多虚拟磁盘的虚拟机软件。安装至少一台 Windows 11 x64 测试虚拟机，系统盘不小于 80 GiB，另加一块备份盘和一块空白盘，并保留干净检查点。为 S4 准备一个只含测试文件的微软账号。
- 验收：`dotnet --list-sdks` 显示 10.x；存在 `copype.cmd` 和 amd64 的 `winpe.wim`；虚拟机能从 ISO 启动。

### T00 解决方案骨架与共享契约

- 文件：仓库根配置、全部项目文件、第 4 节契约、`AGENTS.md`、`.gitignore`、`.editorconfig`。
- 建立第 4 节的项目和引用关系。加入架构测试，确保 Core 不引用 Windows 专用程序集，RE 不引用 VSS 组件。
- 第一个提交包含现有 `PLAN.md` 和 `TASKS.md`。
- `.gitignore` 覆盖 `payload/`、`*.wim`、`*.iso`、`*.vhdx`、构建产物。
- 验收：第 4 节命令全部通过；两个界面项目可发布为 win-x64 自包含目录，未启用单文件和裁剪。

### S1 验证 VSS 与 WIMGAPI

- 文件：`spikes/S1-VssWim/`、`docs/decisions/S1.md`。依据 §3.3、§3.5、§3.6。
- 在虚拟机中回答下列问题，保留命令、代码和原始结果：
  1. WIMGAPI 能否直接捕获 `\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\`。不能时，§3.6 的受控目录映射是否可用。
  2. 传入 `WIM_FLAG_NO_RP_FIX` 后，系统联接是否全部捕获，应用到另一盘符后目标是否仍为 `C:\...`。同时做不传标志的对照组。
  3. ACL、ADS、硬链接、稀疏、NTFS 压缩、CompactOS（WOF）、长路径和扩展属性是否保留。扩展属性与 DISM `/EA` 对照。
  4. 只读句柄以 `FILE_SHARE_READ` 持有 WIM 时，WIMGAPI 能否打开并应用同一文件。
  5. 回调取消后的返回码、句柄和临时文件状态。
- 验收：五项都有“成立 / 不成立 / 部分成立”的结论，以及对 T20、T21 的具体约束。

### S2 验证 PE 运行环境

- 文件：`spikes/S2-WinPE/`、`docs/decisions/S2.md`。依据 §4.2。
- 用 ADK 构建最小 PE，加入 §4.2 的组件，在虚拟机中运行自包含 .NET 10 WinForms 测试程序。
- 逐项确认：窗口、中文字体和 DPI；`Microsoft.Management.Infrastructure` 查询 `MSFT_Disk`、`MSFT_Partition`、`MSFT_Volume`；`Win32_EncryptableVolume` 解锁测试卷；WIMGAPI 加载；`X:` 可用空间和进程内存占用；固件类型与启动源注册表值；Secure Boot 开启时启动。
- 验收：列出缺失的 DLL 或组件，给出 WMI 库的最终选择、最小组件清单和建议内存。若 WinForms 不能稳定运行，标记阻塞，不自行更换界面框架。

### S3 验证磁盘与引导行为

- 文件：`spikes/S3-DiskBoot/`、`docs/decisions/S3.md`。依据 §5.3、§5.4、§5.6。
- 在 PE 虚拟机中确认：
  1. `MSFT_Disk.Clear`、`Initialize` 后是否自动创建 MSR，以及删除重建是否可靠。
  2. 指定 `Offset`、`Size` 建分区时的实际落点，512e 与 4Kn 各测一次。
  3. 对已解锁和锁定的 BitLocker 卷执行 `MSFT_Volume.Format` 后的加密状态。
  4. `bcdboot /s S: /f UEFI` 是否写入 `\EFI\Boot\bootx64.efi`，以及对已有启动项的影响。`/bootex` 的适用条件。
  5. 模式 B 换用新分区 GUID 后，不修正与按 §5.4 修正 `MountedDevices` 的启动对照。旧盘在位和移除各测一次。
  6. 100 MiB ESP 上 `bcdboot` 实际需要的空间，用于校准 §5.3 的余量。
  7. `reagentc /setreimage` 与 `/enable /osguid` 离线执行后，首次启动时的 WinRE 状态。
- 验收：七项均有结论；修正盘符映射后的系统能从新盘冷启动并登录。

### S4 验证云文件跳过与 OneDrive 暂停

- 文件：`spikes/S4-CloudFiles/`、`docs/decisions/S4.md`。依据 §3.5。
- 使用专用测试账号和虚拟机，不使用任何人的真实 OneDrive。账号由维护者登录，凭据不写入仓库或日志。
- 确认：
  1. 从快照捕获时，能否区分未下载、已下载和始终保留的文件，通过 WIMGAPI 回调只跳过第一类，且不触发下载。
  2. 未填充的云目录如何识别和跳过。
  3. 离线设置 `DisableFileSyncNGSC` 后，首次启动时 OneDrive 是否完全不同步。
  4. 不设置时，备份后新增的云端文件和被跳过的文件是否会被删除（对照组）。
  5. 取消旧链接、解除限制、重新登录的安全顺序，确认云端文件不减少。
- 验收：五项均有结论，并给出 T45 的操作顺序。第 3 或第 5 项不成立时标记阻塞。

**关口 G0**：维护者审阅 S1–S4 结论，必要时修订 `PLAN.md`。相应结论未获认可前，不开始依赖它的任务。

## 7. M1–M4：实现

### T10 清单格式与读取校验

- 文件：`Core/Manifest/`、`docs/format/`、对应测试。依据 §3.2。
- 实现序列化、严格读取、跨字段校验、JSON Schema 和合成样本。WIM XML 描述的解析也在此处，禁用 DTD 和外部实体。
- 验收用例：正常样本往返一致；重复键、重复角色或索引、数值溢出、超长字段、超深嵌套、未知主版本、`minReaderVersion` 过高、image 1 不是 `windows`、哈希格式错误，全部拒绝并返回对应错误标识。

### T11 容量与分区布局计算

- 文件：`Core/Planning/Layout/`、对应测试。依据 §5.2、§5.3、§4.4 第 3 项。
- 纯函数：模式 A 选定分区检查、模式 B 整盘布局、U 盘布局。全部使用字节和溢出检查。
- 新建 ESP 与复用 ESP 用不同规则。复用规则接收文件大小列表和簇大小，不看总容量。
- 验收用例：512n、512e、4Kn；空间恰好够和差一个对齐单位；100 MiB ESP 空间充足与不足；有无 WinRE；溢出；U 盘内容超过 1 GiB；单文件达到 4 GiB。相同输入得到相同结果，分区不重叠且都在 GPT 可用区内。

### T12 设备枚举与文件身份

- 文件：`Windows/Devices/`、`Windows/Files/`、对应测试。依据 §5.1、§3.3 第 1 项。
- 枚举物理盘、分区、卷（含无盘符卷）。从句柄取得最终路径、文件 ID 和卷区间。提供总线类型、BitLocker 状态、动态磁盘、存储空间、虚拟盘、只读和离线标记。
- 普通权限拿不到的字段返回“未知”和原因。只读实现，不分配盘符，按需挂载由 T31 完成。
- 验收：在开发机普通权限下只读枚举成功；模拟数据覆盖序列号为空或重复、跨盘卷、挂载点、盘号复用；测试输出不含完整序列号。

### T13 保护规则、操作计划与确认

- 文件：`Core/Planning/`（不含 `Layout/`）、对应测试。依据 §5.1 冲突表、§5.5、§4.4。
- 输入设备快照、备份位置、启动源和用户选择，输出 `OperationPlan` 或拒绝原因。预览和执行使用同一套规则。
- 验收用例：§5.1 冲突表的每一行；动态磁盘和存储空间；启动源不明；无可靠标识；多个 ESP；无法识别的卷（A 中非目标分区放行、A 中目标分区返回 `RepartitionRequired`、B 须有逐分区确认）；备份在同盘保留分区时 A 通过、B 拒绝；热插拔或重扫后确认失效。

### T14 操作记录与诊断

- 文件：`Core/Diagnostics/`、`Windows/Diagnostics/`、对应测试。依据 §5.7、§6.5、§7、§9.3。
- 实现操作记录、错误标识、日志脱敏、诊断包预览导出，以及日志不可写时转为内存与屏幕。
- 验收：意图记录先于操作落盘；拒绝写入计划范围内的位置；恢复密钥、密码、用户名、主机名和完整序列号不出现在日志和诊断包中。

### T15 交互规范、文案与共用控件

- 文件：`docs/ux/`、`Core/Text/`、`src/SysBack.UI/`、`tests/SysBack.UI.Tests/`。依据 §1.5。
- 先写两套界面的页面流程、每页线框图、按钮、默认焦点、错误文案和术语对照，**经维护者审阅后**再实现控件。
- `SysBack.UI` 提供向导框架、磁盘条形图、备份卡片、推荐方案卡片、进度页、4 位数字确认、恢复密钥输入和错误页。控件不访问设备，App 与 RE 共用。
- 每个错误标识都有“发生了什么、硬盘是否被改动、下一步”的文案，用测试检查没有遗漏。
- 验收：控件能仅用键盘操作；在 1024×768、100% 和 200% 缩放下无截断；主界面文案不含 ESP、WinRE、GPT、VSS、WIM 等术语；不使用 Shell 文件对话框；状态不只靠颜色表达。

### T20 VSS 组件

- 文件：`src/SysBack.Vss.Native/`、`Windows/Snapshots/`、对应测试。依据 §3.3 第 4、6 项和 S1。
- C ABI 只暴露不透明句柄、快照信息、写入器状态、取消和释放。异常不跨越 ABI，返回 HRESULT 和阶段。
- 验收（虚拟机、管理员）：成功路径执行 `BackupComplete` 并检查写入器；写入器失败、取消、超时均正确中止；结束后本任务快照消失，预先存在的其他快照仍在。

### T21 WIM 引擎

- 文件：`Windows/Imaging/`、对应测试。依据 §3.5、§3.6 和 S1。
- 按绝对路径加载系统 `wimgapi.dll`。捕获和应用都传 `WIM_FLAG_NO_RP_FIX`，应用传 `WIM_FLAG_VERIFY`。启用所需特权，回调按相对路径执行排除策略，读取失败不静默跳过。
- 回调委托在原生调用期间保持存活，回调内的异常不穿过原生边界。
- 验收（虚拟机）：测试目录树捕获再应用后，内容、ACL、ADS、硬链接和联接目标一致；取消可返回；文件不可读时操作失败并给出路径；用 DISM 能读取生成的映像信息。

### T22 备份读取与完整校验

- 文件：`Windows/Backups/`、对应测试。依据 §3.1、§5.5 第 1 项。
- 列表快速检查与完整校验分开。完整校验返回持有只读句柄的 `VerifiedBackup`，恢复过程只接收此类型。
- 实现备份删除：核实身份、列出文件、不跟随重解析点、不删无关文件。
- 验收用例：缺 JSON、名称不匹配、索引错配、WIM 中段改动、长度不符、`.partial` 目录、校验后尝试替换文件，全部拒绝或阻止。目录移动或改名后仍能识别。

### T23 在线备份流程

- 文件：`Windows/Backup/`、对应测试。依据 §3.1、§3.3。
- 串联预检、快照、捕获、追加、哈希、清单、发布和清理。预检遇到 EFS 文件停止，遇到未下载的云文件则统计并跳过。另包含空间估算和防睡眠。
- 验收（虚拟机）：运行中的 Windows 能生成可完整校验的备份；有未下载的云文件时备份成功且不触发下载，跳过数量和列表准确；快照创建后的修改不进入备份；空间耗尽、拔除目标盘、取消、强制结束进程后没有可被识别为有效的半成品；备份到源卷或其挂载点别名被拒绝。

### T24 Windows 端备份界面

- 文件：`src/SysBack.App/`（不含 `Media/`、`PostRestore/`）。依据 §1.4、§1.5、§2.1、§3.3 和 T15。
- 三入口首页、备份向导、备份列表、完整校验、删除、提升重启。按 §1.5 推荐备份位置。显示快照时间、缺失内容、同盘风险，并单独展示“救援介质尚未验证”。
- 验收：普通权限启动能浏览备份；提升后重新选择和确认；长操作不阻塞界面；所有拒绝都显示冲突对象、原因和下一步。

### T30 PE 介质构建脚本

- 文件：`build/pe/`。依据 §4.1–§4.3 和 S2。
- 检测 ADK 版本，用 `copype` 建工作副本，加入组件、语言、字体、RE 程序、可选驱动和暂存空间设置，把“恢复后检查”程序目录放到介质上（目录由参数传入，T45 完成前可为空），生成参考 ISO、文件树和 `payload.json`。支持 `/bootex`。
- 失败时只卸载本次挂载并丢弃更改，不清理其他 DISM 挂载。
- 验收：干净目录可重复构建；ISO 在 Secure Boot 虚拟机启动到 RE；ADK 与附加组件版本不一致、文件达到 4 GiB、BCD 含构建机盘符时构建失败。

### T31 PE 程序外壳、卷访问与解锁

- 文件：`src/SysBack.RE/Shell/`、`src/SysBack.RE/Program.cs`、`Windows/Volumes/`。依据 §5.1 第 1、2 项、§4.2。
- 环境检查、启动源判定、按需挂载、BitLocker 解锁、自绘卷与目录浏览控件、`drvload` 和诊断入口。
- 验收（PE 虚拟机）：能选择中文路径；能用密码和恢复密钥解锁；退出只移除本次创建的挂载；启动源不明时写入功能不可用；在普通 Windows 中运行时拒绝恢复。

### T40 存储执行器

- 文件：`Windows/Storage/`、对应测试。依据 §5.6 和 S3。
- 实现 `IStorageExecutor`，支持模式 A 格式化、缺 ESP 时新建、模式 B 清盘建 GPT、U 盘 MBR 布局。
- 每步执行前按标识重新读取对象并比对前置条件，执行后比对结果。处理自动创建的 MSR。只使用 Storage WMI，不退回按盘号执行的脚本。
- 验收：模拟提供程序覆盖每一步失败、占用、对象消失和标识变化，且失败后没有后续写调用；虚拟机中 A 执行前后，其他分区的 GUID、偏移、大小、属性和文件哈希不变。

### T32 U 盘写入器

- 文件：`Windows/Media/`、对应测试。依据 §4.4。
- 校验 payload、检查候选盘全部卷、生成计划、调用执行器、复制、刷新并回读哈希。
- 验收：虚拟机用可移除虚拟盘或模拟设备覆盖拒绝路径；含备份、锁定卷、系统文件、程序或 payload 的盘均在清盘前拒绝；清单含绝对路径、`..` 或重解析点时拒绝；回读不符时不显示成功。实体 U 盘由 T51 验证。

### T33 介质制作界面

- 文件：`src/SysBack.App/Media/` 和主界面入口。依据 §1.4、§1.5、§4.1、§4.4。
- 检测 ADK，缺失时按 §4.1 征得同意后下载、验签和安装，再调用构建脚本。支持导入 payload、选择和确认 U 盘、显示结果、现在试启动、打印恢复说明。默认不选任何设备。
- 验收：在没有 ADK 的虚拟机上，用户只需同意和点击“下一步”即可完成介质；签名不符或下载中断时不运行安装程序；无 ADK 时也能导入已有 payload；候选设备变化后需重新确认；失败时说明 U 盘已被改动到哪一步。

### T41 盘符映射、引导与 WinRE

- 文件：`Windows/Boot/`、对应测试。依据 §5.4 和 S3。
- 实现离线盘符映射修正、ESP 留档、`bcdboot` 调用、BCD 检查、默认启动路径检查和 WinRE 配置。外部程序用系统绝对路径和参数数组，判断结果依据退出码与实际文件，不解析本地化文本。
- 盘符映射的二进制编码为独立纯函数，长度固定 24 字节。
- 验收：编码用例通过；配置单元在任何失败路径都会卸载；BCD 指向 PE 或其他盘时报错；A 保留既有其他启动项和恢复分区；B 的 WinRE 能实际进入。

### T45 云同步保护与恢复后检查

- 文件：`Windows/CloudSync/`、`src/SysBack.App/PostRestore/`、对应测试。依据 §3.5 和 S4。
- 复用 T41 的离线配置单元加载。检测映像中的 OneDrive，设置暂停策略并记录原值，把“恢复后检查”程序和公共桌面入口放入目标系统。
- “恢复后检查”显示启动、盘符、WinRE、BitLocker 和 OneDrive 状态，引导用户完成 S4 确认的重新链接步骤。解除限制只能由用户点击，并还原原值。
- 验收：原值不存在、为 0、为 1 三种情况均正确处理；写入失败时完成页明确提示断网；使用测试账号验证恢复并重新链接后，云端文件没有减少。

### T42 恢复流程 A/B

- 文件：`Windows/Restore/`、对应测试。依据 §5.2–§5.7。
- 顺序固定：完整校验 → 计划 → 确认 → 复核 → 分区或格式化 → 应用 → 核对联接与盘符 → 云同步保护 → 引导 → WinRE → 自检。只接受 `VerifiedBackup` 和有效的 `Confirmation`。
- 验收（虚拟机）：A 保留同盘数据分区；B 恢复到更大、等大和更小但足够的空白盘；两者移除介质后冷启动并登录；写入前的任何失败都使目标盘逐字节不变；应用或引导失败时不报告成功，重进 PE 可看到停在哪一步。

### T43 离线备份

- 文件：`Windows/OfflineBackup/`、对应测试。依据 §3.4。
- 复用 T23 的捕获、校验和发布步骤，不复制代码。`windowsDriveLetter` 取自离线注册表。
- 验收（PE 虚拟机）：生成的备份能由 T42 恢复；休眠、快速启动未完全关机或有待修复错误的卷被拒绝；不把 PE 自身列为来源；清单标记 `offline`。

### T44 恢复向导、只读演练与引导修复

- 文件：`src/SysBack.RE/`（不含 `Shell/`）。依据 §1.4 第 3 项、§1.5、§5.1、T15、§5.5、§5.7。
- 首页为“恢复这台电脑”“先检查，不改动硬盘”“更多工具”，离线备份和引导修复放在“更多工具”。仅在唯一匹配时显示推荐方案。
- 确认页列出全部受影响分区。A 用勾选确认，B 另输入屏幕上的 4 位数字。目标分区无法解锁或识别时，说明需要重新分区，由用户选择返回解锁或改用 B。
- 演练在构造时不注入 `IStorageExecutor` 或引导写入服务。
- 验收：测试证明演练没有写入调用；磁盘和分区无默认选择，推荐方案须点击才生效；备份不能唯一匹配时不显示推荐；全程可仅用键盘；完成页显示“恢复写入完成，待首次启动确认”；引导修复能修好被删除的 BCD。

## 8. M5–M6：验收与发布

### T50 虚拟机端到端回归

- 文件：`tests/SysBack.VmTests/`、`docs/testing/`。依据 §8 的 M5 矩阵和附录 B。
- 为矩阵每一行分配用例编号，标明自动、手动或需实体机。先运行拒绝用例，再运行写入用例。每个用例从干净检查点开始。
- 必须包含：100 MiB ESP 的模式 A、更换分区 GUID 后的登录、系统联接目标、WIM 损坏、各阶段断电、误选备份盘或启动盘。
- 验收：所有虚拟机可执行的用例都有附录 B 格式的记录。出现误写、漏报丢失、校验失败仍可写盘或无法冷启动时，新建修复任务，T50 不能完成。

### T51 实体机与易用性验收（维护者）

- 依据 §8 的 M6。用可丢弃磁盘和专用测试机验证实体 U 盘启动、NVMe、SATA、VMD/RAID、512e、4Kn、Secure Boot 证书组合和拔除旧盘后的冷启动。
- 按 §8 的 M6 组织至少 5 名初级用户测试，记录卡住和误解的页面，新建修复任务后重测。
- 未测试的组合标为“待验证”，不能写成支持。

### T60 文档、CI 与发布材料

- 文件：`docs/`（不含 `decisions/`、`format/`、`testing/`）、`.github/`、`README.md`、`LICENSE` 等。依据 §9。
- 用户手册、恢复手册、兼容性表、构建说明、第三方声明、变更记录、安全报告方式。CI 只运行模拟测试和构建。
- 许可证、签名证书、代码托管位置由维护者决定，agent 不代为选择。
- 验收：干净环境可按文档构建；发布包扫描不到微软 PE 文件、未许可驱动、私钥或个人数据；手册写明云文件、EFS、扩展属性和跨机型限制。

## 9. 交付格式

每个任务完成时提交以下内容：

```text
任务：Txx
状态：完成 / 待验证 / 阻塞
改动：文件与主要行为
测试：命令、环境、通过与失败数量
未执行：验收项与原因
偏差：与 PLAN.md 或共享契约不一致之处，没有则写“无”
后续影响：会影响哪些任务
```

## 10. 维护者决定

2026-12-28 已确认，执行时不再询问：

| 事项 | 决定 |
| --- | --- |
| 未下载的 OneDrive 等云文件 | 跳过并继续备份，告知数量。恢复后默认暂停 OneDrive，由用户确认后恢复 |
| 目标盘有无法解锁或识别的分区 | 提示用户需要重新分区，单独确认后可用模式 B 清空 |
| 任一 VSS 写入器失败 | 停止在线备份，提示离线备份 |
| 目标用户 | 初级用户能独立完成，遵守 §1.5 |

T60 前仍需确定：开源许可证、正式名称、签名证书。
