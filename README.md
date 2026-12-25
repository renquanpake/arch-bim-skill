# arch-bim-skill — 建筑协同建模

**动嘴就能建模：把房子说一遍，CAD 施工图、Revit 模型它给你建出来。**

| 你说一句 | 它干完 |
|---|---|
| "客厅 6×4 米带两扇窗，主卧 3.5×4，卫生间在走廊尽头，层高 3 米，双坡屋顶" | 自动转 CAD JSON → AutoCAD 无头建模 → **DWG 施工图 + 3D 模型**落桌面 |
| "要 Revit 模型" | 内置 Revit 插件直接驱动 Revit：建墙、门窗族、楼板、屋顶、出图、存盘 |
| "甲方只有 PDF 图纸" | PDF 矢量反导 → 真值标定 → 墙线提取 → **Revit BIM 模型**，门窗数量逐项对账 |
| "换个业主重出一版" | 全量 JSON 复刻新建业主版 RVT，交付前过 **19 项交付基线** |
| "这模型合不合规" | 自动审查门净宽 / 走廊宽 / 回转圆 / 疏散距离 / 踏步 / 防火分区，违规带修复建议 |

覆盖：墙体、门窗、楼板、屋顶、柱梁、洞口、标注、楼梯、电梯井、女儿墙、机电立管——从一句口述到可交付模型，全程自动。

## 快速上手

```powershell
cd D:\skills\arch-bim-skill

# 0. 环境自检（外部路径集中在 config.json，缺失先改配置）
python brief_to_cad.py --env-check
python scripts\smoke.py

# 1. 编写/修改结构化建筑描述（默认 mm）
#    examples\brief.sample.json 为示例

# 2. 转换为 CAD JSON 指令（含 3D + 2D 平面）
python brief_to_cad.py --brief examples\brief.sample.json `
                       --dwg D:\models\demo-house.dwg --plan
# 未传 --request 时写入 config.json 的 paths.requestDir

# 3. 启动 AutoCAD（插件 1s 轮询请求文件）
Start-Process 'D:\cad\AutoCAD 2021\acad.exe' -ArgumentList '/nologo'

# 3.5 导出 IFC（可选，标准语义）
python ifc_export.py <request.json> D:\models\building.ifc

# 4. 读取验证回执（默认轮询 <requestDir>\cad-result.json；headless 驱动为 <请求基名>.result.json）
#    status=ok、errors=[]、entityCount>0、savedTo 非空
```

## 文档导航

| 文档 | 内容 |
|---|---|
| SKILL.md | 技能总览：管线架构、构件映射表、3D/2D 建模策略、验证闭环、全量 JSON 复刻重建硬规则 |
| docs/rebuild-from-dump.md | 全量 JSON → 新建 Revit 业主版：阶段划分、真实报错对照表、代码片段；脚本 `scripts/rebuild_from_dump.py` |
| config.json / archbim_config.py | 外部路径集中配置（acad/accoreconsole/cadJsonDll/revit/requestDir/dwgOutputDir），可用 ARCHBIM_* 环境变量覆盖 |
| docs/protocol.md | CAD JSON 协议：请求/响应字段、构件类型表、单位约定、示例 |
| docs/plugin-extension.md | 插件扩展方案：roof/door/window、门窗洞布尔减法、2D 图元、图层（代码改动位置 + 完整代码） |
| examples/brief.sample.json | 示例建筑描述 |
| examples/request.sample.json | 转换器输出的示例 request（运行 brief_to_cad.py 生成） |

## 内置插件

| 插件 | 源码 | 角色 |
|---|---|---|
| CadJsonPlugin | `plugins\cad\` | AutoCAD 侧 JSON 指令建模（DWG/2D），协议见 docs/protocol.md，扩展方案见 docs/plugin-extension.md |
| revit-model-mcp | 外部安装（`uv tool install revit-model-mcp --python 3.11`） | Revit 侧执行层（建墙/族/视图/出图/存盘/审计），桥接见 docs/mcp-revit-integration.md |

## 当前能力矩阵

| 能力 | 转换器（brief_to_cad.py） | 插件（CadJsonPlugin） |
|---|---|---|
| wall / column / beam / floor | ✅ 生成 | ✅ 原生 Solid3d |
| 门窗洞布尔减法 | ✅ 写入 wall.openings | ✅ 已编译（docs/plugin-extension.md §3.1） |
| roof（gable/shed/flat） | ✅ 生成 roof 元素 | ✅ 已编译（§3.2） |
| door / window 独立薄板 | ✅ 生成 | ✅ 已编译（§3.3） |
| 2D 平面线框 + 标注（--plan） | ✅ 生成 polyline2d/text2d | ✅ 已编译（§3.4） |
| 图层分层 | ✅ 写入 layer | ✅ 已编译（§3.5/§4） |
| 逐层墙体（每层独立标高） | ✅ 每层 4 外墙 + 全房间隔墙 | ✅ 墙按 basePoint.z 抬标高 |
| 楼梯间楼板开洞 | ✅ 楼板按梯段拆块 | ✅ 实体无洞即开洞 |
| 窗下墙 | — | ✅ 洞口下方补墙，窗不再通到地面 |
| 结构（基础/柱/梁） | ✅ 逐层柱网 + 双向主梁 + 独基/地梁 | ✅ 原生柱/梁 + box 基础 |
| 外围护（女儿墙/雨篷/台阶/散水） | ✅ | ✅ box |
| 门窗扇 | ✅ 按洞口生成带角度薄板 | ✅ box 支持 angle |
| 电梯井/轿厢、机电立管、洁具、阳台 | ✅ 体量 | ✅ box |
| 完整清单与缺口 | 见 `docs/complete-building.md` | — |

> 扩展已编译进 `D:\cad\AutoCAD 2021\CadJsonPlugin.dll`（CadJsonExtensions.cs），扩展字段由插件直接消费。
