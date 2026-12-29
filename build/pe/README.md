# `build/pe` — SysBack 定制 WinPE 救援介质构建脚本

本目录实现 `PLAN.md` §4.1–§4.3 与 `TASKS.md` T30 的救援启动介质构建与校验逻辑。默认在具备配套 Windows ADK 与 WinPE 附加组件（amd64）的构建机上生成本地救援 `.iso`、`payload/` 文件树、`payload.json` 及独立传递的清单 SHA-256 摘要，不将微软 WinPE 二进制提交到版本库。

## 文件说明

- `SysBack.PeBuild.psm1`：工具链检测与版本一致性核对、自包含 `SysBack.RE` 目录校验（拦截重解析点与 VSS 组件）、FAT32 单文件 `< 4 GiB`（`4,294,967,295` 字节）校验、EFI `BCD` 无盘符依赖校验、`startnet.cmd` 生成、`payload.json` 生成及 `Test-SysBackPayloadTree` 整树哈希复核函数。
- `Build-SysBackPeMedia.ps1`：命令行主构建入口（需在管理员 PowerShell 下运行以便执行 `DISM /Mount-Image`）。

## 构建用法

```powershell
# 1. 先发布自包含的 SysBack.RE 目录（未启用单文件与裁剪）
dotnet publish src\SysBack.RE\SysBack.RE.csproj -c Release --self-contained true

# 2. 在管理员 PowerShell 中生成救援 ISO、payload 目录树与独立清单摘要
powershell -ExecutionPolicy Bypass -File build\pe\Build-SysBackPeMedia.ps1 `
    -ReAppPublishDir src\SysBack.RE\bin\Release\net10.0-windows\win-x64\publish `
    -OutputPayloadDir payload\winpe-amd64 `
    -OutputIsoPath .local\media\sysback-rescue-amd64.iso `
    -Clean
```

当目标设备固件启用 Windows UEFI CA 2023 安全启动签名链时，附加 `-UseBootEx` 参数（对应 ADK `/bootex`）；可选附加 `-PostRestorePublishDir`（注入“恢复后检查”程序）与 `-DriversDir`（注入已签名存储控制器驱动并登记到 `payload.json`）。

## 安全与失败隔离保证

1. **版本一致性硬拦截**：若 ADK（`dism.exe`）与 WinPE 附加组件（`winpe.wim` / 安装套件版本）主版本或 Build 不一致，立即终止构建。
2. **仅清理本次挂载**：任何步骤失败时，`finally` 仅对本次专用工作目录下的 `$mountDir` 执行 `dism.exe /Unmount-Image /MountDir:<本次目录> /Discard` 并移除本次临时目录，**绝不调用 `/Cleanup-Wim` 或清理机器上的其他 DISM 挂载**。
3. **无构建机盘符依赖与 FAT32 上限校验**：提交前通过 `bcdedit /store <media>\EFI\Microsoft\Boot\BCD /enum all /v` 校验 `ramdisk=[boot]\sources\boot.wim` 与 `\boot\boot.sdi`，出现任何盘符引用或单文件达到 `4 GiB` 立即判定构建失败。
