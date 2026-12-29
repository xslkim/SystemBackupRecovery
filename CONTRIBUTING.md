# 贡献指南（Contributing to SysBack）

感谢您关注并参与 SysBack 的开发与改进！由于系统备份与恢复工具直接涉及用户的操作系统引导和磁盘分区数据，任何细微缺陷都可能造成严重的数据损失。提交代码或文档前，请务必阅读并遵守以下工程与安全规范。

---

## 1. 设计基线与开发前必读

动手修改代码前，请先阅读仓库根目录下的三份权威文档：

1. **[AGENTS.md](AGENTS.md)**：宿主机最高安全红线、固定工具链与构建测试命令；
2. **[PLAN.md](PLAN.md)**：项目架构设计基线、威胁模型、存储与引导规则（如与任务文档存在细节冲突，以 `PLAN.md` 为准）；
3. **[TASKS.md](TASKS.md)**：模块职责边界、共享契约表与验收标准。

---

## 2. 开发机安全红线（零容忍）

1. **严禁在日常开发宿主机上执行任何破坏性磁盘、分区或引导写操作**（严禁在宿主机运行磁盘清理、重新分区、格式化、修改 ESP/BCD/固件 NVRAM/`MountedDevices`/WinRE 配置的命令或测试）。
2. **所有普通单元测试必须只使用内存模拟设备与合成数据**，在普通非管理员权限下即可通过，不得访问真实物理磁盘。
3. **破坏性集成测试仅允许在隔离虚拟机的虚拟磁盘上运行**，且必须同时满足三道门槛（`SYSBACK_DESTRUCTIVE_TESTS=1`、运行环境确认为虚拟机、目标虚拟盘唯一标识命中显式允许列表）。**严禁将任何跳过确认的测试开关、环境变量或静默参数带入正式产品程序（`SysBack.App`、`SysBack.RE`、`SysBack.Core`、`SysBack.Windows`、`SysBack.UI`）**。
4. **严禁提交禁止入库的文件**：绝不向 Git 提交 `.local/`、`payload/`、`*.wim`、`*.iso`、`*.vhdx`、`*.vmdk`、ADK/PE 文件、第三方驱动、私钥/证书、真实硬件序列号或包含个人隐私路径的日志。

---

## 3. 架构与编码规范

- **固定工具链**：
  - `.NET SDK 10.0.405`（由 `global.json` 锁定，`rollForward: disable`）；
  - 开启 `Nullable=enable`、`ImplicitUsings=enable`、`TreatWarningsAsErrors=true`（零警告编译）；
  - NuGet 依赖由 `Directory.Packages.props` 中央固定版本管理，每个项目维护 `packages.lock.json`，**禁止使用浮动版本**。引入新依赖前须先在 Issue 中讨论，且仅限发布满 7 天以上的成熟稳定版。
- **分层隔离硬约束（由自动化架构测试守护）**：
  - `SysBack.Core`：纯平台无关领域模型、清单校验、容量布局纯函数与保护规则，**不得引用任何 Windows 专用程序集、不得包含 P/Invoke 或 WMI 调用**；
  - `SysBack.RE`：WinPE 救援端程序，**不得引用任何 VSS 组件或 `SysBack.Vss.Native.dll`**；其中“先检查，不改动硬盘”只读演练模块**不得注入任何磁盘或引导写入服务**。
- **语言与交互约定**：
  - 面向用户的界面文字、错误说明与文档统一使用**简体中文**，遵循 [docs/ux/README.md](docs/ux/README.md) 的初级用户零黑话规范；
  - 代码标识符、固定错误标识（`SysBackErrorCode`）与结构化日志键名统一使用**英文**。
- **测试驱动开发（TDD）**：
  - 新增功能或修复缺陷时，**先编写能够复现问题或验证需求的失败测试**，再编写实现代码；
  - 每个模块须覆盖正常路径、边界容量/扇区条件、设备冲突拦截与 I/O 失败路径。

---

## 4. 提交 Pull Request 前必须通过的本地检查

在提交 PR 前，请在本地完整运行以下构建与测试命令并确保 **0 错误、0 警告、全部测试通过**：

```powershell
# 如修改了原生 VSS 组件，先用 VS 2022 C++ 工具链构建 x64 Release：
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" `
    -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
& $msbuild src\SysBack.Vss.Native\SysBack.Vss.Native.vcxproj /p:Configuration=Release /p:Platform=x64

# 必跑五条标准检查命令：
dotnet restore --locked-mode
dotnet build SysBack.slnx -c Release
dotnet test tests/SysBack.Core.Tests -c Release
dotnet test tests/SysBack.Windows.Tests -c Release
dotnet test tests/SysBack.UI.Tests -c Release
```

> **公共 CI 说明**：GitHub Actions 公共 CI 仅在无凭据环境中编译代码、运行上述三套模拟设备单元测试并核查发布包排他规则，绝不向外部 PR 开放代码签名凭据或物理磁盘测试环境。涉及磁盘与引导改动的 PR，由维护者在隔离虚拟机验证环境复核通过后方可合并。
