---
name: 故障反馈（Bug Report）
about: 反馈备份、救援 U 盘或恢复过程中的异常（请仅上传脱敏诊断包，切勿上传真实镜像或密钥）
title: "[Bug] 简要描述遇到的问题"
labels: ["bug"]
---

> **隐私与安全重要提醒（提交前必读）**：
> - **切勿上传**真实的 `.wim` 系统备份镜像、未脱敏的原始备份 `.json` 清单、内存转储文件、BitLocker 48 位恢复密钥、密码或完整硬盘序列号！
> - 如需提供诊断信息，请在程序内点击 **“查看与导出脱敏诊断信息”**，在屏幕上检查确认无个人隐私后，粘贴或附上脱敏后的 `sysback-diagnostics-*.json` 内容。
> - 如发现可能导致**误写非目标磁盘、绕过确认或路径逃逸**的安全漏洞，请勿公开提交 Issue，请按 [SECURITY.md](../../SECURITY.md) 通过 GitHub 私密漏洞报告提交。

## 1. 运行环境（合成示例格式）

- **SysBack 版本**：例如 `v1.0.0-rc1`（Windows 端 `SysBack.App` / 救援端 `SysBack.RE`）
- **目标 Windows 版本**：例如 `Windows 11 24H2 x64 (Build 26100)`
- **固件与安全启动状态**：例如 `UEFI + Secure Boot 开启（默认 2011 签名链）`
- **磁盘拓扑摘要（请用槽位代号，勿填真实序列号）**：
  - 例如：`DiskSlot-0`（内置 NVMe 512 GiB GPT，`512e`，含 ESP + MSR + C: + WinRE）
  - 例如：`DiskSlot-1`（外置 USB 移动硬盘 1 TiB NTFS，存放备份）
  - 例如：`DiskSlot-2`（救援 U 盘 32 GiB MBR FAT32）

## 2. 操作步骤与问题现象

1. 进入哪一项功能（如：在线备份 / 制作救援 U 盘 / 只读演练 / 模式 A 只恢复 Windows / 模式 B 清空整盘 / 启动修复）：
2. 界面显示的中文提示标题及错误代码（如：`BackupInvalid`、`InsufficientSpace`、`VssFailed` 及附带的原生错误码）：
3. 预期行为与实际观察到的现象：

## 3. 脱敏诊断 JSON（可选，确认不含个人路径与密钥后粘贴）

```json
{
  "bundleSchemaVersion": 1,
  "toolVersion": "1.0.0-rc1",
  "stage": "Preflight",
  "errorCode": "InsufficientSpace"
}
```
