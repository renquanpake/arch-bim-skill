# revit-model-mcp — Revit 执行层插件

arch-bim-skill 内置的 Revit 侧 MCP 执行层。以 MCP stdio 服务器 + Revit add-in 的形式，将 Revit 模型的读取与建模动作暴露给上层技能脚本。

## 结构

```
revit-model-mcp/
├── src/          Revit add-in（C#，运行在 Revit 进程内）
├── server/       Python MCP 服务器（stdio JSON-RPC）
├── build/        构建脚本与安装器
├── bundle/       Claude Desktop .mcpb 打包清单
├── docs/         技术文档（安装、传输、安全、工具参考）
├── tests/        单元测试
└── install.ps1   Windows 安装脚本
```

## 在 arch-bim-skill 中的角色

技能脚本 `scripts/mcp_revit.py` 通过 stdio 与本插件通信，所有 Revit 侧建模动作（建墙、门窗族、楼板、屋顶、出图、存盘）统一走此通道。详见 `docs/mcp-revit-integration.md`。

## 支持环境

- Revit 2022–2027
- Python 3.11+（服务器端）
- Windows（Revit 所在机器）

## 许可证

MIT，见 `LICENSE`。