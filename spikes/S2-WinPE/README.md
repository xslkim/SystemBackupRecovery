# S2 — WinPE 运行环境技术验证探针

本目录为 `TASKS.md` 中 **S2（验证 PE 运行环境）** 的自包含 `.NET 10` WinForms 验证程序，不进入正式发布包，任何 `src/` 产品项目均不引用本目录。

## 验证范围

1. WinForms 窗口渲染、简体中文字形（防缺字方块检测 + 屏幕截图）、`PerMonitorV2` 高分屏 DPI 与默认安全焦点。
2. WinPE `X:\Windows\System32` 关键系统 DLL 可加载性扫描。
3. `Microsoft.Management.Infrastructure`（`3.0.0`）与 `System.Management`（`10.0.0`）双库实测对比查询 `root/Microsoft/Windows/Storage`（`MSFT_Disk`、`MSFT_Partition`、`MSFT_Volume`）。
4. `root/CIMV2/Security/MicrosoftVolumeEncryption`（`Win32_EncryptableVolume`）通过 48 位恢复密钥解锁真实锁定的 BitLocker 测试卷并读回校验文件。
5. `X:\Windows\System32\wimgapi.dll` 按系统绝对路径加载及含中文文件名的捕获/校验还原闭环。
6. `dism /Set-ScratchSpace:512` 后的 `X:` 空间、物理内存及自包含 WinForms 进程内存占用测量。
7. `wpeutil UpdateBootInfo` 后的 `PEFirmwareType`、`PEBootType`、`PEBootRamdiskSourceDrive`、UEFI `SecureBoot` 固件变量，以及光驱启动无盘符键值、临时移除光驱盘符纯卷 GUID 识别、无匹配候选、多候选冲突四类 §5.1 启动源判定。
8. 操作记录、WIMGAPI 暂存目录与 ESP 留档放置在计划写入范围外的独立卷验证。

## 构建发布命令

```powershell
dotnet restore spikes\S2-WinPE\S2WinPeProbe.csproj
dotnet publish spikes\S2-WinPE\S2WinPeProbe.csproj -c Release --self-contained true
```
