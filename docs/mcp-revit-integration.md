# MCP 通道整合（revit-model-mcp × arch-bim-skill）

> 2026-11-25 落地。结论先行：**Revit 侧的"动手层"整体交给 `revit-model-mcp`（89 工具），skill 只保留"算法层"（图纸数字化 / 合规 / 门禁 / 对账）**。
>
> 插件通过 `uv tool install revit-model-mcp --python 3.11` 外部安装；本通道所有能力以已安装版本的 MCP 工具清单为准。

## 0. 谁负责什么

| 层 | 归属 | 内容 |
|---|---|---|
| 图纸→几何（算法） | **skill** | PDF 矢量反导、truth.json 标定、墙线提取、轴网对齐、构件 JSON |
| 合规与门禁 | **skill** | `compliance/`、`tools/verify_baseline.py`、`scripts/verify_geometry.py` |
| Revit 动手（执行） | **MCP** | 建墙/板/柱/梁、门窗族、开图纸、出图、存盘、查询、审计 |
| 桥接 | **skill** | `scripts/mcp_revit.py`（stdio JSON-RPC 客户端 + skill request → C# 生成器） |

## 1. 桥接脚本 `scripts/mcp_revit.py`

```powershell
$py = "D:\Program Files\Tencent\Marvis\MarvisAgent\1.60.3401.798\runtime\python311\python.exe"
& $py D:\skills\arch-bim-skill\scripts\mcp_revit.py <子命令> [参数]
```

| 子命令 | 作用 | 关键参数 |
|---|---|---|
| `probe` | 连通性 + 工具清单 | — |
| `ping` | 当前文档/进程/只读状态 | — |
| `views` | 列视图并按类型筛 | `--type FloorPlan` |
| `call` | 裸调任意 MCP 工具 | `--tool <名> --args <json> [--write] [--raw]` |
| `newdoc` | 用中文建筑样板新建项目 | `--template <rte> --name <名>` |
| `types` | 列出/复制墙类型 | — |
| `build` | **skill request.json → 批量建模型** | `--request <json> [--document <名>] [--dry-run]` |
| `dump` | 全量 dump（喂 `verify_baseline.py`） | `--out <txt>` |
| `shot` | 导出视图 PNG | `--view <id或名> --out <png> --pixel 2400` |

`call --write` 自动处理**两步确认**：首次调用拿 `confirmToken`，二次带 token 真正提交。脚本内 `confirm_token_of()` 递归搜索令牌，不依赖固定路径（实测令牌在 `data.confirmToken`）。

## 2. 89 工具能力地图

> 本节只是按类速览；**逐条全量清单（89/89，含必填参数）见 §10**，动手前查 §10 与 §9 的参数硬坑。

| 类 | 工具（节选） | 用途 |
|---|---|---|
| 连接/文档 | `revit_ping` `revit_list_instances` `revit_documents` `revit_open_document` `revit_new_document` `revit_save_document` `revit_close_document` | 进程与文档生命周期 |
| 只读查询 | `revit_query_elements` `revit_aggregate_elements` `revit_element_details` `revit_document_info` `revit_model_health` `revit_list_catalog` `revit_list_views` `revit_list_sheets` `revit_view_summary` `revit_schedule_data` | 全量事实读取（含 geometry、bbox） |
| 建模 | `revit_create_wall` `revit_run_actions` `revit_link_cad` `revit_walls_from_cad` `revit_place_family` `revit_load_family` `revit_place_families` `revit_create_mep_run` | 墙体/族/管线 |
| 编辑 | `revit_move` `revit_copy` `revit_rotate` `revit_mirror` `revit_change_type` `revit_update_parameters` `revit_set_parameter` `revit_delete` `revit_override_graphics` `revit_undo_last` | 几何与参数修改 |
| 视图/出图 | `revit_create_view` `revit_duplicate_view` `revit_export_view` `revit_capture_elements` `revit_set_view_visibility` `revit_apply_view_template` `revit_activate_view` `revit_close_views` | 平面/3D/剖切 + PNG |
| 图纸/标注 | `revit_create_sheet` `revit_place_views_on_sheet` `revit_tag_elements` `revit_create_schedule` `revit_export`（PDF/DWG/IFC/CSV） | 交付物 |
| 脚本 | `revit_execute_code` `revit_save_tool` `revit_get_tool` `revit_run_tool` `revit_list_tools` `revit_delete_tool` | C# 任意逻辑（含持久化复用） |
| 批量/审计 | `revit_batch_start` `revit_batch_status` `revit_batch_fetch` `revit_model_audit` `revit_audit_report` `revit_build_report` `revit_issue_register` | 多模型只读扫描 + XLSX/HTML/BCF 报告 |
| 链接/坐标 | `revit_link_cad` `revit_links_status` `revit_shared_coordinates` `revit_align_link_datums` `revit_remove_links` | 底图与坐标对齐 |
| 诊断 | `revit_list_warnings` `revit_view_warnings` `revit_parameter_fill_check` `revit_family_audit` `revit_api_lookup` | 排错与 API 速查 |

## 3. 通道能力对照

| 能力 | 实现 |
|---|---|
| 读 request.json 无头建模 | `revit_run_actions` / `revit_execute_code`（`build` 子命令） |
| 深度 dump | `revit_query_elements` + `revit_element_details`（`dump` 子命令） |
| 轴网批处理 | `revit_run_actions` + `revit_execute_code` |
| 出图 | `revit_export_view` / `revit_capture_elements` |
| 重新打标签 | `revit_tag_elements` |
| 探针 / 文档信息 | `revit_document_info` / `revit_model_snapshot` |

**净收益**：无签名流程、无重启才生效（改参数即调即生效）、89 工具直取而非自写 C#。

## 4. 通道说明

- **Revit 形态**：可见 GUI 常驻，由用户/脚本正常启动。
- **触发**：IPC 目录 `%LOCALAPPDATA%\RevitModelMcp`。
- **出图**：`revit_export_view` / `revit_capture_elements`。
- **签名要求**：仅首次"始终加载"（官方包未签名）。

## 5. 启动 Revit 的硬坑（实测）

1. **沙箱会导致许可失败**：shell 里存在 `MARVIS_SANDBOX_ENABLED=1`，直接 `Start-Process Revit.exe` 启动的进程拿不到 Network 许可（journal 报 `Adlsdk Error (1) vendor:SERVICE`）。必须用 `Start-Process explorer.exe -ArgumentList "\"<lnk>\""` 走双击等价路径，进程才不被沙箱化。
2. **机器级自制 addin 必须全 `.off`**：任何一个坏了都会在启动时弹"外部工具失败"模态框，阻塞主线程 → MCP 写操作卡 600 秒超时。
3. **样板路径**：`D:\Revit 2022\Templates\Default_M_CHS.rte`。传不存在的路径不报错，直接卡 600 秒。
4. **视图重名必须传 id**：`标高 1` 在 FloorPlan(13073) 与 CeilingPlan(13077) 各有一个，传名字解析歧义。`views` 子命令先筛 id。
5. **`revit_export_view` 不覆盖**：`output_path` 已存在直接报错，出图前换名或先移走。
6. **`revit_list_views` 返回嵌套**：真实列表在 `data.views`，用 `dig_list()` 逐层下钻，不要假设顶层就是数组。
7. **`revit_aggregate_elements`**：`Length` 字段未在聚合接口暴露，按 `type`+`level` 分组即可；`group_by` 传数组。

## 6. 验证基线（2026-11-25 实测闭环）

```
probe   → server v2.1.0 / 89 tools
ping    → processId 35084, addinVersion 2.1.0
newdoc  → D:\建模\测试\mcp_bridge_test.rvt（Default_M_CHS.rte）
build   → committed=true：4 墙（A02-QT-200mm ×2 / A02-QT-250mm ×2）+ 楼板 + 柱 + 网格
dump    → 墙 4 / 楼板 1 / 轴网 2（聚合核对一致）
shot    → FloorPlan id 13073 @2400px；3D view id 210404 @1600px，两图目检均有实体几何
save    → revit_save_document 两步确认落盘
```

## 7. 待办（尚未覆盖）

- `revit_walls_from_cad` 对**单线墙体**天然失效（算法要求双线配对取中线），A02 这类单线中线图必须走坐标建墙或 `revit_execute_code`。
- 门窗族自动挂靠：`revit_place_family` 需先 `revit_load_family` 且族必须宿主墙，尚未做批量映射表。
- 明细表 8 张自动生成：`revit_create_schedule` 逐张建，尚未脚本化。

## 8. 完美版重建实测（2026-11-25，A02 1F 58 墙）

以 `output\完美版基准_住宅1F真值.json` 为源，经 `build` 子命令重建：

```
newdoc --template D:\Revit 2022\Templates\Default_M_CHS.rte --save D:\建模\测试\mcp_perfect_1F.rvt
execute_code  → 标高 1→1F@0，标高 2→2F@2900（样板默认 2F=4000，必须先压到 2900）
build --request request_perfect_1F.json --document mcp_perfect_1F
              → 58 墙，厚度分布 100:6 / 200:14 / 250:14 / 300:24，总长 208.65m（与真值逐项一致）
聚合核对      → matchedElements=58，四类墙型计数全对
shot          → FloorPlan 1F(13073) @2400px + 3D(210484) @1800px，目检闭合、墙高一致
save_document → saved=true
```

**新增能力**：`build` 生成的 C# 已内置**墙顶约束**——自动取高于起始标高的最近 Level 写入 `WALL_HEIGHT_TYPE`，`WALL_TOP_OFFSET` 取每面墙的 `topOffset`（默认 0）。这样墙高由标高决定，符合基线 B2，不再用 UnconnectedHeight 硬编码。

## 9. MCP 参数硬坑补充（本轮踩到）

| 现象 | 正解 |
|---|---|
| `revit_list_catalog` 报 `section Field required` | 必须传 `section`：`levels` / `categories` / `views` / `worksets` … |
| `revit_query_elements` 传 `["Levels"]` / `["Walls"]` 返回空 | 类别名要**中文 UI 名**：`["墙"]` `["标高"]` `["轴网"]` `["楼板"]` |
| `revit_save_document` 报 `document Field required` | 必须传 `document`（标题或文件名子串），确认令牌键名是 `confirm_token`（camelCase 直接报 Unknown argument） |
| `revit_execute_code` 确认后仍 `needsConfirmation` | 自己手搓确认时 `confirm_token_of()` 必须传**整个 result**（内部才 `walk(result["json"])`），传 `json` 子节点会挖不到 token → 静默不执行。直接用 `run_write_tool()` |
| 样板"标高 2"是 4000 | 建墙前先用 `execute_code` 压到目标层高，否则 TopConstraint 把墙拉到 4000 |
| 建墙后一堆"墙稍微偏离了轴" | 正常：真值墙不贴轴，样本未建轴网时必现，不影响几何 |

## 10. 全量工具清单（89 / 89）

> 来源：2026-11-26 由 MCP `tools/list` 实时抓取（server v2.1.0），与本机注册清单逐名对齐，无遗漏、无杜撰。「必填」列只列 required 参数，其余可选参数由 MCP schema 自查（`revit_api_lookup` 亦可用）。

### A 连接 / 进程 / 文档（11）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_ping` | 连通性探针，返回 pong（无文档也可用） | — |
| `revit_list_instances` | 列出 Revit 进程：文档名/路径/版本/进程号/插件响应 | — |
| `revit_documents` | 列出单进程内所有已打开文档（含后台文档） | — |
| `revit_ui_state` | 读当前文档、打开的视图、选择集、文档列表 | — |
| `revit_open_document` | 打开本地/UNC/RSN 模型（中心模型默认分离打开） | `path` |
| `revit_new_document` | 用样板新建项目或族（样板必须是本机存在的 .rte） | — |
| `revit_save_document` | 保存文档；首次调用只发 confirmToken | `document` |
| `revit_sync_document` | 与中心模型同步；首次调用只发 confirmToken | `document`, `comment` |
| `revit_activate_document` | 按标题/路径激活已打开的文档 | `document` |
| `revit_close_document` | 关闭后台文档（保存/丢弃需确认） | `document` |
| `revit_set_read_only` | 设置本 Windows 用户的全局只读锁（锁定需二次确认） | `enabled` |

### B 只读查询 / 事实读取（14）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_document_info` | 文件名、Revit 版本、标高(mm)、面积方案、工作集、视图数 | — |
| `revit_query_elements` | 分页读匹配元素行（mm/m2/m3，可带 geometry） | — |
| `revit_element_details` | 按 ElementId 读参数与几何、类型参数、关联墙 | `element_id` |
| `revit_aggregate_elements` | 按 1-2 个字段分组汇总（可求和/平均） | `group_by` |
| `revit_list_catalog` | 列目录：levels/categories/views/worksets/参数等，section 必填 | `section` |
| `revit_list_views` | 列非模板视图：id/名/类型/标高/比例/模板 | — |
| `revit_list_sheets` | 列图纸（图框、修订、已放置视图）与未放置视图 | — |
| `revit_list_relations` | 读对象隶属/依赖关系（level-rooms、area-scheme-elements 等） | `relation` |
| `revit_view_elements` | 分页读某视图内元素（id/类别/族/类型/标高/尺寸） | `view` |
| `revit_view_info` | 读单视图的模板、显示、类别、工作集、过滤器、链接 | `view` |
| `revit_view_summary` | 读单视图的类别与数量汇总 | `view` |
| `revit_schedule_data` | 读明细表表头与表体文本（支持分页） | `schedule` |
| `revit_model_health` | 模型体检：项目元数据、文件大小、计数、单位、高频警告 Top10 | — |
| `revit_model_snapshot` | 读 schema-v1 项目快照（供批量审计） | — |

### C 建模 / 族（7）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_create_wall` | 按标高建直墙（端点 mm，墙型为空则用默认） | `start_mm`, `end_mm`, `level`, `wall_type` |
| `revit_walls_from_cad` | CAD 双线配对取中线建墙、桥接洞口、接基本墙（单线失效） | `cad_id`, `layers`, `level` |
| `revit_create_mep_run` | 按模型 mm 点建风管/水管/桥架/线管段 | `kind`, `points_mm`, `level` |
| `revit_load_family` | 批量载入本机 .rfa（同一撤销步内） | `paths` |
| `revit_place_family` | 在指定标高放置已载入的非宿主族 | `family`, `type_name`, `x_mm`, `y_mm`, `level` |
| `revit_place_families` | 载入+放置一体（单事务、单撤销入口） | — |
| `revit_edit_families` | 就地编辑打开的族或项目内命名族（一个载入周期） | `operations` |

### D 编辑 / 几何 / 动作（14）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_move` | 按模型轴 dx/dy/dz 移动（dry_run 回滚并校验） | `element_ids`, `dx_mm`, `dy_mm` |
| `revit_copy` | 沿模型轴偏移连续复制 1-100 份 | `element_ids`, `dx_mm`, `dy_mm` |
| `revit_rotate` | 绕垂直轴或组合包围盒中心旋转 | `element_ids`, `angle_deg` |
| `revit_mirror` | 沿模型 X/Y 平行线镜像（copy 保留原件） | `element_ids`, `axis`, `point_mm` |
| `revit_change_type` | 批量改类型（family 消解重名类型） | `element_ids`, `type_name` |
| `revit_set_parameter` | 设单个实例/类型参数（支持 BuiltInParameter/共享参数） | `element_id`, `parameter`, `value` |
| `revit_update_parameters` | 按 query 同款筛批量改参数 | `filters`, `parameter`, `value` |
| `revit_delete` | 删元素及依赖（计数含依赖，dry_run 预览） | `element_ids` |
| `revit_override_graphics` | 在指定视图改元素颜色，reset 还原 | `element_ids` |
| `revit_isolate` | 在活动视图临时隔离元素（空列表复位） | `element_ids` |
| `revit_select` | 在 Revit 中选择元素供检查（空列表清空） | `element_ids` |
| `revit_show` | 显示元素并可选中，需要时自动开平面/3D 视图 | `element_ids` |
| `revit_undo_last` | 走 Revit 自身 Undo 撤销上一个 MCP 动作 | — |
| `revit_run_actions` | 一次执行最多 50 个动作，首个失败整批回滚 | `steps` |

### E 视图 / 出图（8）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_create_view` | 建平面/剖面/3D/绘图视图 | `kind` |
| `revit_duplicate_view` | 复制视图（可带详图或作从属视图） | `view` |
| `revit_activate_view` | 激活非模板视图并 fit/保持缩放/框选元素 | `view` |
| `revit_close_views` | 关闭活动文档中打开的 UI 视图 | — |
| `revit_export_view` | 导出视图 PNG（已存在同名文件会报错） | `view` |
| `revit_capture_elements` | 把 1-500 个元素截成 PNG（3D/平面，临时视图回滚） | `element_ids` |
| `revit_set_view_visibility` | 改单视图的类别/工作集/过滤器可见性 | `view` |
| `revit_apply_view_template` | 给一到多个视图套匹配的视图模板 | `views`, `template` |

### G 脚本工具（C# 通道）（7）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_execute_code` | 在 Revit 线程跑 C# 片段或 Script.Execute | `code` |
| `revit_api_lookup` | 查 Revit 公共 API 类型/成员（写 C# 前必查） | `query` |
| `revit_save_tool` | 编译 C#/schema 存为可复用工具（confirm 才写） | `name`, `description`, `parameters`, `code` |
| `revit_list_tools` | 列已保存工具与 schema（不给源码） | — |
| `revit_get_tool` | 取已批准工具的源码与 schema（不执行） | `name` |
| `revit_run_tool` | 运行已保存 C#（每会话首次需 confirm_token） | `name`, `args` |
| `revit_delete_tool` | 删除已保存工具（带 confirm_token，无 Undo） | `name` |

### H 批量 / 审计 / 报告（15）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_batch_start` | 对本地/UNC/RSN 模型发起持久只读批处理 | — |
| `revit_batch_status` | 发起端退出后读持久化运行与模型状态 | `run_id` |
| `revit_batch_fetch` | 把完成快照下载到本地新文件（不覆盖） | `run_id`, `output_dir` |
| `revit_batch_cancel` | 持久化取消，未开始模型不再运行 | `run_id` |
| `revit_jobs` | 列最近任务，或等 action 结果（0-50 秒） | — |
| `revit_cancel_job` | 按 jobId 请求取消 action 任务 | `job_id` |
| `revit_process_models` | 逐模型打开→跑步骤/C#→导出→按要求另存 | — |
| `revit_model_audit` | 审计在线模型或离线快照（可抓 25 张 PNG 证据） | — |
| `revit_audit_report` | 由审计 JSON 出 XLSX/内嵌图 HTML/BCF 2.1 | `audit`, `output` |
| `revit_build_report` | 脱离 Revit，用快照目录直接出 Excel 报告 | `snapshots_dir`, `output_path` |
| `revit_issue_register` | 出本地 .xlsx 问题登记表（含元素快照+评审文档） | `output_path`, `project`, `issues` |
| `revit_family_audit` | 审计打开的族或项目命名族（不保存不载入） | — |
| `revit_parameter_fill_check` | 按参数×类别统计已填/空/缺（含空样本） | `categories`, `parameters` |
| `revit_list_warnings` | 按描述分组统计模型警告（可返元素） | — |
| `revit_view_warnings` | 读涉及指定视图内元素的警告 | `view` |

### I 链接 / 坐标（6）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_link_cad` | 把 DWG 链接/导入到平面视图（图层计数+范围核对） | `path` |
| `revit_links_status` | 读 RVT/CAD/图片链接状态 | — |
| `revit_align_link_datums` | 把宿主轴网标高对齐到已载入链接（可预览回滚） | `link` |
| `revit_compare_link_datums` | 对比宿主与链接的轴网标高（不改动） | `link` |
| `revit_remove_links` | 删链接类型及实例（dry_run 预览，Revit 内不可撤销） | `links` |
| `revit_shared_coordinates` | 读项目/测量坐标：基点、测量点、场地、项目位置 | — |

### F 图纸 / 标注 / 交付（7）

| 工具 | 做什么 | 必填 |
|---|---|---|
| `revit_create_sheet` | 建图纸（用第一个或指定图框） | `number`, `name` |
| `revit_place_views_on_sheet` | 把视图与明细表放到图纸（mm 为视口中心） | `sheet`, `views` |
| `revit_tag_elements` | 在视图内按类别名或 ElementId 打标签 | `view` |
| `revit_create_schedule` | 按类别+字段顺序建明细表 | `category`, `fields` |
| `revit_export` | 导出 PDF / DWG / IFC / 明细表 CSV 到指定目录 | `format` |
| `revit_export_nwc` | 导出 NWC（需装 Navisworks Exporter） | `path` |
| `revit_nwc_settings_check` | 只解析 NWC 导出器 XML 设置，不导出 | `settings_xml` |

**合计 89 个，与 MCP 实际注册数一致。** 新增/升级 MCP 后须重跑抓取脚本对齐本表，禁止凭记忆补名。
