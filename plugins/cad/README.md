---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: 047f4fed51e05cd4d8519ffeca080f15_71c672b0d02211f19fe7525400de85a5
    ReservedCode1: PV9qTOJ/KQumtrU0OjjW121lYbUEiQLf6k+Y5tIuHYc5wRz/Ouz8/RO5jyB0K0vcv85qvo8FUOt4paL3SMdRoEfoA4rKl/BlEojOeZ4b1CEQC1mLdxBLDLeBha4risi9OGpyItP2f/Hyyn8qC9Zn9+4cFBinu4hVdcAM83Fd8swQbCMAVLYhb3Jzz3w=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: 047f4fed51e05cd4d8519ffeca080f15_71c672b0d02211f19fe7525400de85a5
    ReservedCode2: PV9qTOJ/KQumtrU0OjjW121lYbUEiQLf6k+Y5tIuHYc5wRz/Ouz8/RO5jyB0K0vcv85qvo8FUOt4paL3SMdRoEfoA4rKl/BlEojOeZ4b1CEQC1mLdxBLDLeBha4risi9OGpyItP2f/Hyyn8qC9Zn9+4cFBinu4hVdcAM83Fd8swQbCMAVLYhb3Jzz3w=
---

# CAD JSON 建模插件（CadJsonPlugin）— arch-bim-skill 内置

JSON 指令驱动 AutoCAD 自动建模，协议对齐 Revit AutoRunner（墙/柱/梁/板/实例 + savePath），实现「Agent 说一句帮我建模 → AutoCAD 自动出模型并保存 DWG」的闭环。

本目录为技能随附的插件源码工程（`plugins\cad\`），与 `arch-bim-skill` 的 `brief_to_cad.py` 输出协议配套。

## 部署位置

| 项 | 路径 |
|---|---|
| 插件源码（技能内置） | plugins\cad\ |
| Revit 侧源码 | 外部安装（`uv tool install revit-model-mcp --python 3.11`） |
| 插件 DLL（受信任路径） | D:\cad\AutoCAD 2021\CadJsonPlugin.dll |
| 请求文件 | C:\Users\gyy18\Documents\Marvis\ai-modeling\cad-request.json |
| 结果文件 | C:\Users\gyy18\Documents\Marvis\ai-modeling\cad-result.json |
| 插件日志 | D:\cad\AutoCAD 2021\cad-json-plugin.log |
| 注册表加载键 | HKLM\SOFTWARE\Autodesk\AutoCAD\R24.0\ACAD-4101:804\Applications\CadJsonPlugin（LOADER=D:\cad\AutoCAD 2021\CadJsonPlugin.dll, LOADCTRLS=2, MANAGED=1） |

## JSON 协议（与 Revit 对齐）

单位：米（AutoCAD 为纯几何，1 米 = 1 图形单位）。全部构件为独立事务，单个失败不影响其他。

```json
{
  "elements": [
    {"type": "wall",    "name": "W1", "length": 6.0, "thickness": 0.2, "height": 3.0, "basePoint": [0,0,0], "angle": 0},
    {"type": "column",  "name": "C1", "width": 0.4, "depth": 0.4, "height": 3.0, "basePoint": [0,0,0], "angle": 0},
    {"type": "beam",    "name": "B1", "length": 4.0, "width": 0.3, "height": 0.5, "basePoint": [6,0,3.0], "angle": 90},
    {"type": "floor",   "name": "F1", "outline": [[0,0],[6,0],[6,4],[0,4]], "thickness": 0.15, "elevation": 3.0},
    {"type": "instance","name": "FURN-1", "blockName": "FURN-SIMPLE", "insertPoint": [2,2,0], "scale": 1.0, "rotation": 0}
  ],
  "savePath": "D:\\models\\out.dwg"
}
```

### 构件类型

| type | 必需参数 | 可选参数 | 建模方式 |
|---|---|---|---|
| wall | length / thickness / height / basePoint | angle（绕 Z 轴，弧度） | 矩形截面拉伸体 |
| column | width / depth / height / basePoint | angle | 矩形截面拉伸体 |
| beam | length / width / height / basePoint | angle | 矩形截面拉伸体 |
| floor | outline（闭合多边形点列）/ thickness | elevation（板底标高） | 轮廓多边形拉伸 |
| instance | blockName / insertPoint | scale / rotation | 块引用（块内容为 1x1 正方形，可再自定义） |

结果写入 cad-result.json：status / message / created / errors / savedTo / entityCount（模型空间实体数，自证建模结果）。

## 工作原理

1. 插件注册表自动加载（Initialize 启动 1s 定时器）；
2. 轮询 cad-request.json，原子消费（改名 .processing，失败回滚，残留自动清理）；
3. 解析 elements → 逐构件独立事务创建实体（墙/柱/梁/板用 Solid3d，实例用块引用）；
4. SaveAs 到 savePath（已存在自动生成 _1/_2 后缀，不覆盖）；
5. 统计模型空间实体数并写回 cad-result.json。

## 关键踩坑记录

1. **DLL 必须放受信任路径**（安装目录内），否则 AutoCAD 安全机制静默跳过加载。
2. **向 BlockTable Add 块定义必须 OpenMode.ForWrite**，ForRead 下 Add 会触发内部锁升级死锁（表现为处理挂起、日志停滞）。
3. **加入数据库的对象不要用 using/Dispose**，事务提交后归数据库管理。
4. accoreconsole 无头模式加载图纸后脚本执行时机不可靠（entnext/ssget 统计可能为 0），验证以插件回写的 entityCount 为准。
5. accoreconsole 不读取注册表 Applications 键，插件只对 acad.exe 生效。

## 验证方法（端到端）

```powershell
# 1. 写请求（含 elements + savePath）
# 2. 启动 acad，等待 cad-result.json
Start-Process 'D:\cad\AutoCAD 2021\acad.exe' -ArgumentList '/nologo'
# 3. 检查 cad-result.json status=ok、errors=[]、entityCount>0
```

## 编译方法

```powershell
cd plugins\cad
dotnet build -c Release
# 产物 bin\Release\CadJsonPlugin.dll → 复制到 D:\cad\AutoCAD 2021\
```

## 已验证用例

- 2026-10-25 完整示例（7 构件：W1 W2 C1 C2 B1 F1 FURN-1）：status=ok，errors=[0]，模型空间实体数=8，保存 demo-house.dwg。
*（内容由AI生成，仅供参考）*
