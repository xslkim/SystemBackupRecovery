# 开源许可证与正式发布待决说明（License & Release Notice）

根据项目开发计划（[PLAN.md](PLAN.md) §9.1、§9.2 与 [TASKS.md](TASKS.md) `T60`、第 10 节“维护者决定”），在正式公开发布 `v1.0.0` 稳定版之前，以下三项发布决策由仓库维护者最终确定并补入根目录：

1. **开源许可证（`LICENSE`）**：
   - 由维护者选定最终开源许可证文本（例如 MIT、Apache-2.0 或 GPLv3 等），并在公开稳定版发布前提交标准 `LICENSE` 文件。
   - 项目当前使用的全部第三方依赖均为宽松开源许可（生产依赖仅含 MIT 许可的 Microsoft `.NET` / `Microsoft.Management.Infrastructure` 与 `ZstdSharp.Port` 组件；测试依赖为 MIT 与 Apache-2.0，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)），兼容主流开源许可证选择。
2. **正式产品名称与发布标识**：
   - 当前仓库内部工程代号与程序集名称为 `SysBack`，维护者可在正式发布前确认最终对外名称。
3. **代码签名证书（Authenticode Code Signing）**：
   - 当前仓库构建产物与 `v1.0.0-rc17` 候选验收包均为**未签名测试版**（仅供开发回归与 `T51` 实机验收使用）。
   - 正式发布时，将由维护者在离线受控环境使用选定的代码签名证书对可执行文件与 DLL 附加 SHA-256 Authenticode 数字签名及时间戳，并公布 `SHA256SUMS.txt` 的独立签名与证书指纹（详见 [docs/build-and-reproducibility.md](docs/build-and-reproducibility.md)）。
