# 全量 JSON → 新建 Revit 模型（复刻重建）

> 实测：2026-12-21，`标准大成品-全量.json` → `标准大成品-新业主版.rvt`
> 结果：19 标高 / 34 轴网 / 4 个业主墙型 / 1750 墙 / 1042 洞口 / 53 楼板；Revit 内纯执行 ≈ 100 秒。
> 参考实现：`scripts/rebuild_from_dump.py`（参数化脚本，`--dry-run` 可只出 C# 不碰 Revit）。

## 0. 先记住 8 条硬规则

1. **新建，不改名**。用户要「某某版」= 用全量数据在**新文档**里重建；墙型名/项目信息换成新业主。禁止打开别人的成品直接改类型名。
2. **`revit_execute_code` 自带事务**。代码里禁止 `new Transaction(doc, ...)`（报 `Starting a new transaction is not permitted`）。
3. **只认 `data.committed == true`**。`returnValue` 非空、甚至打印「w=99/99」也可能是 `rolledBack: true`——必须检查信封 `data.committed`，失败即停并打印信封 `message` / `data.failures`。
4. **建墙顺序是死的**：
   - 第 1 次调用：**建墙 + 开洞**（同一事务、同一个脚本内完成）
   - 第 2 次调用：**设墙顶约束**（`WALL_HEIGHT_TYPE` + `WALL_TOP_OFFSET`）
   - 把顶约束和墙/洞写在一起 → 回滚「无法使图元保持连接」；先建墙、另起一次调用补洞 → 同样回滚。
5. **开洞用两点重载**：`doc.Create.NewOpening(wall, p1, p2)`，`p1`/`p2` 是矩形**对角点**（x、y、z 都不同）。`CurveArray` 重载对墙报 `The hostElement is not a floor, ceiling or roof.`；同高的弦线两点报 `Failed to create an opening on the wall.`。
6. **完全重合墙先去重**：同标高 + 同厚度 + 无序端点相同 → 只留第一面，并把洞口宿主下标重映射。实测 1764 → 1750（删 14 面）。
7. **墙没有名字可寻址**：`wall.Name = ...` 抛 `This element does not support assignment of a user-specified name.`。同一调用内用内存字典（`Action<int,Wall>` / `Func<int,Wall>`）；跨调用按端点坐标建字典（毫米取整、无序键）。
8. **存盘用工具 `revit_save_document`**（`{"document": ..., "save_as": "D:\\...\\新.rvt"}`）。在 `revit_execute_code` 里 `doc.SaveAs` 会报 `Operation is not permitted when there is any open transaction phase started by API client.`

## 1. 输入 JSON 结构（`全量.json`）

单位 mm（面积 m²），坐标是模型坐标系。只用到下面这些键：

| 键 | 字段（实测） |
|---|---|
| `levels[]` | `name`, `elevationMm`, `isBuildingStory` |
| `grids[]` | `name`, `start{x,y}`, `end{x,y}`, `lengthMm`, `isCurved=false` |
| `walls[]` | `id`, `level`, `type`, `thicknessMm`, `start{x,y}`, `end{x,y}`, `lengthMm`, `topConstraint`(可 null), `topOffsetMm`, `unconnectedHeightMm` |
| `floors[]` | `id`, `type`, `level`, `levelElevMm`, `thicknessMm`, `areaM2`, `loops` = `[[{x,y,isArc,radiusMm}, ...], ...]`；`loops[0]` 外环，其余为洞 |
| `doors[]` / `windows[]` | `id`, `type`, `family`, `level`, `levelElevMm`, `hostWallId`, `widthMm`, `heightMm`, `thicknessMm`, `sillMm`, `headMm`, `location{x,y,z}`, `handFlipped`, `facingFlipped` |
| 不建 | `stairs*`, `railings`, `views`, `viewTemplates`, `schedules`, `sheets`（用户说跳就跳；楼板洞口位置保留，供以后粘原版楼梯） |

## 2. 侦查清单（写转换器前 2 分钟跑完）

- 各键数量、墙厚分布、`type` 分布 → 决定墙型档数。
- `walls[].level` ⊆ `levels[].name`；`doors/windows[].hostWallId` 全部命中 `walls[].id`，并看宿主墙所在 `level`。
- `topConstraint` 取值分布，`None` 的数量（女儿墙等无顶约束）。
- `floors[].loops`：每块板环数分布、`isArc` 是否出现（出现则本脚本不支持，需单独处理弧段）。
- 重合墙：`(level, thickness, sorted(endpoints))` 去重计数。
- 开门洞口与墙端冲突：中心沿墙投影 `t`、半宽 `w/2`，看 `t±w/2` 是否越界（脚本内会夹到离墙端 40mm、宽 ≤ 墙长 − 80mm）。

## 3. 阶段划分（每次 `revit_execute_code` 一段，可断点续跑）

| 阶段 | 内容 | C# 要点 |
|---|---|---|
| 准备 | `mcp_revit.py newdoc --template D:\Revit 2022\Templates\Default_M_CHS.rte` | 新文档激活 |
| A | 标高、轴网、墙型、板型、项目信息 | 见下 |
| B1（每层） | 墙 + 洞**同一调用** | 低标高→高标高；无墙的层（屋面）跳过 |
| B2（每层） | 顶约束**单独调用** | 仅对本层有 `topConstraint` 的墙 |
| C | 楼板（外环 + 内环）**一次调用** | 53/53 通过 |
| 收尾 | 删样板多余标高（先删相关视图）→ 存盘 → 回执 | `revit_save_document` |

### 3.1 阶段 A 关键调用

```csharp
// 标高：Revit 2022 只有 Level.Create(Document, double elevationFt)
var lv = Level.Create(doc, FT(wantElev[i]));
lv.Name = wantLevels[i];

// 轴网
var g = Grid.Create(doc, Line.CreateBound(new XYZ(FT(x1), FT(y1), 0), new XYZ(FT(x2), FT(y2), 0)));
g.Name = gridName;

// 墙型：Basic 墙型复制改名，改第 0 层厚度（单位英尺）
var dup = basicWt.Duplicate("100-新业主") as WallType;
var cs = dup.GetCompoundStructure();
cs.SetLayerWidth(0, FT(100)); dup.SetCompoundStructure(cs);
```

- `Level.Create(doc, LineBound)` 不存在；`doc.Create.NewLevel` 不存在；`BuiltInParameter.LEVEL_ELEVATION` 不存在。
- **样板自带标高（标高 1/标高 2）先在阶段 A 保留，收尾再删**：早期直接删曾触发 `InvalidObjectException`；挪到收尾、先删挂在它们上面的视图后成功。
- 项目信息：`doc.ProjectInformation` 里按参数名匹配 `项目名称/工程名称/Project Name`、`客户名称/业主/Owner/Client` 写入。

### 3.2 阶段 B1：墙 + 洞同一事务

```csharp
// 墙：底标高 lv，未连接高度 h0（先不设顶约束）
var w = Wall.Create(doc, Line.CreateBound(p1, p2), wtMap[thIdx].Id, lv.Id, FT(h0), 0, false, false);

// 洞口：o = [hostLocalIdx, x, y, levelElevMm, sillMm, headMm, widthMm]
double z0 = FT(o[3] + o[4]);              // 底 = 楼层标高 + 窗台
double z1 = FT(o[3] + o[5]);              // 顶 = 楼层标高 + 洞顶(相对该层)
// 沿墙方向 t = (洞中心 - 墙起点) · 单位向量；夹到 [40mm+w/2, L-40mm-w/2]
var c1 = s.Add(dir.Multiply(lo));          // 起点一侧，z=z0 的对角点
var c3 = s.Add(dir.Multiply(hi));          // 终点一侧，z=z1 的对角点
doc.Create.NewOpening(wall, new XYZ(c1.X, c1.Y, z0), new XYZ(c3.X, c3.Y, z1));
```

- 洞口按**宿主墙的 level** 分组，不是按 `doors[].level`（实测两者一致，但以宿主为准更稳）。
- 墙顶与洞顶：`doors.sillMm` 多为 0，`doors.headMm=2300`；窗 `sillMm` 400/900/305，`headMm` 已含窗台（绝对相对层高）。
- 墙坐标全部用 mm，建前 `FT(mm)=mm/304.8`。
- 去重后若某面墙被去掉，挂它上面的洞口丢弃（本次 0 条；若发生要汇报）。

### 3.3 阶段 B2：顶约束单独调用

```csharp
// 端点坐标(mm取整、无序) → Wall 字典；再按每面墙 r[5] 的顶标高索引设置
var pH = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
if (pH != null && !pH.IsReadOnly) pH.Set(topLv.Id);
var pO = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
if (pO != null && !pO.IsReadOnly) pO.Set(FT(topOffsetMm));
```

- `topConstraint == null` 的墙保持 `unconnectedHeightMm`（女儿墙），不设顶约束。
- 实测：`-1F` 99 墙 + 43 洞一次过；顶约束 99/99 另一次过。其余 17 个有墙的层同样全过。
- 注意 `wall.Name=` 不可用 → 顶点定位靠端点几何字典，键示例：`Math.Round(xFt*3048)+","+Math.Round(yFt*3048)`。

### 3.4 阶段 C：楼板含洞

```csharp
var loops = new List<CurveLoop>();
for (int k = 1; k < f.Length; k++) { ... 直线段逐点闭合 ... loops.Add(CurveLoop.Create(cl)); }
Floor.Create(doc, loops, ftMap[ti].Id, lvAll[levelName].Id);
```

- 第一环外环，其余洞；全部 `Line.CreateBound` 直线；`FloorType` 用复制改厚的 `常规 - 150mm` / `常规 - 300mm`。
- 实测 53/53，一次调用成功；其中 33 块带洞（30 块各 4 洞 + 3 块各 1 洞，共 123 个内环）。

### 3.5 收尾：删残留 → 存盘 → 回执

```csharp
// 先 .ToList() 物化再删，否则报 The iterator cannot proceed due to changes made to the Element table...
foreach (Viewport v in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().ToList())
    if (dropIds.Contains(v.LevelId)) delViewIds.Add(v.Id);
// 再删模板标高；再按需删测试轴网/实验墙
```

存盘走工具（**不要**在 execute_code 里 `doc.SaveAs`）：

```
mcp_revit.py call revit_save_document --args '{"document":"Project","save_as":"D:\\...\\新.rvt"}' --write
```

回执用独立 execute_code 数：Levels / Grids / `OST_Walls` / `OST_Floors` / 名称含业主的 `WallType` 数。

## 4. 踩坑速查（真实报错 → 原因 → 修法）

| 报错 / 现象 | 真因 | 修法 |
|---|---|---|
| `Starting a new transaction is not permitted...` | 代码里自己开了 `new Transaction` | 删掉，`execute_code` 自带事务 |
| `InvalidOperationException: 无法使图元保持连接。 (x13 / x22)` | 墙+洞+顶约束同事务；或墙、洞分两次事务；或重合墙 | 拆成「墙+洞一次 → 顶约束一次」；重合墙去重 |
| `The hostElement is not a floor, ceiling or roof.` | 用了 `NewOpening(wall, CurveArray, bool)` | 改 `NewOpening(wall, XYZ p1, XYZ p2)` 对角点 |
| `Failed to create an opening on the wall.` | 两点同高（弦线）或点重合 | 用矩形对角点（z 不同） |
| `This element does not support assignment of a user-specified name.` | 给 Wall 取名 | 用几何字典寻址 |
| `The iterator cannot proceed due to changes made to the Element table...` | 边枚举边 `doc.Delete` | 先 `.ToList()` 再删 |
| `Operation is not permitted when there is any open transaction phase started by API client.` | execute_code 里 `doc.SaveAs` | 用 `revit_save_document` 工具带 `save_as` |
| `InvalidObjectException: The referenced object is not valid...` | 阶段 A 就删样板自带标高 | 留到收尾，先删视图再删标高 |
| `No running Revit instance with the add-in was found.` | Revit 崩退/未启动 | `Start-Process explorer.exe -ArgumentList '"...\Revit 2022.lnk"'`；轮询 `revit_list_instances` 到 `pluginResponding:true` |
| `success` 看着正常但构件数=0 | 事务整体 `rolledBack`，`returnValue` 仍有字符串 | 每段检查 `data.committed`，并在回执里数真实构件 |
| `--args` 报 `JSONDecodeError` | PowerShell 里给双引号加了 `\"` 转义 | 单引号直接包 JSON：`--args '{"path":"D:\\..."}'` |
| C# 方法名编译错（`subtract/add/multiply`） | Revit API 是大驼峰 | `Add/Subtract/Multiply/Divide/Normalize/CrossProduct` |
| 屋顶层（无墙）`committed=false rolledBack=true` | 空事务正常回滚，不是错误 | 无墙的层直接跳过不调用 |

## 5. 本次对账口径（参考基线）

| 项 | 全量 JSON | 建成 | 差 |
|---|---|---|---|
| 标高 | 19 | 19 | 0 |
| 轴网 | 34 | 34 | 0 |
| 墙 | 1764 | 1750 | −14（完全重合去重） |
| 墙型 | 4（源名 `xxx-原业主`） | 4（`100/200/250/300-新业主`） | 全换新业主 |
| 门洞 / 窗洞 | 624 / 418 | 1042 个洞口（0 fail、0 skip） | 忠实 |
| 楼板 | 53（33 块带洞，共 123 个洞） | 53 | 0 |

> 这是「按数据新建」的口径：门窗是精确矩形洞（不是族实例）；楼梯/栏杆/视图/明细表未建（按用户要求）。若交付要求 B5（门窗族实例）或 B7（明细表），另加族放置/表格阶段，别把本口径当成完整起交付。
