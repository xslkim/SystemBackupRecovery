# SysBack v1 数据格式规范、合成样本索引与版本兼容说明

> **设计依据**：`PLAN.md` §3.2、§4.3、§5.7、§9.2、§9.3；`TASKS.md` T10、T14、T30、T60

---

## 1. 仓库内格式规范与合成样本索引

SysBack 的备份产物与诊断格式均采用公开、无私有加密锁定的标准结构（微软标准 LZX `.wim` 映像 + UTF-8 JSON 元数据），格式定义独立于应用程序版本号。

| 文档 / 样本路径 | 用途说明 |
| --- | --- |
| [backup-manifest.md](format/backup-manifest.md) | `sysback/1` 备份清单（`<备份名>.json`）完整字段说明、类型范围、跨文件校验规则与 WIM 内部 XML 角色绑定规范 |
| [backup-manifest.schema.json](format/backup-manifest.schema.json) | `sysback/1` 标准 JSON Schema（严格禁止未知字段、数值溢出与非法 SHA-256 格式） |
| [valid-online-full.json](format/samples/valid-online-full.json) | 在线热备份（`capture.method = "vss"`，含 Windows + 独立恢复分区映像及 VSS 写入器状态）合成样本 |
| [valid-offline-no-esp.json](format/samples/valid-offline-no-esp.json) | 救援环境离线备份（`capture.method = "offline"`，`vssWriters = null`）合成样本 |

> **安全读取约束**：读取器对所有 JSON 清单与 WIM 头 XML 描述均强制执行字节大小上限、嵌套深度上限、重复键拦截，并彻底关闭 XML DTD 与外部实体解析（`DtdProcessing.Prohibit`、`XmlResolver = null`）。清单中的任何字符串只作映像元数据展示与核对，绝不拼接到命令行或作为写入磁盘路径。

---

## 2. 其余运行期与介质元数据文件概览

1. **救援介质清单 `payload/payload.json` 与独立摘要 `payload.sha256`**（`build/pe/Build-SysBackPeMedia.ps1` 生成）：
   - 记录 ADK 与 WinPE 版本、引导签名链（`2011` 或 `2023`）、程序版本、可选注入驱动 `.inf` 摘要，以及介质目录内全部相对路径文件的字节长度与 SHA-256。
   - 跨电脑导入介质目录时，U 盘写入器强制将 `payload.json` 与独立提供的 `payload.sha256` 比对，并逐个校验整套文件，拦截绝对路径、`..` 目录穿越与重解析点。
2. **启动源核验标记 `SysBack/media-marker.json`**（位于救援 ISO / U 盘启动分区）：
   - 配合 `\sources\boot.wim` 与 `wpeutil UpdateBootInfo` 唯一定位当前救援启动盘，确保启动盘整盘受保护、不可被误选为写盘目标。
3. **写前意图操作记录 `SysBackLogs/*.jsonl`**（JSON Lines）：
   - 每执行一步破坏性或关键写操作前，先将 `StepIntent` 刷盘（`Flush(flushToDisk: true)`），完成后再追加 `StepResult`，且强制校验日志所在卷位于计划写入范围之外。当无范围外可写盘时自动降级为内存与屏幕展示。
4. **脱敏诊断导出包 `sysback-diagnostics-*.json`**（`DiagnosticBundle`，`bundleSchemaVersion = 1`）：
   - 用户主动导出前先在界面完整预览。仅含工具版本、任务阶段、固定错误标识、原生错误码与匿名化磁盘槽位拓扑，自动剥离所有 BitLocker 密钥、密码、用户名、文件路径、主机名、卷标、硬件序列号与真实 GUID。

---

## 3. 跨版本向后与向前兼容策略（`PLAN.md` §9.2）

- **初版版本标识**：`schemaVersion = 1`，`minReaderVersion = 1`。
- **新恢复程序读取旧版备份（向后兼容）**：
  - 后续 `v1.x` / `v2.x` 恢复程序必须保持对 `schemaVersion = 1` 既有备份的完整校验与恢复能力，**严禁在扫描或校验时静默改写用户已有的备份文件对**。若未来引入新格式，仅在用户主动操作时提供保留原件的另存转换或原样兼容读取。
- **旧恢复程序遇到未来不兼容格式（向前安全拒绝）**：
  - 当读取到未知的 `schemaVersion`（如 `> 1`）或 `minReaderVersion > 当前读取器支持版本` 时，在接触目标磁盘之前的预检阶段立即以 `VersionUnsupported` 明确停止，并提示用户使用配套或更新版本的救援介质。
