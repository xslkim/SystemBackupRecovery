# S1 — VSS 与 WIMGAPI 技术验证探针

本目录为 `TASKS.md` 中 **S1（验证 VSS 与 WIMGAPI）** 的独立技术验证代码，不进入正式发布包，任何 `src/` 产品项目均不引用本目录。

## 组成

- `Native/S1VssHelper.vcxproj`：静态 CRT 的 C++17 x64 原生辅助 DLL（单线程 MTA 工作线程封装 `IVssBackupComponents` 的 `VSS_CTX_BACKUP` + `VSS_BT_COPY` 完整快照会话、写入器健康检查、`BackupComplete` 与指定快照清理）。
- `S1VssWimProbe.csproj`：`.NET 10`（`win-x64` 自包含）验证探针，仅允许在带 `--isolated-guest` 参数且检测到 VMware 隔离来宾固件与管理员权限时运行。

## 构建命令（宿主机普通权限）

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" spikes\S1-VssWim\Native\S1VssHelper.vcxproj /p:Configuration=Release /p:Platform=x64
dotnet restore spikes\S1-VssWim\S1VssWimProbe.csproj
dotnet publish spikes\S1-VssWim\S1VssWimProbe.csproj -c Release --self-contained true
Copy-Item spikes\S1-VssWim\Native\bin\x64\Release\S1VssHelper.dll spikes\S1-VssWim\bin\Release\net10.0-windows\win-x64\publish\ -Force
```

## 执行方式（隔离来宾 Windows 11 管理员权限）

1. 从 `E01-Clean-Win11-NoADK` 关机快照启动来宾虚拟机。
2. 将 `publish` 目录复制到来宾临时目录并执行：
   ```powershell
   C:\Temp\S1\S1VssWimProbe.exe --isolated-guest --output C:\Temp\S1\s1-report.json
   ```
3. 将 `s1-report.json` 导出到宿主机 `.local/runs/s1/s1-report.json`（本地排除目录），正常关机并回退虚拟机至 `E01-Clean-Win11-NoADK`。
