# SysBack v1 交互规范、文案基线与共用控件规格（T15 审阅稿）

> 状态：待维护者审阅（审阅通过后实现 `src/SysBack.Core/Text/` 与 `src/SysBack.UI/`）  
> 设计依据：`PLAN.md` §1.4、§1.5、§3.5、§4.1、§4.2、§5.1、§5.5、§5.7；`TASKS.md` T15

本目录包含 SysBack v1 两套图形界面（Windows 端 `SysBack.App` 与救援环境端 `SysBack.RE`）及“恢复后检查”入口的完整交互规范：

1. [README.md](README.md)：全局交互原则、可达性与缩放基线、术语对照表、共用控件规格
2. [app-flows-and-wireframes.md](app-flows-and-wireframes.md)：Windows 端（备份、制作救援 U 盘、备份管理、恢复后检查）页面流程与每页线框图
3. [re-flows-and-wireframes.md](re-flows-and-wireframes.md)：救援环境端（恢复向导、只读演练、更多工具、中断记录提示）页面流程与每页线框图
4. [error-catalog.md](error-catalog.md)：全部 14 个 `SysBackErrorId` 的三段式错误文案与可点击下一步动作

---

## 1. 核心交互铁律

1. **初级用户零门槛**：每页只做一个决定。主界面全部采用日常简体中文表达，**严禁**在主界面标题、正文、卡片、按钮或提示横幅中直接出现 `ESP`、`WinRE`、`GPT`、`MBR`、`VSS`、`WIM`、`BCD`、`ADK`、`WinPE`、`PE`、`LZX`、`SHA-256`、`GUID`、`EFS`、`MountedDevices` 等专业缩写；技术标识与原生错误码统一收纳在默认折叠的**“详细信息”**区域内。
2. **绝不猜测、绝不预选高危目标**：
   - 制作救援 U 盘时，候选 U 盘列表**默认不选中任何设备**。
   - 恢复系统时，目标硬盘、恢复方式和目标分区**默认不预先选中**。仅当备份中的原硬盘、Windows 分区与启动分区在当前电脑上均能**唯一匹配**时，展示“推荐方案”卡片，但仍须用户主动点击或按空格键选择后“下一步”才可用；无法唯一匹配时直接进入手动选择。
3. **防误触默认焦点**：
   - 凡涉及写盘、格式化、清空整盘、删除备份或立即重启的确认页/弹窗，**默认键盘焦点（`ActiveControl`）固定在“取消”或“上一步 / 返回”按钮**。不设置指向破坏性按钮的 `AcceptButton`，确保连续按 `Enter` 绝不会触发写盘。
   - 写盘正式开始后，立即移除/隐藏“上一步”按钮，防止用户误以为可无损回退。
   - 救援环境中没有中文输入法，**任何确认环节不得要求用户输入中文、盘符或长序列号**；高危整盘操作统一采用紧邻目标硬盘信息的 **4 位随机纯数字**输入确认。
4. **纯键盘可达与高分屏/低分屏自适应**：
   - 救援环境可能缺少触摸板或鼠标驱动，全部控件必须仅凭 `Tab`、`Shift+Tab`、方向键、`Space`、`Enter`、`Esc` 和 `Alt+<字母>` 助记键完成操作。焦点框须具备至少 `2 px` 高对比度外框。
   - 窗口最小逻辑客户区按 `1024×768` 设计，同时支持 `100%`（96 DPI）与 `200%`（192 DPI，`AutoScaleMode.Dpi`）缩放：外层页面内容区统一启用纵向自适应滚动容器（单列流式卡片 + `TableLayoutPanel` / `FlowLayoutPanel`，禁止固定像素高度截断多行中文文本），底部操作栏固定停靠（`DockStyle.Bottom`），确保 `1024×768 @ 200%` 下标题、磁盘图、输入框与底部按钮均完整可达、零截断。
5. **非颜色唯一编码**：
   - 磁盘条形图与状态徽章必须同时采用**“图案纹理 + 图标符号 + 中文文字标签”**三重表达，色觉障碍或低对比度屏幕下仍可一眼区分：
     - `[✕ 斜线填充] 将被清空`
     - `[↻ 点阵填充] 将被更新`
     - `[✓ 纯白实框] 保持不变`
     - `[? 虚线边框] 无法查看内容`
6. **禁用系统 Shell 文件对话框**：
   - 救援环境缺少 Explorer Shell 组件，App 与 RE 统一使用 `SysBack.UI` 自绘的卷与文件夹浏览控件（支持浏览和点选已有的中文文件夹路径，不依赖系统 `OpenFileDialog` / `FolderBrowserDialog`）。
7. **权限提升边界**：
   - `SysBack.App` 默认以普通权限启动（可直接浏览已有备份）。点击“备份这台电脑”、“制作救援 U 盘”或管理页内的写操作时，通过 UAC 启动提升实例，**命令行仅传递任务类型枚举**（如 `--task backup` / `--task media`），绝不传递盘号、路径或已确认标记；提升后的实例必须重新枚举设备并由用户在界面内完成选择和确认。

---

## 2. 术语对照表（主界面文案 vs 折叠“详细信息”）

单元测试将扫描主界面所有公开文案资源，确保下列左侧禁用词绝不出现在主界面可见文本中：

| 内部/技术术语（主界面禁用） | 主界面标准简体中文说法 | 折叠“详细信息”中可附注的技术说明 |
| --- | --- | --- |
| `Mode A` / 模式 A | **只恢复 Windows（保留其他分区）** | `RestoreModeA`（格式化选定 Windows 分区并更新选定启动分区） |
| `Mode B` / 模式 B | **清空整块硬盘并恢复** | `RestoreModeB`（清空目标物理盘并重建分区表） |
| `ESP` / EFI 系统分区 | **启动分区** | `EFI System Partition (FAT32)` |
| `WinRE` / 恢复环境分区 | **Windows 自带的恢复功能** | `Windows Recovery Environment (winre.wim)` |
| `MSR` | **系统保留小分区** | `Microsoft Reserved Partition (16 MiB)` |
| `GPT` / `MBR` | **新版分区格式** / **旧版分区格式** | `GPT` / `MBR` 分区表样式 |
| `UEFI` / `Legacy BIOS` | **新版电脑启动方式** / **旧式传统启动方式** | `UEFI` / `Legacy BIOS` 固件启动模式 |
| `VSS` / 卷影复制 | **系统运行中快照** | `Volume Shadow Copy Service (VSS_BT_COPY)` |
| `WIM` / `WIMGAPI` / `LZX` | **系统备份文件** | `WIM archive (LZX compression)` |
| `SHA-256` / 哈希摘要 | **文件完整性校验** | `SHA-256 digest` |
| `BCD` / `bcdboot` | **电脑启动配置** | `Boot Configuration Data (BCD)` |
| `ADK` / `WinPE` / `PE` | **微软启动工具** / **救援环境** | `Windows ADK & WinPE amd64` |
| `payload` / `payload.json` | **救援启动文件目录** | `Verified WinPE payload tree` |
| `BitLocker`（锁定时） | **硬盘加密（需输入恢复密钥或密码解锁）** | `BitLocker Drive Encryption`（允许出现“BitLocker 恢复密钥”这一微软用户端标准名称） |
| `EFS` | **Windows 单文件加密** | `Encrypting File System (FILE_ATTRIBUTE_ENCRYPTED)` |
| `MountedDevices` | **系统盘符记录（如 C 盘位置）** | `SYSTEM\MountedDevices` |
| `drvload` | **加载硬盘驱动** | `WinPE drvload (.inf)` |

> 注：由于微软账号页面与 Windows 系统提示本身使用“BitLocker 恢复密钥”和“Windows”名称，主界面在引导用户查找 48 位恢复密钥时保留“BitLocker 恢复密钥”字样，便于用户与 `https://aka.ms/myrecoverykey` 页面一一对应。

---

## 3. `SysBack.UI` 共用控件规格（仅引用 `SysBack.Core`，不访问任何设备）

所有控件均由纯数据 ViewModel 驱动，通过事件向宿主窗体回传用户意图：

| 控件类名（规划） | 用途与交互约束 |
| --- | --- |
| `WizardShellControl` | 统一页眉（当前任务名 + 步骤指示）、自适应纵向滚动内容区、固定底栏（左侧`取消(&C)`，右侧`上一步(&B)`与`下一步(&N)`）。提供 `LockNavigationDuringWrite()` 方法一键隐藏“上一步”并调整焦点。 |
| `DiskLayoutBarControl` | 绘制单块硬盘型号、总容量、连接方式（如“外置 USB 硬盘”/“内置硬盘”）及各分区比例条形图。内置斜纹/点阵/实框/虚线四种非颜色图案画刷、图例以及每个分区的标签（如`C: Windows 系统 · 100 GB · [↻ 将被更新]`、`D: 个人资料 · 400 GB · [✓ 保持不变]`）。支持键盘方向键逐段查看完整分区信息。 |
| `BackupSummaryCardControl` | 展示单个备份的日期时间、Windows 版本、备份文件大小、所在硬盘名称、完整性校验徽章（`[✓ 已校验]` / `[! 待完整检查]`）及用户备注。支持键盘聚焦、`Space`/`Enter` 选中。 |
| `RecommendationCardControl` | 恢复向导专用的“推荐方案”可选卡片，带有清晰说明“已确认这是备份原来的那块硬盘，可只恢复 Windows 并保留其他分区”。**初始化固定为未选中状态**，必须经点击或按 `Space` 激活。 |
| `FourDigitConfirmControl` | 紧邻目标硬盘摘要卡片展示大号高对比度 4 位随机数字（如 `8 4 2 7`），配单行纯数字输入框（仅接受 `0–9` 键，最多 4 位，不依赖输入法，粘贴非数字自动过滤），匹配前主确认按钮保持禁用。 |
| `RecoveryKeyInputControl` | BitLocker 48 位恢复密钥专用输入控件：展示密钥 ID 前 8 位及 `https://aka.ms/myrecoverykey` 查找说明；8 个 6 位数字输入框（或单框自动按 `XXXXXX-XXXXXX-...` 分组），输入满 6 位自动跳下一组，支持退格跨组回退，逐组校验位数与整除 11 校验规则（微软恢复密钥每组 6 位数值必为 11 的倍数），错误组即时以图标+文字提示“第 N 组数字有误，请核对”。另提供切换“使用解锁密码”页签。 |
| `VolumeDirectoryBrowserControl` | 自绘的硬盘分区与文件夹树形/列表选择器（替代系统文件对话框）：左侧/上方列出可用硬盘与分区（含容量、剩余空间、是否推荐），右侧列出已有文件夹（完整支持中文目录名展示与键盘上下键、`Enter` 进入子目录、`Backspace` 返回上级），并允许使用 ASCII/数字默认备份目录名创建新子目录。 |
| `OperationProgressControl` | 展示阶段步骤列表（`[✓]` 已完成、`[●]` 进行中、`[ ]` 等待中）、进度条、百分比与剩余时间估算（无法估算时显示“正在处理大量文件，仍在进行中…”）、防断电/防拔盘横幅（笔记本未接通电源时置顶强提醒），以及日志降级到内存时的常驻提示条。 |
| `StructuredErrorControl` | 严格绑定三段式错误模型（标题 →“发生了什么”→“硬盘有没有被改动”→“现在该做什么”），底部提供主处理按钮、返回/取消按钮（默认焦点）以及默认折叠的`显示详细信息(&D)`面板（含脱敏诊断信息预览与导出入口）。 |
