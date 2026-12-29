# SysBack 备份清单格式说明（`sysback/1`）

本文档定义 SysBack v1 备份目录内同名 `<备份名>.json` 与 `<备份名>.wim` XML 描述的格式规范、校验约束和隐私边界（对应 `PLAN.md` §3.1、§3.2）。

配套文件：

- JSON Schema：[backup-manifest.schema.json](backup-manifest.schema.json)
- 合成样本（在线备份含 Windows + ESP + 独立 WinRE）：[valid-online-full.json](samples/valid-online-full.json)
- 合成样本（离线备份省略 ESP，WinRE 位于 image 2）：[valid-offline-no-esp.json](samples/valid-offline-no-esp.json)

## 1. 编码与基础类型

- 编码：UTF-8（输出无 BOM）。
- 时间：UTC RFC 3339（偏移固定为 `Z` 或 `+00:00`，拒绝非 UTC 偏移）。
- 唯一标识：标准 36 字符 UUID（`8-4-4-4-12`），禁止全零空 GUID。
- 容量与偏移：全部使用 64 位有符号整数（字节），禁止浮点数和字符串化数字。
- 版本：`sysback/1` 在 JSON 中由整数 `schemaVersion = 1` 与 `minReaderVersion = 1` 表示。

## 2. 严格读取与安全限制

`BackupManifestSerializer` 与 `WimXmlMetadata` 执行以下硬性检查：

1. **资源上限**：清单最大 `512 KiB`，JSON 最大嵌套深度 `16`，数组上限 `256`（源分区上限 `128`，映像数量 `1..3`），单字符串 token 上限 `1024` 字符，各字段另设更短上限。
2. **拒绝歧义语法**：禁止注释、尾随逗号、尾随多余字节、任意层级的重复 JSON 键、未定义的附加字段（`additionalProperties: false`）及控制字符。
3. **版本兼容判定**：
   - `minReaderVersion > 1` 或 `schemaVersion != 1`（正整数但非当前版本）：返回 `SysBackErrorId.VersionUnsupported`（优先于未知字段检查，确保旧程序读取新版备份时给出明确的兼容错误）。
   - 版本号 `<= 0` 或 `minReaderVersion > schemaVersion`：返回 `SysBackErrorId.BackupInvalid`。
4. **跨字段一致性**：
   - `images[0]` 必须为 `index = 1`、`role = "windows"`；索引必须从 `1` 连续递增，禁止重复索引或重复角色。
   - 每个 `images[].sourcePartitionGuid` 必须在 `source.partitions` 中存在且角色相容；源分区区间不得越界或重叠。
   - `capture.method = "offline"` 时 `vssWriters` 必须为 `null`（不伪造 VSS 状态）；`capture.method = "vss"` 时 `vssWriters` 必须非空。
   - `capture.imageSources` 必须与 `images` 的 `1..N` 索引一一对应。
   - `winre.kind` 与 `images` 中是否存在 `"winre"` 映像一致；`archivePath` 仅作为归档内相对定位路径，禁止盘符根、前导斜杠和 `..` 目录穿越。
   - `wim.sha256` 必须为 64 个十六进制字符，`wim.compression` 固定为 `"lzx"`。
5. **隐私约束**：清单不记录主板 UUID、主机名、用户名或硬盘完整序列号。

## 3. WIM XML 映像描述（`<SYSBACK>`）

WIM 内每个 `<IMAGE INDEX="n">` 节点必须包含 `<SYSBACK>` 子元素：

```xml
<SYSBACK>
  <BACKUPID>11111111-2222-4333-8444-555555555555</BACKUPID>
  <ROLE>windows</ROLE>
  <INDEX>1</INDEX>
</SYSBACK>
```

`WimXmlMetadata` 解析时禁用 DTD（`DtdProcessing.Prohibit`）和外部实体（`XmlResolver = null`），限制最大深度与字符数，并核对：

- 全部 `<IMAGE>` 的 `BACKUPID` 与清单 `backupId` 完全一致；
- 实际 `<IMAGE>` 数量、1 起始连续索引、角色以及可选的 `<FILECOUNT>` 与清单 `images[]` 一致。
