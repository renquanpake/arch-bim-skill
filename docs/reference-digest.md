# 技能设计笔记（架构与规则沉淀）

> arch-bim-skill 的设计决策与知识沉淀：审查闭环、确定性布局、规范规则库、施工图深化、Revit 执行通道的架构设计与落地状态。
> 已落地的标注 ✅；规划中的标注 📋，排期以 SKILL.md 工作流为准。

---

## 一、多 Agent 规范审查闭环（✅ 已落地 `compliance/`）

### 核心模式
```
设计(brief) → 预分析(构件清单 JSON) → 规则引擎审查 → violations.json（含 fixHint）→ 回改 brief 或豁免
```

### 设计决策
1. **职责隔离**：规则引擎只读模型数据、写问题清单，绝不直接改设计；修复回到 brief 层。
2. **问题定位**：每条违规带构件 ID 与坐标，可高亮跳转；`fixHint` 必须给可执行修复（"X is wrong, fix by Y"），空泛批评不可接受。
3. **预分析约定**：建模前先把构件拆成 `walls/slabs/columns/doors/windows/stairs` 等结构化数据，审查直接读 JSON，不重复查询。
4. **规范绑定**：每条规则绑定具体条款（净通行宽、走廊宽、疏散距离、踏步、防火分区），阈值集中在 `compliance/rules_accessible.py`。
5. **收敛编排**：`--check` 出 `violations.json`（`summary` + `violations[]`），按 fixHint 改到 `passed == true` 或确认豁免；同一失败原因最多重试 1 次。
6. **坐标纪律**：所有坐标相对楼层标高，禁止双重偏移。

---

## 二、确定性平面布局（✅ 已落地 `planner/spine_column.py`）

### 核心模式
```
intent（LLM 语义：总面积/房间清单/类型）→ 确定性布局代码 → 几何闭合的 brief
```

### Spine-Column 布局模型
```
rear ┌────────┬──────┬────────┐
     │        │ slot │        │    spine = 走廊/楼梯间，从前墙延伸到后墙
     │ left   ├──────┤ right  │    左右两列房间贴 spine，房间同时触达外墙(采光)
     │ column │spine │ column │    slot = 小房间(WC/浴室/储物)放在 spine 后
front └────────┴──────┴──────┘
```
- 每列房间都贴 spine（可达）且贴外墙（有窗）——这是规则，不是巧合。
- 房间深度按目标面积比例分配（语义给面积，代码分深度），避免 LLM 直接给坐标导致墙不闭合。

### 设计决策
1. **锚定修改**：口语改图（"客厅加宽1米"）保留未改动部分，修改走 changeset，不重建整个模型。
2. **意图预校验**：布局前先校验（填充率 70%~110%、长宽正、层合法、入口存在、楼梯连续），错误直接拒绝，不硬画。
3. **楼梯计算**：`calculate_stair(层高)` 确定性算 riser/tread：rise∈[150,220] 目标 190；住宅宽 0.9m / 商业 1.1m，踏面 0.25/0.28。

---

## 三、无障碍与疏散规则库（✅ 已落地 `compliance/rules_accessible.py`）

### 阈值表（PMR/ADA/IBC 沉淀）
| 项 | 最小值 | 条款依据 |
|----|--------|---------|
| 门净通行宽 | ≥830mm | PMR 2015-12-24 / ADA 2010 |
| 门扇标称宽 | ≥900mm | 同上 |
| 前室/无障碍厕所回转圆 | Ø≥1500mm | PMR/ADA |
| 单向轮椅走廊 | ≥1200mm | IBC |
| 双向通行走廊 | ≥1400mm（推荐1800） | IBC |
| 尽端走廊最大长度 | ≤12m（法国ERP）/≤20ft(IBC) | IBC 1017 |
| 疏散行走距离 | ≤30m | IBC |
| 踏步（高/踏面） | 150~220mm / ≥220mm | 建筑规范 |
| 防火分区（地上/高层/地下） | ≤2500 / ≤1500 / ≤500 m² | 消防规范 |

### 设计决策
- 扇宽 ≥900 与净通行 ≥830 不冲突（扣门框≈830）；**验收以净通行 ≥830 为准**。
- 生成平面图后自动校验：门宽、走廊宽、回转圆、疏散距离，输出违规清单（violations.json）。

### 构造细节知识（1:20 墙身）
- 连续热桥阻断（Schöck Isokorb）、EPDM 防水、挂板次框架；精确 mm 标注 + 厂家规格，露点/U 值验算。
- 教训："3D 渲染陷阱"——渲染图好看≠可施工，构造细节要可验证。

---

## 四、施工图深化（📋 二期规划）

### 能力清单
- keynote 重编号（气泡+图例+图例行三处同步）
- schedule 增删行/改单元格（外框随行拉伸、下方内容避让检查）
- revision cloud + delta 标注（不碰文字）
- 每次编辑后重新出图自检连锁问题；每次保存先备份

### 图纸规范沉淀（graphic-standard）
- 线宽分层、遮挡关系、datum 标注、VIF 尺寸、无障碍安装高度
- 图纸规范独立成文档，供 Agent 生成施工图时遵守

### 落地方式
本地插件出的是模型 DWG；施工图深化（标注/表格/云线/出图）二期扩展插件 2D 能力时实现，LISP 脚本组织方式可作参考。

---

## 五、结构计算（⏸ 暂缓，仅记录）

- 偏云端 API 封装（结构分析、荷载查表、快速计算器），对本地 CAD 工作流价值低。
- 除非要做结构验算，否则不整合。

---

## 六、Revit 执行通道（✅ 已落地 `scripts\mcp_revit.py` + 外部 revit-model-mcp）

> 插件外部安装：`uv tool install revit-model-mcp --python 3.11`（支持 Revit 2022-2027）；桥接脚本 `scripts\mcp_revit.py`，通道手册见 `mcp-revit-integration.md`。

### 架构
```
Python MCP server (stdio) ──named pipe / 文件通道(job_*.json+heartbeat) / HTTP──▶ Revit 内 C# Addin
                                                                                     └─ ExternalEvent → API 线程执行 handler → 返回 JSON
```
- 通道目录 `%LOCALAPPDATA%\RevitModelMcp`；server 发 job，Addin 用 ExternalEvent 在 API 线程执行命令。
- 三个传输：PipeChannel（本地最快）、FileChannel（跨机/SSH）、HTTP（远端）。

### 安全模型（本通道的核心设计）
- **默认只读**：`REVIT_MCP_READ_ONLY=1` 或工作站 gate 文件 `%LOCALAPPDATA%\RevitModelMcp\read-only`，任一即全局只读，工具仍在列表但返回 `errorCode:"read_only"`；管理员机器策略可强制。
- **confirmation token 两步流**：save/sync/删>500/覆盖导出/移除链接/C# 执行，首次调用返回 `needsConfirmation + confirmationToken` 且零改动，同意后带 token 重试；token 5 分钟过期、单次、绑定命令+文档+参数，防注入模型数据里的指令。
- **dry_run 预演**：所有变更类工具支持，事务内执行→读预演结果→回滚；返回与真实执行完全相同的 `verification` 结构（`before/after/changed`）。
- **单 undo 入口**：每个 action 或 1-50 步 batch 合并进一个 `TransactionGroup`，合成一条 Revit undo 条目；`revit_undo_last` 走 Revit 自带 Undo。
- **空提交自动回滚**：真实执行后未改变任何元素则回滚，返回 `committed:false, rolledBack:true`。
- **结果保留 24h**：jobs/<jobId>.json 跨 server 重启仍可取；路径脱敏开关。

### CAD→墙配对（`revit_walls_from_cad` / `revit_link_cad`）
- `revit_link_cad` 链接/导入 DWG 到平面视图，返回实例 ID、各图层线数、XY 范围(mm)。
- `revit_walls_from_cad`：导入几何+选中 CAD 图层→自动配对生成墙：同层共线段 0.5°/5mm 容差内合并，跨 `max_gap_mm` 缺口搭桥，厚度范围内区间配对，宽度就近选基本墙类型；`join=true` 时中心线延伸/裁剪到交叉并启用 Revit 连接。
- ⚠️ **仅适用双线表示的墙**：源图为单线（墙线即中线，如 A02）时从原理上失效，必须走坐标建墙。判法见 `pdf-cad-revit-pipeline.md` §2.1。
- 与"口述建筑→2D 平面 DWG"流水线互补：CAD 画墙线→配对成墙，省去逐墙创建。

### 查询层（本地化名称解析）
- `revit_list_catalog` 取本地化类别/参数名（当前模型语言），`revit_query_elements`/`revit_aggregate_elements` 按名过滤。
- 类别名接受 UI 名 / BuiltInCategory 枚举名 / 英文名 / 类别 ID 四种形态，未知名拒绝并给近似候选——**不猜名**。
- `revit_update_parameters`：过滤器批量更新实例参数，dry_run 预测 skip（inGroup/missing/readOnly/typeParameter）。

### C# 动态脚本（`revit_execute_code`）
- 提交 `public static object Execute(ScriptContext ctx)` 主体或完整编译单元，≤200,000 字符，Revit API 线程编译运行。
- `ScriptContext` 提供 UiApplication/Application/UiDocument/Document/Log/ToMm/FromMm。
- `transaction="auto"` 默认：自动包事务+group，单 undo 条目；成功但零改动自动回滚。
- 每次调用（除 dry_run）需 confirm token，token 绑定代码 SHA-256；编译缓存 32 个脚本。

### 批量处理（`revit_process_models`）
- 1-500 个 .rvt 路径或 folder+recursive+pattern，后台逐个处理；steps（1-50 步）+ code + exports 组合流水线。
- 失败模型不阻断后续（除非 stop_on_error），逐模型报告。
- 长任务：server 等待预算（默认 40s）后返回 `status:"running"+jobId+progress+partial`，`revit_jobs(job_id, wait_seconds)` 轮询；绝不重提进行中的任务。

### 配套审查设计（coordinator / issue-register 模式）
- **只读审查 playbook**：document_info → model_health → list_warnings → links_status → shared_coordinates → parameter_fill_check → family_audit 固定顺序；证据纪律：非空 skipped/partial 即结论不完整、缺失≠0、无需求不编造 pass 规则；分级 critical/major/minor/info。
- **问题登记**（EIR/BEP→Excel）：提取可检查需求（条款+原文+计划证据）→ 查模型（工具+证据表）→ 写 findings（引用条款+实测事实+建议+责任角色）→ 生成 xlsx（含元素快照，按严重度）→ 汇报路径+严重度表+Top5。
- 两条都坚持"模型事实与项目规则假设分离"——审查只读，变更前先描述计划再用 dry_run 预演。

---

## 落地状态总表

| 能力 | 状态 | 位置 |
|---|---|---|
| 规范审查闭环（违规清单+fixHint） | ✅ | `compliance/`、`brief_to_cad.py --check` |
| 无障碍/疏散/楼梯/防火分区规则库 | ✅ | `compliance/rules_accessible.py` |
| Spine-Column 确定性布局 + 意图预校验 | ✅ | `planner/spine_column.py`、`planner/structure.py` |
| Revit 执行通道（安全模型/查询/批量） | ✅ | 外部 revit-model-mcp、`scripts\mcp_revit.py` |
| CAD→墙配对 | ✅（双线图） | `revit_walls_from_cad`（单线图走坐标建墙） |
| 施工图深化（keynote/schedule/云线/出图） | 📋 二期 | 插件 2D 能力扩展 |
| 结构计算 | ⏸ 暂缓 | — |
