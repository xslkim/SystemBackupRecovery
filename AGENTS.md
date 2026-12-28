# AGENTS.md — SysBack 仓库开发说明

本仓库是 SysBack v1（Windows 10/11 x64 系统备份与恢复工具）的实现。开始任何任务前先读：

- `PLAN.md`：设计基线（权威依据）
- `TASKS.md`：任务拆分、依赖、共享契约与验收

两者冲突时以 `PLAN.md` 为准，并在任务结果中报告冲突。

## 安全规则（必须遵守）

- 开发机是日常使用的 Windows 11，只有一块物理盘。禁止对任何物理盘、分区、ESP、BCD、固件启动项、`MountedDevices`、WinRE 配置执行写操作；禁止 `diskpart`、`Clear-Disk`、`Initialize-Disk`、`Format-Volume`、`bcdboot`、`bcdedit` 写入、`reagentc` 写入。
- 破坏性测试只在隔离虚拟机的虚拟磁盘上运行，且必须同时满足 `TASKS.md` 第 2 节的三个条件（`SYSBACK_DESTRUCTIVE_TESTS=1`、检测到虚拟机、目标盘唯一标识在允许列表中）。该开关不得进入 `SysBack.App` 或 `SysBack.RE`。
- 单元测试只用模拟设备和合成数据，普通权限可运行，不访问真实磁盘。
- 产品代码不得提供跳过确认的命令行参数、环境变量或配置项。
- 不提交 ADK/PE 文件、WIM、ISO、VHDX、驱动、密钥、真实设备序列号或个人路径、构建产物。

## 工具链与约定

- `global.json` 固定 .NET SDK `10.0.405`（`rollForward: disable`），并启用 `Microsoft.Testing.Platform` 测试运行器（xUnit v3 4.x）。
- `Directory.Build.props`：C# `net10.0` / `net10.0-windows`，`Nullable=enable`、`ImplicitUsings=enable`、`TreatWarningsAsErrors=true`，固定 `RuntimeIdentifier=win-x64`，每个项目生成 `packages.lock.json`。
- `Directory.Packages.props`：NuGet 中央包管理，版本固定，不使用浮动版本；新包须为发布满 7 天以上的稳定版。
- JSON 使用 `System.Text.Json`；测试使用 xUnit（`xunit.v3`）。
- 界面文字为简体中文；标识符、错误标识和日志键为英文。
- 需要管理员或虚拟机的测试用 xUnit `Trait` 标记；`tests/SysBack.VmTests` 中的破坏性测试标记 `Category=Destructive` 且 `[Fact(Explicit = true)]`，默认不运行。
- 架构约束：`SysBack.Core` 不引用 Windows 专用程序集、无 P/Invoke/WMI；`SysBack.RE` 不引用 VSS 组件。对应测试在 `tests/SysBack.Core.Tests` 与 `tests/SysBack.UI.Tests`。
- 共享契约位于 `src/SysBack.Core/` 的 `Manifest`、`Devices`、`Planning`、`Execution`、`Imaging`、`Diagnostics`；T00 完成后修改须经维护者同意。

## 构建与测试（每个任务提交前必须运行）

```powershell
dotnet restore --locked-mode
dotnet build SysBack.slnx -c Release
dotnet test tests/SysBack.Core.Tests -c Release
dotnet test tests/SysBack.Windows.Tests -c Release
dotnet test tests/SysBack.UI.Tests -c Release
```

## 原生组件 `SysBack.Vss.Native`（单独构建）

`SysBack.Vss.Native` 是 C++ x64 DLL（静态 CRT），不在 `SysBack.slnx` 中（`dotnet build` 无法构建 `.vcxproj`）。使用已安装的 Visual Studio 2022 C++ 工具与 Windows SDK 10.0.26100.0 单独构建：

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" src\SysBack.Vss.Native\SysBack.Vss.Native.vcxproj /p:Configuration=Release /p:Platform=x64
```

如果 VS 安装路径不同，可用 vswhere 定位 MSBuild：

```powershell
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
& $msbuild src\SysBack.Vss.Native\SysBack.Vss.Native.vcxproj /p:Configuration=Release /p:Platform=x64
```

输出位于 `src\SysBack.Vss.Native\bin\x64\Release\`（已被 `.gitignore` 忽略）。

## 发布界面程序（win-x64 自包含目录）

`RuntimeIdentifier=win-x64` 已在 `Directory.Build.props` 固定；`PublishSingleFile` 与 `PublishTrimmed` 在 App/RE 项目文件中显式关闭。

```powershell
dotnet publish src\SysBack.App\SysBack.App.csproj -c Release --self-contained true
dotnet publish src\SysBack.RE\SysBack.RE.csproj -c Release --self-contained true
```

输出目录 `src\SysBack.*\bin\Release\net10.0-windows\win-x64\publish\` 已被 `.gitignore` 忽略。

## 任务执行

- 只修改 `TASKS.md` 中当前任务“文件”栏列出的路径；仅可更新第 5 节自己那一行的状态。
- 先写失败用例，再实现；提交前实际运行上面的命令。
- 不要 push、不要新增 git remote、不要改写历史。
- 验收项未实际运行时，写“未执行”和原因，状态记“待验证”。
