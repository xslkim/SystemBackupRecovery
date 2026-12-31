# 第三方软件声明与再分发合规说明（Third-Party Notices）

本文件列出 SysBack v1 构建与测试所依赖的第三方开源组件、运行时调用的操作系统接口，以及外部工具与二进制文件的再分发合规边界。

---

## 1. 生产代码 NuGet 依赖（随二进制发布包分发）

SysBack 生产程序（`SysBack.Core`、`SysBack.Windows`、`SysBack.UI`、`SysBack.App`、`SysBack.RE`）通过 `Directory.Packages.props` 与各项目 `packages.lock.json` 严格锁定依赖版本：

| 组件包名称 | 固定版本 | 来源 | 许可证 | 用途 |
| --- | --- | --- | --- | --- |
| `.NET Runtime / Windows Forms`（`Microsoft.NETCore.App`、`Microsoft.WindowsDesktop.App`） | `10.0.x`（由 `.NET SDK 10.0.405` 自包含发布） | Microsoft Corporation（https://github.com/dotnet/runtime 、https://github.com/dotnet/winforms ） | MIT License | 自包含运行时与桌面图形界面框架 |
| `Microsoft.Management.Infrastructure` | `3.0.0` | Microsoft Corporation（https://www.nuget.org/packages/Microsoft.Management.Infrastructure/3.0.0 ） | MIT License | 只读与受控调用 Windows Storage WMI / BitLocker `Win32_EncryptableVolume` CIM 接口 |
| `ZstdSharp.Port` | `0.9.1` | Oleg Stepanischev / Zstandard contributors（https://www.nuget.org/packages/ZstdSharp.Port/0.9.1 ） | MIT License | 纯托管 C# Zstandard 分块并行压缩与解压引擎（用于整分区有效块备份格式 `.sbk`） |

### MIT License 标准许可摘要（适用于上述 Microsoft 开源组件）

> Copyright (c) .NET Foundation and Contributors / Microsoft Corporation. All rights reserved.
>
> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.

---

## 2. 仅用于测试的 NuGet 依赖（不进入二进制发布包）

以下组件仅由 `tests/` 目录下的测试工程引用，不随 `SysBack.App` 或 `SysBack.RE` 发布目录分发：

| 组件包名称 | 固定版本 | 来源 | 许可证 |
| --- | --- | --- | --- |
| `Microsoft.NET.Test.Sdk` | `18.13.0` | Microsoft Corporation | MIT License |
| `xunit.v3` | `4.0.4` | xUnit.net（.NET Foundation） | Apache License 2.0 |
| `xunit.runner.visualstudio` | `4.0.2` | xUnit.net（.NET Foundation） | Apache License 2.0 |

---

## 3. 运行时调用的 Windows 操作系统自有接口（不随包分发）

SysBack 在目标 Windows 10/11 或用户本地构建的 WinPE 环境中运行时，动态调用目标系统已有的微软组件，**不打包、不复制、不再分发**以下系统文件：

- Windows 映像接口：`wimgapi.dll`
- 卷影复制服务（仅 Windows 在线端调用，WinPE 端不引用）：`vssapi.dll` 及 Windows SDK `vsbackup.h` 编译期头文件
- 引导与恢复配置工具：`bcdboot.exe`、`reagentc.exe`、`wpeutil.exe`、`drvload.exe`、`dism.exe`
- Win32 核心存储、注册表与密码学 API：`kernel32.dll`、`advapi32.dll`、`virtdisk.dll`、`wintrust.dll`、`crypt32.dll`

---

## 4. 严格禁止再分发的外部组件（本地构建边界）

根据微软软件许可条款及硬件厂商驱动授权约束，**本项目的 Git 源码仓库、CI 构建产物及任何公开发布包均不包含、也不再分发**以下文件：

1. **Windows 评估和部署工具包（Windows ADK）及 WinPE 附加组件安装包**（`adksetup.exe`、`adkwinpesetup.exe` 及其子安装程序）；
2. **微软预安装环境与启动二进制文件**（包括但不限于 `winpe.wim`、`boot.wim`、`boot.sdi`、`bootmgfw.efi`、`bootmgfw_EX.efi`、`bootx64.efi`、`etfsboot.com`、`efisys.bin` 及 `WinPE_OCs` 可选组件包）；
3. **第三方硬件厂商存储或网卡驱动程序**（`.inf`、`.sys`、`.cat`）。

当用户需要制作可启动救援 U 盘或救援 ISO 时：
- 由用户在本地电脑上同意微软官方许可条款后，从微软官方 HTTPS 地址下载经微软 Authenticode 数字签名核验的 ADK 与 WinPE 组件并在本地生成介质；
- 如需注入主板专用控制器驱动（如 Intel VMD / 企业 RAID），由用户自行提供从对应电脑或主板厂商官方渠道合法获取的已签名驱动文件夹。
