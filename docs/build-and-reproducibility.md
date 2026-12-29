# SysBack v1 干净环境构建、可复现性核验与代码签名说明

> **设计依据**：`PLAN.md` §4.1、§9.1、§9.2；`AGENTS.md`；`TASKS.md` T30、T50、T60

---

## 1. 固定工具链要求

为保证不同开发者和构建环境编译出一致、可审计的产物，本仓库锁定以下工具链版本：

| 工具 / SDK | 固定版本与约束 | 用途 |
| --- | --- | --- |
| 操作系统 | Windows 10 / 11 x64 | 构建与运行宿主 |
| `.NET SDK` | **`10.0.405`**（由根目录 `global.json` 锁定，`rollForward: disable`） | 构建 `SysBack.Core`、`SysBack.Windows`、`SysBack.UI`、`SysBack.App`、`SysBack.RE` 及全部测试项目 |
| NuGet 依赖锁 | 中央包管理 `Directory.Packages.props` + 每项目 `packages.lock.json` | `dotnet restore --locked-mode` 强制逐字节锁定还原，禁止浮动版本 |
| Visual Studio 2022 C++ 工具链 | `Microsoft.VisualStudio.Component.VC.Tools.x86.x64` + **Windows SDK `10.0.26100.0`**（含 `vsbackup.h`） | 编译静态 CRT（`/MT`）x64 原生组件 `SysBack.Vss.Native.dll` |
| Windows ADK + WinPE Add-on（仅本地生成救援介质需要） | **`10.1.26100.9457`**（amd64，含同版本 `WinPE_OCs` 语言及可选包） | 运行 `build/pe/Build-SysBackPeMedia.ps1` 在用户本地构建机生成定制 WinPE `payload/` 与救援 `.iso` |

---

## 2. 从干净环境完整构建与运行测试步骤

在全新克隆的仓库根目录下打开 Windows PowerShell，按顺序执行以下命令：

### 2.1 核对 `.NET SDK` 精确版本并执行锁定还原

```powershell
dotnet --version
# 必须精确输出：10.0.405

dotnet restore --locked-mode
```

### 2.2 构建原生 VSS 组件 `SysBack.Vss.Native.dll`（x64 Release）

```powershell
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" `
    -latest -products * `
    -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1

& $msbuild src\SysBack.Vss.Native\SysBack.Vss.Native.vcxproj /p:Configuration=Release /p:Platform=x64
```

输出文件：`src\SysBack.Vss.Native\bin\x64\Release\SysBack.Vss.Native.dll`（静态链接 CRT，无需目标机额外安装 VC++ 运行库）。

### 2.3 构建解决方案并运行普通权限模拟单元测试

> 所有默认单元测试均只使用内存模拟设备与合成数据，**普通权限即可运行，绝不访问或修改宿主机真实物理磁盘**。

```powershell
dotnet build SysBack.slnx -c Release
dotnet test tests/SysBack.Core.Tests -c Release
dotnet test tests/SysBack.Windows.Tests -c Release
dotnet test tests/SysBack.UI.Tests -c Release
```

### 2.4 发布自包含 Windows 端与救援端程序目录

两个界面项目均固定 `RuntimeIdentifier=win-x64`，显式关闭单文件打包（`PublishSingleFile=false`）与裁剪（`PublishTrimmed=false`），确保 WinForms 与 WMI 组件在最小 WinPE 中 100% 稳定运行：

```powershell
# 发布 Windows 端（自动附带已编译的 SysBack.Vss.Native.dll，同时可作为 PostRestore 恢复后检查目录）
dotnet publish src\SysBack.App\SysBack.App.csproj -c Release --self-contained true

# 发布 WinPE 救援端（严格不含任何 VSS 组件）
dotnet publish src\SysBack.RE\SysBack.RE.csproj -c Release --self-contained true
```

发布目录分别位于：
- `src\SysBack.App\bin\Release\net10.0-windows\win-x64\publish\`
- `src\SysBack.RE\bin\Release\net10.0-windows\win-x64\publish\`

### 2.5 本地构建定制 WinPE 救援 ISO 与 `payload` 目录（需管理员 PowerShell 与 ADK）

> **再分发合规红线**：公开源码包与二进制发布包**严禁包含**微软 WinPE 镜像（`winpe.wim` / `boot.wim`）、微软 EFI 引导二进制、ADK 安装包或未获再分发授权的第三方驱动。救援介质始终由用户在本地构建机生成（或由企业管理员在内网构建机生成后通过 `payload.sha256` 导入）。

```powershell
# 在管理员 PowerShell 中运行：
.\build\pe\Build-SysBackPeMedia.ps1 `
    -ReAppPublishDir "src\SysBack.RE\bin\Release\net10.0-windows\win-x64\publish" `
    -PostRestorePublishDir "src\SysBack.App\bin\Release\net10.0-windows\win-x64\publish" `
    -OutputPayloadDir "payload" `
    -OutputIsoPath ".local\media\sysback-rescue.iso" `
    -OutputManifestDigestPath ".local\media\payload.sha256" `
    -Clean
```

- 如需针对仅信任 2023 UEFI CA 的新款固件生成介质，追加 `-UseBootEx` 参数。

---

## 3. 可复现性核验与候选版本（`v1.0.0-rc1`）校验值基线

在固定 `.NET SDK 10.0.405`、`packages.lock.json` 与 VS 2022 `17.14` 工具链下（未附加时间戳签名时）：

1. **托管程序集确定性（同一 Git 提交逐字节可复现）**：
   - `.NET SDK 10.0.405` 默认启用 `Deterministic=true`，并在程序集 `InformationalVersion` 中嵌入当前 `git HEAD` 提交哈希（`SourceRevisionId`）。
   - 经 `T60` 实测：在**相同 Git 提交（如 `8d06acb`）**下执行两次独立干净发布（`clean-publish` 与标准 `publish`），全部托管产物（`SysBack.Core.dll`、`SysBack.Windows.dll`、`SysBack.UI.dll`、`SysBack.App.dll`、`SysBack.App.exe`、`SysBack.RE.dll`、`SysBack.RE.exe`）的 SHA-256 **100% 逐字节完全一致**：
     - `SysBack.Core.dll`：`f3608cebb2db42002083ed5bfa26f85fdc337996392ebf52544fd8cf4d0b9113`
     - `SysBack.Windows.dll`：`89f07442aac4c55baed6eb4841d585edf5450c8a0d976dec5a14e716af93adeb`
     - `SysBack.UI.dll`：`58fd6ea96452c815d15e6c82623f28c3eae90a8d6729ab0fb02c328eb8d58466`
     - `SysBack.App.dll`：`382f99ed1e01338ea98500ad5261c2bc44650374edc26282bcc0609976002a4c`
     - `SysBack.App.exe`：`7587f8f40f0d27b1faae0979c070911d69416a907d6830571db85be26aa723db`
     - `SysBack.RE.dll`：`479af4fa2e7ef1694ba54fc6909e46ac82fead6469776e2b5ab59afb5ff8333d`
     - `SysBack.RE.exe`：`b6a648446fa212c6429c07cad3e0e128cf0348fa610647a0d24b9d2908210070`
   - 原生 C++ 组件 `SysBack.Vss.Native.dll` 的 PE/COFF 头部包含 MSVC 链接时间戳与调试目录 GUID，重编译时头部时间戳字段会更新，功能节字节保持一致。
2. **`T50` 端到端回归实测候选包基线**：
   - `T50` 隔离虚拟机回归所使用的统一候选构建及救援 ISO 校验值已完整记录于 [m5-regression-matrix.md](testing/m5-regression-matrix.md) 第 1 节。
   - 本地定制 WinPE 生成的 `boot.wim`、`sysback-rescue.iso` 与 `payload.json` 因包含 DISM 挂载时间戳与每次构建新生成的 `mediaId` UUID，不追求跨次二进制逐字节相同，而是通过 `Test-SysBackPayloadTree`（逐文件比对 `payload.json` 与独立 `payload.sha256`）及 UEFI Secure Boot 启动测试核验完整性。

---

## 4. 代码签名、SHA-256 清单与用户验签方法（`PLAN.md` §9.2）

### 4.1 未签名测试版与正式签名版区分

- **未签名测试版**：开发与内部验收（`T50`/`T51`）构建包未附带代码签名证书，必须在发布说明、README 与手册醒目位置标明“**未签名测试版（仅供测试验收）**”。
- **正式发布版签名流程**（维护者选定代码签名证书后在隔离签名环境执行，**严禁将私钥或凭据提交仓库或开放给公共 CI**）：
  1. 使用 Windows SDK `signtool.exe` 对自有二进制（`SysBack.Vss.Native.dll`、`SysBack.Core.dll`、`SysBack.Windows.dll`、`SysBack.UI.dll`、`SysBack.App.dll`、`SysBack.App.exe`、`SysBack.RE.dll`、`SysBack.RE.exe`）附加 SHA-256 Authenticode 数字签名与 RFC 3161 时间戳：
     ```powershell
     signtool.exe sign /fd SHA256 /td SHA256 /tr "http://timestamp.digicert.com" /n "<维护者证书主体名>" <目标二进制列表>
     ```
  2. 打包生成 `.zip` 发布包后，生成 `SHA256SUMS.txt` 清单，并使用维护者离线发布签名密钥对 `SHA256SUMS.txt` 生成独立签名文件（如 `.sig` / `.asc`）。

### 4.2 用户下载后的验签步骤

1. **核对发布包 SHA-256 校验值**（Windows 自带 PowerShell，无需安装第三方软件）：
   ```powershell
   Get-FileHash .\SysBack-win-x64.zip -Algorithm SHA256
   ```
   将输出的 64 位哈希值与官方发布页公布的 `SHA256SUMS.txt` 逐字符核对。
2. **核对可执行文件 Authenticode 数字签名**（适用于正式签名发布版）：
   ```powershell
   Get-AuthenticodeSignature .\SysBack.App.exe | Format-List Status, SignerCertificate, TimeStamperCertificate
   ```
   确认 `Status` 为 `Valid`，且签名证书指纹与项目官方公布的发布者证书指纹一致。

---

## 5. 公开源码包与二进制发布包排他核查清单

每次发布前必须逐项执行自动化排他检查（已在 `.github/workflows/ci.yml` 固化），确认以下内容**绝不进入** Git 仓库或公开发布压缩包：

- [x] 无 `.local/`（虚拟机 `.vmx`、`.vmdk`、`.nvram`、快照与本地原始运行日志）
- [x] 无 `payload/`、`*.wim`、`*.iso`、`*.sdi`、`bootmgfw*.efi`、`bootx64.efi` 等微软 WinPE 与引导文件
- [x] 无 `adksetup.exe`、`adkwinpesetup.exe` 等微软 ADK 安装包
- [x] 无任何未获再分发授权的第三方硬件驱动文件（`.sys` / `.cat` / `.inf`）
- [x] 无 `spikes/` 技术验证探针进入二进制发布包
- [x] 无私钥（`.pfx`、`.p12`、`.key`、`.snk`）、BitLocker 恢复密钥、真实设备完整序列号或开发者个人隐私路径
