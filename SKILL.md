---
name: arch-bim-skill
display_name: "建筑协同建模"
display_name_en: "Architectural BIM Modeling"
description: "动嘴就能建模：口头描述一栋建筑（房间、墙、门窗、层高、屋顶），技能自动转成 CAD JSON，AutoCAD 无头建模直接产出 DWG 施工图 + 3D 模型；内置 Revit 插件驱动 Revit 建墙、门窗族、楼板、屋顶、出图、存盘；PDF 施工图可数字化成 BIM 模型；建模前后自动跑合规审查（无障碍/疏散/楼梯/防火分区）与 19 项交付基线校验，不达标不交付。当任务涉及 AutoCAD、Revit、建筑建模、BIM、DWG/RVT 输出、图纸数字化、模型对账、合规审查时使用。"
description_zh: "说一句话把房子建出来：口述建筑 → CAD JSON → AutoCAD 无头出 DWG 施工图与 3D 模型；内置 Revit 插件直接驱动 Revit 建模出图；PDF 图纸数字化成 BIM；自动合规审查 + 交付基线门禁。"
description_en: "Describe a building in words, get it built: verbal brief → CAD JSON → AutoCAD headless DWG drawings + 3D model; bundled Revit plugin drives Revit walls, families, sheets and exports; digitize PDF drawings into BIM; auto compliance checks and a 19-item delivery baseline gate before anything ships."
examples_zh:
  - "我有一栋两层住宅：客厅 6×4米带两扇窗，主卧 3.5×4米，卫生间在走廊尽头，层高 3 米，屋顶双坡——帮我把 CAD 施工图和 Revit 模型都建出来。"
  - "甲方只给了 PDF 施工图，没 CAD 没模型——把这份图纸数字化成 Revit BIM 模型，墙门窗数量对得上原图。"
  - "按这份全量 JSON 给新业主重建一个业主版 Revit 模型，门窗楼板数量逐项核对，通过 19 项交付基线再交付。"
examples_en:
  - "Two-story house: 6x4m living room with two windows, 3.5x4m master bedroom, bathroom at the end of the hall, 3m ceilings, gable roof — build me the CAD drawings and the Revit model."
  - "The client only gave a PDF — digitize this drawing set into a Revit BIM model with matching wall/door/window counts."
  - "Rebuild an owner-specific Revit model from this full JSON dump, reconcile every count, ship only after passing the 19-item delivery baseline."
version: "1.0.0"
author: "renquanpake"
---

# arch-bim-skill — 建筑协同建模

**一句话：你动嘴，它建模。**

说一栋房子（房间尺寸、门窗位置、层高、屋顶样式），技能自动干完这些事：

| 你想说的 | 技能替你干的 |
|---|---|
| "帮我把这栋房子建出来" | 口述 → `brief_to_cad.py` 转 CAD JSON → AutoCAD 无头建模，DWG 施工图 + 3D 模型落桌面 |
| "要 Revit 模型" | 内置 Revit 插件（revit-model-mcp）直接驱动 Revit 建墙、门窗族、楼板、屋顶、出图、存盘 |
| "甲方只有 PDF" | PDF 矢量反导 → 真值标定 → 墙线提取 → 轴网对齐 → Revit BIM 模型，门窗数量逐项对账 |
| "换个业主重出一版" | 全量 JSON 复刻新建业主版 RVT，墙型命名带新业主名，交付前过 19 项基线 |
| "这模型合不合规" | 自动审查门净宽/走廊宽/回转圆/疏散距离/踏步/防火分区，出 violations.json 带修复建议 |

两条主线：

- **从零/图纸建模**：brief/intent → `brief_to_cad.py` → `request.json` → AutoCAD `CadJsonPlugin`（DWG/2D）或 Revit（`scripts/mcp_revit.py`）。
- **已有全量 JSON 复刻新建**（换业主版/重出）：见 §1G 与 `docs/rebuild-from-dump.md`，脚本 `scripts/rebuild_from_dump.py`。

产物默认落桌面（`paths.modelOutputDir`，可被 `request.savePath` 覆盖）。技能管转换/布局/合规/门禁，Revit 动手层交 `revit-model-mcp`。

## 0. 环境自检

1. 读 `config.json`：`paths.acadExe`/`paths.accoreconsoleExe`/`paths.cadJsonDll`/`paths.revitExe`/`paths.requestDir`/`paths.modelOutputDir`/`paths.dwgOutputDir`；缺失先问用户，不盲跑。
2. `python brief_to_cad.py --env-check` 校验路径与插件 DLL。
3. `python scripts\smoke.py` 全绿再建模。
4. Revit：`python scripts\mcp_revit.py probe`（工具数以实测为准，2026-12 为 v3.1.0 / 94 个）；Revit 2022 可见常驻。

## 1. 执行流程（7 步）

1. 收集概念：房间、墙段、门窗、层高、屋顶类型（平顶/单坡/双坡）。
   - **建模前必问业主姓名**：墙型命名 = `厚度+姓名`（§1C-9），未确认不建墙型。
2. 写 `brief.json`（§3，默认 mm）；或 `intent.json` 交 `planner/spine_column.py`。
3. 跑 `brief_to_cad.py`（内置发单前校验 `--validate fix`，不过则拦截、退出码 1、给 `fixHint`）：
   - `python brief_to_cad.py --brief brief.json --rvt` → 桌面 `<基名>.rvt`；`--plan` 出 DWG；`--rvt "路径.rvt"` / `--dwg "路径.dwg"` 才写死路径。
   - 拦截后按报错改 `brief.json` 重跑；`--no-validate` 只用于排查环境，不产出交付 request。
4. 合规审查：加 `--check` → 同目录 `violations.json`（`summary` + `violations[]` 含 fixHint）；按 fixHint 改到 `passed == true` 或确认豁免。
5. AutoCAD 建模并验回执（`status=="ok"`、`errors==[]`、`entityCount>0`、`savedTo` 非空）；同一失败原因最多重试 1 次，仍败按 §1B 清洗几何，禁止原样循环。
6. **Revit 交付基线门禁**：`mcp_revit.py dump --out out\dump.txt` → `python tools\verify_baseline.py out\dump.txt`；**F 级任一 FAIL 不交付**，修到 `gate_failed == []`（同一项最多修 3 轮，仍不过写清根因）。标杆自检必须 19/19 PASS。
   - `tools\verify_baseline.py` 受保护：改它前后都要跑标杆，指标口径变了须在交付结论注明；禁止改指标迁就当前模型。
7. **出图目检**：`python scripts\mcp_revit.py shot --view <id> --out out\1F.png --pixel 2400`；出完必须用图像工具真看（空白/缺图/比例错=失败）。出图坑与验收五条见 `docs/mcp-revit-integration.md`。

## 1A. 图纸数字化硬规则（PDF/扫描件 → 模型）

> 全链路见 `docs/pdf-cad-revit-pipeline.md`。

1. **真值先行**：第一步产出 `truth.json`（尺寸链、总尺寸、轴号→位置、门窗表、设计墙厚集）；读不清标 `unclear` 不猜。无 truth.json 不开工。
2. **标定禁循环**：比例 K 与原点由「气泡测的轴距」对「读到的尺寸链数字」逐项比（±50mm），超差即失败；原点由轴号文字确认。
3. **墙线准入三步（铁律）**：
   - ① 轴网由轴号文字+尺寸链闭合钉死（X/Y 双向与 K 互校），禁止用墙反推轴网；
   - ② 墙取**中线**（源图单线即中线，不做双线配对），到最近轴线的偏差 >100mm 降级"嫌疑"；
   - ③ 厚度由设计墙厚集（100/200/250/300）按角色赋（外墙/内承重/隔墙/管井），不在集内→嫌疑。
4. **非墙黑名单（几何签名）**：踏步梳（≥6 条等距平行短线 250–300）、标注刻度（垂直尺寸线的 45° 短线）、引线、雨棚/坡道、填充线（45° 等距阵列）。命中剔除；判例见 `docs/extraction-rules.md`。
5. **洞口对账**：实测宽|吸附编号|标称宽|Δ，Δ>±100mm 不进模型。门/窗定性先看门弧半径+编号首字母（C/M/FM/YTM/DYM/BY），不只看断口。
6. **QA 用数字**：`python scripts\verify_geometry.py --truth truth.json --request request.json`；"渲染叠加图让模型打分"不算验证。对账表不干净不交付。

### 墙厚铁律（实测推翻旧假设）

- 平面图里墙是**单线（中线）**，图上读不出厚度；别做"双线配对算 thickness"。
- `FILL_W0` 是文字笔画层（A02 实测 12168 实体全是 LINE、68% 斜向），不参与墙厚推断；`LINE_W0.48` 是墙中线主力层。
- A02 实证：完美版 58 面 1F 墙的边线在 DXF 覆盖率 0/58，中线平移 (+41410,+32460) 命中 100%（±80mm）。中线可信，厚度靠外部赋予。
- 厚度只有两条合法来源：**设计规则库**或**完美版反向标定**（同一中线 → 权威模型对应墙段 → 取其 WallType 宽）。缺失标 `thickness_source:"unknown"` 并进缺口清单，**禁止默认 200 兜底**；对账表必须带该列（`rules`/`golden`/`unknown`）。
- 细则：`docs/truth-acquisition-rules.md`、`docs/extraction-rules.md`。

## 1B. 落盘 + 几何清洗

- 落盘优先级：`request.savePath` > `CADJSON_SAVE`/`REVITJSON_SAVE`（仅 savePath 空时兜底）。要落桌面就得让 savePath 指向桌面，只改启动器兜底无效。
- **"不能生成墙（cannot generate wall）"是致命错误**：事务中断→模态框卡死。建模前清洗这 5 类（阈值来自 A02 报错样本，换项目须复核，不得硬套）：
  1. 洞口宽 ≥ 墙长（2099 墙配 2100 窗）→ 收到墙长−120 并居中；
  2. 洞口距墙端 <40mm → 夹住；
  3. 薄短墙整段嵌在厚墙带内（100 垛落 200 墙里）→ 删；
  4. 短墙垂直穿长墙（十字 join）→ 删；
  5. 平行微缝墙（间隙 < (t1+t2)/2+60）→ 合并并转移洞口。
- **北向扩展区不许拍脑袋裁**：墙带 y 超轴网最大 ≠ 噪声。回查 PDF 原始厚线（`w>=0.6`）确认真实体量（A02 北侧外廊真实延伸到 y≈20017 而非 13300）。
- 验证：模型墙端点与 PDF 线段最近距离比对，>200mm 的端点逐条解释，数量应个位数（细线 w=0.5~0.7 的 ±200~300mm 属正常）。

## 1C. Revit 精准建模硬规则

> 详细操作见 `docs/revit-precision-playbook.md`。

1. **Level 前置 + 偏移公式**：先建全部 Level 再建构件；墙底偏移 = `baseZ − Level.Elevation`；`LevelFor(baseZ)` = 不高于 baseZ 的最高标高。
2. **门窗读 elevation**：门窗标高 = `opening.elevation + opening.sill`，缺省才回落 Level；否则 -1F 门窗整体错层。
3. **楼板洞口**：内环 `CurveLoop` 与外环同一次 `Floor.Create`，不做布尔；`elevation` 统一是**板底**。
4. **禁 rebuild 修补**：修补只走 patch（按 ID/名称改属性/几何）或 deleteNames（先 dry-run 清单+数量再执行）。每次修补前后出分层统计，差值≠预期立刻停。
5. **寻址**：request 层构件 ID 带楼层前缀（`-1F_W_A_250`）用于 deleteNames 协议；但 **Revit 的 `Wall.Name` 不可写**（抛 "does not support assignment of a user-specified name"），Revit 内寻址走几何键（端点坐标取整、无序）或自维护的 ID↔坐标字典。
6. **纯矢量 PDF 无文字层**：`page.get_drawings()` 按线宽分层；换算 K 必须由 truth.json 标定（A02 的 K=24.948 仅是样例，换图幅成倍错）；先减原点再乘 K。反推值标 `derived:true`。
7. **验收三件套**：分层 report（每层墙/门/窗/板/楼梯级数）+ 轴测图 + 剖面图，并过 `verify_geometry.py` 数字对账；禁"视觉相似度打分"结案。
8. **交付版本干净**：后缀只准 `_v1/_v2/_v3`；Revit 自动备份 `.0001/.0004` 不是交付物；过程版本进 `02_过程版本`。
9. **墙型命名 = 厚度+业主姓名**（分隔符随源模型：源 `300-原业主` → `300-新业主`；无分隔则 `300新业主`）。姓名取本次业主，逐项目确认。铁律：① 未拿到姓名不建/不改墙型；② 不沿用他人模型的墙型名；③ 改名前先 dump 现有类型名与实例数，改后复检类型数与分层统计，不符立即停。A02 事故：照抄标杆把 `旧业主` 覆盖成 `原业主` 且丢了 400/450/500 三档。

## 1D. 建筑成品基线（交付前必须过 `tools/verify_baseline.py`）

**公认标杆（都是 19/19 PASS）**：

| 标杆 | 体量 | 证明什么 |
|---|---|---|
| `%USERPROFILE%\OneDrive\Desktop\住宅-1F  1F.rvt` | 10.3 MB / 158 墙 / 2 层 | 单层骨架 |
| `%USERPROFILE%\OneDrive\Desktop\住宅.rvt` | 36.16 MB / 1764 墙 / 19 标高 15 层 | 整楼排布 |

标杆是**纯几何底模**（0 图纸/0 房间/0 自定义材质/0 视图样板/项目信息全占位）：只抄几何组织，不抄交付完整度。实测数据见 `docs/baseline-golden-rvt.md`。

| # | 硬基线 | 阈值 |
|---|---|---|
| B1 | 长度 `millimeters`、面积 `squareMeters`、精度 1 | 精确匹配 |
| B2 | 墙顶约束到上一标高，不用未连接高度 | `unconnectedTop/墙数 ≤5%` |
| B3 | 墙高 = 相邻标高间距（女儿墙除外） | 非法值 0 |
| B4 | 墙厚只用 4 档 100/200/250/300 | `>350mm 占比 ≤2%` |
| B5 | 门窗是 `OST_Doors/OST_Windows` **族实例** | 洞口占比 ≤10% |
| B6 | 禁用常规模型凑构件 | ≤5% 墙数 |
| B7 | 明细表 ≥8 张 | ≥8 |
| B8 | 墙型复合层挂建筑材料 | 在用类型覆盖 ≥80% |
| B9 | 真立面用 `View.CreateElevation` | Elevation ≥2 |
| B10 | 视图可用：六类视图各≥1、视图样板≥1、平面裁剪框开、面积视图有实算面积 | 全满足 |
| B11 | 墙类型数 4~20（4 档厚度复用） | 4≤n≤20 |
| B12 | 门窗类型带规格名（`M0923`/`FM乙1123`/`C1514`） | ≥4 型 |
| B13 | 墙碎化指数 ≤150 面/层 | ≤150 |
| B14 | 门窗标记≥1、尺寸标注≥1、项目信息非空、对象样式线宽≤1 | 各自满足（M 级） |

**B2/B3 唯一合法例外——女儿墙**：仅屋顶层、高≤1500mm、占墙数≤3% 同时满足（标杆 24 面、200 厚、1200 高、1.4%）。矮墙出现在中间层或占比大 = 墙高算错，F8 必 FAIL。

**执行**：`python tools\verify_baseline.py <dump.txt> --json <out.json>`（退出码 1=阻断）。F 级任一 FAIL 不交付；标杆自检不过先修脚本。

**写码前先读的三条根因**：
1. 新文档必须用中文建筑样板 `.rte`，禁止 `NewProjectDocument(Empty)`（一次解决 B1/B7/B9/B10/B11）。
2. `Wall.Create` 后设 `TopConstraint=上一层 Level`+`TopOffset`，不靠 `UnconnectedHeight` 定高。**但 MCP `revit_execute_code` 下必须拆事务**：墙+洞同一次调用，顶约束下一次调用（§1G-4）。
3. 只合并**完全重合**墙（同线+端点重合+同厚），禁止按间隙阈值自动合并——短墙是门窗之间的墙垛（标杆自身 106 自由端、34 段 <1000mm），按阈值合并会抹平洞口。

## 1E. 标杆逆向工序（dump 实证，按序执行）

依据：`住宅-1F 1F.rvt`（995 行单层 dump）与 `住宅.rvt`（2308 行整楼 dump，见 `docs/golden-house-build-method.md`）。

| 步 | 动作 | 判据 |
|---|---|---|
| 1 | 中文建筑样板 `.rte` 新建 | 禁 Empty |
| 2 | 先 Level 后构件 | 顶约束到上一 Level |
| 3 | 34 条轴网 | 墙对轴定位，偏差>100mm 降级 |
| 4 | 墙 4 档厚度 100/200/250/300 | >350mm 占比≤2% |
| 5 | 标杆门窗靠断墙分段 | 标杆 `rectWallOpening=0`/`Opening=0`；**按全量 JSON 重建时改用 `NewOpening` 精确开洞（§1G）** |
| 6 | 楼板镜像两块+草图内环挖洞 | 不布尔、不 Opening |
| 7 | 台阶 150 厚板逐级叠 | 不用楼梯族不做斜跑（标杆做法） |
| 8 | 门窗真族实例+编码类型名 | 禁常规模型凑洞 |
| 9 | 屋顶层女儿墙：200 厚+无顶约束+1200 高 | 只在顶层、≤3% |
| 10 | 明细表+视图+标注 | 补标杆缺项 |

**不许抄的标杆缺陷**：项目信息占位（要填真实项目名/编号/业主）；0 图纸（至少 1 套图框图签）；0 房间/面积空壳（要实算）；材质全默认（在用墙型挂材料 B8）；视图无样板无裁剪；墙功能全"外部"；阶段仅 2 个。

**工时基线**：上述工序人工 ≈1h55m；自动化若远超、或同模型返工≥3 次，停手重排骨架，别在细节里磨。

## 1F. Revit 执行层 = MCP 通道（唯一路径）

> 详见 `docs/mcp-revit-integration.md`（其 89 工具清单是 v2.1.0 历史快照；现行以 `probe` 实测为准）。工具名照实查，不凭记忆编。

1. **分工**：图纸→几何（PDF 反导 / truth.json / 墙线提取 / 轴网对齐）留 skill；建墙板柱门窗、视图出图、存盘查库交 MCP。
2. **入口**：`scripts\mcp_revit.py`，子命令 `probe / ping / views / call / newdoc / types / build / dump / shot`。
   ```powershell
   python D:\skills\arch-bim-skill\scripts\mcp_revit.py build --request request.json --document <标题>
   python D:\skills\arch-bim-skill\scripts\mcp_revit.py shot --view 13073 --out out\plan.png --pixel 2400
   python D:\skills\arch-bim-skill\scripts\mcp_revit.py views --type FloorPlan     # 取 id，别传名字
   ```
3. **可见常驻**：走 IPC `%LOCALAPPDATA%\RevitModelMcp` 通道。
   - 启动：`Start-Process explorer.exe -ArgumentList '"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Autodesk\Revit 2022\Revit 2022.lnk"'`，再轮询 `call revit_list_instances --args '{}'` 到 `pluginResponding:true`。
   - 机器级自制 addin 全部 `.off`，否则模态框阻塞写操作 600s。
   - 样板只用 `D:\Revit 2022\Templates\Default_M_CHS.rte`。
   - 进程崩退报 `No running Revit instance with the add-in was found.` → 重新走上面启动。文档已丢就新建重跑（脚本幂等/可断点续跑）。
4. **写入规则（2026-12-21 实测）**：
   - `revit_execute_code` 自己包事务：**代码里禁止 `new Transaction(doc,...)`**。
   - 写工具两步确认：`call <tool> --args '...' --write` 自动处理 confirmToken。
   - **只认信封 `data.committed == true`**：`returnValue` 有内容也可能已 `rolledBack`；失败看 `message` / `data.failures` / `data.diagnostics`。
   - `doc.SaveAs` 在 execute_code 里报 "open transaction phase" → 存盘用 `revit_save_document`，参数 `{"document":"<标题子串>","save_as":"D:\\...\\新.rvt"}`。
   - PowerShell 里 `--args` 用单引号直接包 JSON（`'{"path":"D:\\..."}'`），不再加 `\"`。
5. **视图传 id**：`标高 1` 同名 FloorPlan/CeilingPlan 都有；先 `views --type FloorPlan`。
6. **能力边界**：`revit_walls_from_cad` 要双线配对，单线中线图天然失效 → 坐标建墙或 `revit_execute_code`。

## 1G. 全量 JSON 复刻新建某业主版（2026-12-21 实测）

> 完整 SOP、真实报错对照、代码片段：`docs/rebuild-from-dump.md`；成品脚本：`scripts/rebuild_from_dump.py`。

**场景**：用户给一份全量 JSON（从某成品 RVT 提取）+ 新业主名，要一份**新的**该业主版 RVT。不是打开原版改类型名。

```powershell
# 先 newdoc 空白中文样板，再一条命令跑完 A→B→C→干净存盘
python D:\skills\arch-bim-skill\scripts\rebuild_from_dump.py --json FULL.json --owner 新业主 --save D:\out\新版.rvt --title 新版 --template D:\Revit 2022\Templates\Default_M_CHS.rte
# 只生成 C# 不碰 Revit：
python ...\rebuild_from_dump.py --json FULL.json --owner 新业主 --dry-run --cs-dir out_cs
```

**阶段**：A 标高/轴网/墙型（`100~300-新业主`）/板型/项目信息 → B 每层「墙+洞同一事务」再单独一次「顶约束」→ C 楼板（外环+内环一次 `Floor.Create`）→ 收尾删样板多余标高 → `revit_save_document(save_as)` → 回执数构件。

**实测硬规则（踩了 8 次坑换来的，别再犯）**：

1. **墙+洞必须同一次调用**；**顶约束必须另起一次调用**。合并写（墙+洞+顶约束）回滚 `无法使图元保持连接 (x13/x22)`；先建墙、后补洞也回滚。
2. 洞口用 `doc.Create.NewOpening(wall, new XYZ(对角1), new XYZ(对角2))`：`CurveArray` 重载对墙报 "hostElement is not a floor, ceiling or roof"；同高弦线报 "Failed to create an opening on the wall"。z = 楼层标高 + sill/head（mm→ft）。
3. **完全重合墙去重**：`(level, 厚度, 无序端点)` 相同留一面，洞口宿主下标重映射（本次 1764→1750，删 14；1042 洞全落位）。
4. `Level.Create(doc, elevationFt)` 才是 Revit 2022 的写法（`doc.Create.NewLevel`、`Level.Create(doc, Line)`、`BuiltInParameter.LEVEL_ELEVATION` 都不存在）。样板自带标高留到收尾再删（阶段 A 删炸 `InvalidObjectException`）。
5. 枚举边删 → `The iterator cannot proceed due to changes made to the Element table...` → 先 `.ToList()` 再 `doc.Delete`。
6. XYZ 方法名大驼峰（`Add/Subtract/Multiply/Divide`）；C# 里字符串比较用 `CompareTo`，没有 `<=`。
7. 墙不能取名 → 同次调用内存字典 / 跨调用端点坐标字典（毫米取整、无序键）。
8. 空层（如 `屋面` 无墙）跳过调用；空事务 `rolledBack` 不是错误。

**本次对账**（`标准大成品-全量.json` → 新业主版）：19 标高 / 34 轴网 / 4 墙型（全 `-新业主`）/ 1750 墙（−14 重合）/ 1042 个精确洞口（624 门 + 418 窗，0 fail 0 skip）/ 53 楼板（33 块带洞共 123 洞）/ 项目信息：标准大成品-新业主版·新业主。楼梯/栏杆/视图/明细表按用户要求未建；门窗是洞口不是族实例——若交付要过 B5/B7 另加族放置与明细表阶段。

## 2. 构件映射表

| 构件 | type | 参数 |
|---|---|---|
| 墙段 | `wall` | `start`/`end` 或 `length`+`basePoint`+`angle`；`thickness`；`height`；opt `elevation`/`openings`/`layer` |
| 楼板 | `floor` | `outline`（多边形，米）；opt `thickness`(0.15)/`elevation`(板底 0)/`layer` |
| 屋顶 | `roof` | `type`(gable/shed/flat)；`outline` 或 `start`/`end`+`width`；`thickness`；opt `height`/`elevation`/`overhang`/`layer` |
| 门 | `door` | 优先并入 `wall.openings[]`：`startX`/`width`/`height`；opt `sill`(0)/`layer` |
| 窗 | `window` | 同门：`startX`/`width`/`height`/`sill` |
| 柱 | `column` | `width`/`depth`/`height`/`basePoint`；opt `angle`/`layer` |
| 梁 | `beam` | `length`/`width`/`height`/`basePoint`；opt `angle`/`layer` |
| 实体方块 | `box` | `width`/`depth`/`height`/`basePoint`（最小角点）；opt `angle`/`layer`；踏步即逐级 box |
| 2D 线 | `polyline2d` | `points`（俯视 z=0）；opt `closed`/`layer` |
| 2D 标注 | `text2d` | `text`/`insertPoint`；opt `height`/`rotation`/`layer` |
| 图块 | `instance` | `blockName`/`insertPoint`；opt `scale`/`rotation` |

原生 wall/column/beam/floor/instance，余为编译扩展。

## 3. brief / intent Schema

**brief**（`doors`/`windows`/`columns`/`beams`/`roof` 可省）：

```json
{
  "project": {"name":"demo-house","unit":"mm","floorHeight":3000,"roofElevation":3000},
  "rooms": [{"name":"living","outline":[[0,0],[6000,0],[6000,4000],[0,4000]],"floorThickness":150}],
  "walls": [{"id":"W1","start":[0,0],"end":[6000,0],"thickness":240,"height":3000,
    "openings": [{"type":"window","startX":1200,"width":1200,"height":1500,"sill":900},
                 {"type":"door","startX":4200,"width":900,"height":2100,"sill":0}]}]
}
```

- 坐标 2D `[x,y]`；`project.unit` 只认 `mm`/`m`（其它退出码 2）；brief 默认 mm，内部换算米，故 §2 楼板 `outline`/`basePoint` 按米写；`startX` 沿 `start→end`。`roof.type`：gable/shed/flat。

**intent**（确定性布局）：

```json
{
  "project": {"name":"auto-layout-sample","unit":"m","floorHeight":3.0,"floors":1,"buildingType":"residential"},
  "footprint": {"width":12.0,"depth":10.0},
  "entranceRoom": "hall",
  "rooms": [{"id":"living","name":"客厅","type":"living","floor":0,"targetArea":30.0,"preferredSide":"left"}],
  "stairs": []
}
```

- `targetArea` 必填；`floor` 从 0；`preferredSide`: left/right/front/rear/any；`connections`: `{"roomA","roomB"}`；`stairs`: `{"fromFloor":0,"toFloor":1}`，踏步 `calculate_stair(层高)` rise∈[150,220] 目标 190。预校验：填充率 70%~110%、宽深正、层合法、入口存在、楼梯连续。

## 4. 合规规则库

9 类规则在 `compliance/rules_accessible.py`；输入由 `context_from_*` 构建。

| 规则（类别） | 阈值 |
|---|---|
| 门净通行宽 / 门扇标称宽（无障碍） | ≥830mm / ≥900mm |
| 无障碍回转圆 | Ø≥1500mm |
| 单向 / 双向走廊净宽 | ≥1200mm / ≥1400mm |
| 尽端走廊长度 / 疏散距离 | ≤12m / ≤30m |
| 踏步（高/踏面/净宽） | 150~220mm / ≥220mm / 按类型 |
| 防火分区（地上/高层/地下） | ≤2500 / ≤1500 / ≤500 m² |

> 扇宽 ≥900 与净通行 ≥830 不冲突（扣门框≈830）；**验收以净通行 ≥830 为准**。

## 5. 建模策略与硬约束

- CAD 3D：墙/柱/梁 `Solid3d.CreateBox`（墙洞 `BooleanSubtract`）；楼板 `Region.CreateFromCurves` → `Extrude(thickness)` 底面在 elevation；屋顶 YZ 截面 Region 沿长度 `Extrude`；门窗扇为洞内薄板；`instance`→`BlockReference`。
- planner：每层 4 段外墙+房间隔墙（共享边去重）；spine 楼板按梯段拆块形成楼梯洞口；Revit 侧墙 `basePoint[2]` 抬标高、窗洞补窗下墙。
- 2D：俯视 z=0 线框，图层 `A-*`（WALL/DOOR/WINDOW/COLUMN/DIM/TEXT）。
- 布尔减法：洞体沿墙厚两端各超出 ≥0.01m；在未入库的临时 Solid3d 上减；墙带 angle 时先在局部坐标减再整体旋转。

## 6. CAD 侧无头通道（AutoCAD，现行）

| 通道 | 启动 | 适用 |
|---|---|---|
| 半无头 | `acad.exe` 已运行（`Start-Process 'D:\cad\AutoCAD 2021\acad.exe' -ArgumentList '/nologo'`），CadJsonPlugin 1s 轮询请求文件 | 交互调试 |
| 真无头 | `accoreconsole.exe /i seed.dwg /s run.scr`，设 `CADJSON_RUN` 走命令驱动 | 批处理/CI |

- 默认请求/结果 `%USERPROFILE%\Documents\Marvis\ai-modeling\cad-request.json` / `cad-result.json`；`run-headless-all.ps1 -CadRequest` 用 `<请求基名>.result.json`。
- `CADJSON_REQUEST`/`CADJSON_RESULT`/`CADJSON_SAVE` 优先；`CADJSON_SAVE` 仅 savePath 空时兜底。XData 清场按 CADJSON XData Purge 隔离。协议见 `docs/dual-output.md`、`docs/protocol.md`。

## 7. 目录与文档索引

```
D:\skills\arch-bim-skill\
├── SKILL.md  README.md  config.json  archbim_config.py
├── brief_to_cad.py  preflight.py  schedules.py  sheets.py  annotations.py
├── elevations2.py  ifc_export.py
├── scripts\  mcp_revit.py（MCP桥） rebuild_from_dump.py（JSON→RVT） smoke.py golden.py props.py reconcile.py verify_geometry.py
├── tools\    verify_baseline.py（基线门禁） compare_shots.py
├── compliance\  planner\  docs\  examples\  tests\
├── plugins\   cad\（CAD JSON 建模插件源码） revit-model-mcp\（Revit 动手层插件源码）
└── headless\  run-headless-all.ps1 等（CAD 无头通道）
```

| 何时读 | 文档 |
|---|---|
| **全量 JSON 复刻新建业主版（先读）** | `docs/rebuild-from-dump.md` + `scripts/rebuild_from_dump.py` |
| **MCP 通道（动 Revit 前必读）** | `docs/mcp-revit-integration.md` |
| **成品基线实证（指标/错因）** | `docs/baseline-golden-rvt.md` |
| **全楼栋标杆建法（整楼前必读）** | `docs/golden-house-build-method.md` |
| Revit 精准建模实操 | `docs/revit-precision-playbook.md` |
| 真值获取（轴网→中线→归属→厚度） | `docs/truth-acquisition-rules.md` |
| PDF 矢量→CAD→Revit 全链路 | `docs/pdf-cad-revit-pipeline.md` |
| 非墙黑名单与判例 | `docs/extraction-rules.md` |
| 构件清单 / 2D-3D-IFC / 协议 / 校验 / 制图 | `docs/complete-building.md`、`docs/dual-output.md`、`docs/protocol.md`、`docs/preflight.md`、`docs/drawing-standards.md` |
| 设计笔记（架构与规则沉淀，非指令） | `docs/reference-digest.md`、`docs/design-notes.md` |

## 8. 依赖与已知限制

- Python 3.8+；核心管线仅标准库；IFC 导出需 `numpy`+`ifcopenshell`。
- AutoCAD 2021 + CadJsonPlugin（DLL 部署于 `D:\cad\AutoCAD 2021\CadJsonPlugin.dll`，源码技能内置 `plugins\cad\`）。
- Revit 2022（`D:\Revit 2022\`）+ revit-model-mcp（add-in `%APPDATA%\Autodesk\Revit\Addins\2022\RevitModelMcp.addin`，server `%APPDATA%\uv\tools\revit-model-mcp\Scripts\revit-model-mcp.exe` 或 `%USERPROFILE%\.local\bin\revit-model-mcp.exe`；源码技能内置 `plugins\revit-model-mcp\`）。
- 退出码：0 成功；1 意图/合规预校验不过或环境路径缺失；2 输入解析错误/配置缺失（友好报错不吐 traceback，容忍 UTF-8 BOM）；3 本技能脚本自设超时（deadline）。
- 已知边界：`rebuild_from_dump.py` 只处理直线段墙/板（`isArc` 不支持）、按 `厚度-姓名` 命名墙型、门窗开精确矩形洞而非族实例、不建楼梯/栏杆/视图/明细表。
