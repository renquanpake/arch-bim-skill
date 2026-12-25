# -*- coding: utf-8 -*-
"""全量 JSON → 新建 Revit 模型（复刻重建）

流程与踩坑详见 docs/rebuild-from-dump.md。核心顺序（实测 2026-12-21）：
  newdoc(空白中文样板) → A 标高/轴网/墙型/板型/项目信息
  → B 每层：一次调用「墙+洞口」、再一次调用「墙顶约束」
  → C 楼板(外环+内环) → cleanup 删样板多余标高 → save_as → receipt 回执

用法（先确保 Revit 2022 可见常驻、MCP 插件响应）：
  python scripts/rebuild_from_dump.py --json FULL.json --save D:\\out\\新版.rvt --owner 新业主
  python scripts/rebuild_from_dump.py --json FULL.json --owner 新业主 --dry-run --cs-dir out_cs
  python scripts/rebuild_from_dump.py --json FULL.json --owner 新业主 --phases B --only-level 1F
选项：
  --title 项目名（默认取 --save 的文件名）
  --template .rte 模板；给了就先 revit_new_document 新建文档
  --wall-name-fmt 墙型命名格式，默认 "{thick}-{owner}"（源模型是 300-原业主 这种）
  --deadline 秒，默认 1200；每段调用前检查，超时退出码 3
本脚本只建：标高/轴网/墙型/板型/墙/洞口/楼板/项目信息。楼梯栏杆视图明细表不建。
"""
import argparse
import importlib.util
import json
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
FT = 1.0 / 304.8


# ---------------------------------------------------------------- 数据整形

def cs_str_list(names):
    return ", ".join(json.dumps(n, ensure_ascii=False) for n in names)


def cs_doubles(rows):
    return ", ".join("new double[]{%s}" % ", ".join(repr(float(x)) for x in r) for r in rows)


class Dump:
    """把全量 JSON 整形为各阶段 C# 需要的数组。"""

    def __init__(self, path, owner, title, wall_fmt):
        self.d = json.load(open(path, encoding="utf-8"))
        d = self.d
        self.owner = owner
        self.title = title
        self.wall_fmt = wall_fmt
        self.levels = [(l["name"], float(l["elevationMm"])) for l in d["levels"]]
        self.level_names = [n for n, _ in self.levels]
        self.level_elev = dict(self.levels)
        self.grids = d["grids"]
        self.floors = d["floors"]
        self.doors = d.get("doors", [])
        self.windows = d.get("windows", [])
        self.walls_all = d["walls"]

        # 墙厚档（从数据取，升序）
        self.thicks = sorted({int(round(float(w["thicknessMm"]))) for w in self.walls_all})
        self.th_index = {t: i for i, t in enumerate(self.thicks)}

        # 去重：同层 + 同厚度 + 无序端点相同 → 留第一面
        self.walls_by_level = {n: [] for n in self.level_names}
        self.dedup_map = {}          # {level: {原全局下标: 组内下标}}
        seen, removed = set(), 0
        for gi, w in enumerate(self.walls_all):
            lvl = w["level"]
            if lvl not in self.level_elev:
                raise ValueError("wall id=%s 的 level=%r 不在 levels 中" % (w.get("id"), lvl))
            a = (round(float(w["start"]["x"]), 3), round(float(w["start"]["y"]), 3))
            b = (round(float(w["end"]["x"]), 3), round(float(w["end"]["y"]), 3))
            key = (lvl, int(round(float(w["thicknessMm"]))), tuple(sorted((a, b))))
            if key in seen:
                removed += 1
                continue
            seen.add(key)
            self.dedup_map.setdefault(lvl, {})[gi] = len(self.walls_by_level[lvl])
            self.walls_by_level[lvl].append(w)
        self.wall_removed = removed

        # 顶约束名字表
        self.top_names = []
        for w in self.walls_all:
            tc = w.get("topConstraint")
            if tc and tc not in self.top_names:
                self.top_names.append(tc)

        # 洞口按宿主墙所在层分组
        self.wall_id2gi = {w["id"]: i for i, w in enumerate(self.walls_all)}
        self.opens_by_level = {n: [] for n in self.level_names}
        self.opens_orphan = 0
        self.opens_host_missing = 0
        for lst in (self.doors, self.windows):
            for o in lst:
                hw_gi = self.wall_id2gi.get(o.get("hostWallId"))
                if hw_gi is None:
                    self.opens_host_missing += 1
                    continue
                hw = self.walls_all[hw_gi]
                lvl = hw["level"]
                local = self.dedup_map.get(lvl, {}).get(hw_gi, -1)
                if local < 0:
                    self.opens_orphan += 1
                    continue
                self.opens_by_level[lvl].append([
                    float(local),
                    float(o["location"]["x"]), float(o["location"]["y"]),
                    float(o["levelElevMm"]), float(o.get("sillMm") or 0),
                    float(o.get("headMm") or 0), float(o["widthMm"]),
                    0.0,   # 占位：门/窗同处理，不区分
                ])

        # 楼板：类型表 + 每块板 [[lvIdx, tIdx], [x,y,...], ...]
        self.floor_type_names, self.floor_type_thicks = [], []
        self.floor_lv_names, self.floor_rows = [], []
        for f in self.floors:
            tn = f["type"]
            if tn not in self.floor_type_names:
                self.floor_type_names.append(tn)
                self.floor_type_thicks.append(float(f["thicknessMm"]))
            ti = self.floor_type_names.index(tn)
            ln = f["level"]
            if ln not in self.floor_lv_names:
                self.floor_lv_names.append(ln)
            li = self.floor_lv_names.index(ln)
            row = [[float(li), float(ti)]]
            for lp in f["loops"]:
                pts = []
                for p in lp:
                    if p.get("isArc"):
                        raise NotImplementedError("floor id=%s 含弧线段，脚本仅支持直线段" % f.get("id"))
                    pts += [float(p["x"]), float(p["y"])]
                row.append(pts)
            self.floor_rows.append(row)

    def summary(self):
        nw = sum(len(v) for v in self.walls_by_level.values())
        no = sum(len(v) for v in self.opens_by_level.values())
        nh = sum(1 for f in self.floor_rows for _ in f[1:]) - len(self.floor_rows)
        return dict(levels=len(self.levels), grids=len(self.grids), walltypes=len(self.thicks),
                    walls_json=len(self.walls_all), walls_dedup=nw, walls_removed=self.wall_removed,
                    openings=no, openings_host_missing=self.opens_host_missing,
                    openings_orphan=self.opens_orphan,
                    floors=len(self.floor_rows), floor_holes=nh,
                    floor_types=list(zip(self.floor_type_names, self.floor_type_thicks)))

    def wt_names(self):
        return [self.wall_fmt.format(thick=t, owner=self.owner) for t in self.thicks]

    def levels_with_walls(self, only_level=None):
        return [n for n, _ in sorted(self.levels, key=lambda x: x[1])
                if self.walls_by_level.get(n) and (only_level is None or n == only_level)]


# ---------------------------------------------------------------- C# 模板

PH_A = """
var doc = ctx.Document;
Func<double,double> FT = mm => mm / 304.8;
var log = new System.Collections.Generic.List<string>();
int lvOk = 0, gOk = 0, wtOk = 0, ftOk = 0;

var wantLevels = new string[]{ @LEVEL_NAMES@ };
var wantElev = new double[]{ @LEVEL_ELEVS@ };

// 1) 标高（同名跳过）。Revit 2022 只有 Level.Create(doc, elevationFt)
var existLv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
for (int i = 0; i < wantLevels.Length; i++)
{
    if (existLv.Any(x => x.Name == wantLevels[i])) { lvOk++; continue; }
    try {
        var lv = Level.Create(doc, FT(wantElev[i]));
        lv.Name = wantLevels[i];
        lvOk++;
    } catch (Exception ex) { log.Add("level-fail " + wantLevels[i] + ": " + ex.Message); }
}
// 样板自带标高收尾再删（阶段 A 删会炸宿主）
// 2) 轴网
var gridNames = new string[]{ @GRID_NAMES@ };
var gridCoords = new double[][]{ @GRID_COORDS@ };
for (int i = 0; i < gridNames.Length; i++)
{
    try {
        var c = gridCoords[i];
        var g = Grid.Create(doc, Line.CreateBound(new XYZ(FT(c[0]), FT(c[1]), 0), new XYZ(FT(c[2]), FT(c[3]), 0)));
        if (!string.IsNullOrEmpty(gridNames[i])) g.Name = gridNames[i];
        gOk++;
    } catch (Exception ex) { log.Add("grid-fail: " + ex.Message); }
}
// 3) 墙型：厚度-业主
var basicWt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
    .FirstOrDefault(x => x.Kind == WallKind.Basic);
if (basicWt == null) return "ERROR: 样板无 Basic 墙类型";
var wtThicks = new double[]{ @WT_THICKS@ };
var wtNames = new string[]{ @WT_NAMES@ };
for (int i = 0; i < wtThicks.Length; i++)
{
    var t = wtThicks[i]; string nm = wtNames[i];
    var hit = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == nm);
    if (hit == null)
    {
        try {
            var dup = basicWt.Duplicate(nm) as WallType;
            var cs = dup.GetCompoundStructure();
            if (cs != null) { cs.SetLayerWidth(0, FT(t)); dup.SetCompoundStructure(cs); }
            log.Add("walltype " + nm + " layers=" + (cs != null ? cs.LayerCount.ToString() : "?"));
            wtOk++;
        } catch (Exception ex) { log.Add("walltype-fail " + nm + ": " + ex.Message); }
    }
    else { log.Add("walltype-exists " + nm); wtOk++; }
}
// 4) 板型（不存在则复制样板第一种板型改厚）
var basicFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault();
var ftNames = new string[]{ @FT_NAMES@ };
var ftThicks = new double[]{ @FT_THICKS@ };
for (int i = 0; i < ftNames.Length; i++)
{
    string nm = ftNames[i];
    var hit = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(x => x.Name == nm);
    if (hit == null && basicFt != null)
    {
        try {
            var dup = basicFt.Duplicate(nm) as FloorType;
            var cs = dup.GetCompoundStructure();
            if (cs != null) { cs.SetLayerWidth(0, FT(ftThicks[i])); dup.SetCompoundStructure(cs); }
            log.Add("floorType " + nm + " layers=" + (cs != null ? cs.LayerCount.ToString() : "?"));
            ftOk++;
        } catch (Exception ex) { log.Add("floorType-fail " + nm + ": " + ex.Message); }
    }
    else { ftOk++; }
}
// 5) 项目信息
try {
    var pi = doc.ProjectInformation;
    foreach (Parameter p in pi.Parameters)
    {
        try {
            if (p.StorageType != StorageType.String || p.IsReadOnly) continue;
            string dn = p.Definition.Name;
            if (dn == "项目名称" || dn == "工程名称" || dn == "Project Name") p.Set(@TITLE@);
            else if (dn == "客户名称" || dn == "业主" || dn == "Owner" || dn == "Client") p.Set(@OWNER_LIT@);
        } catch { }
    }
} catch { }
return "A|lv=" + lvOk + "/" + wantLevels.Length + " grids=" + gOk + "/" + gridNames.Length
    + " walltypes=" + wtOk + "/" + wtNames.Length + " floorTypes=" + ftOk + "/" + ftNames.Length
    + "\\n" + string.Join("\\n", log);
"""

# 每个阶段共用的公共前缀：可寻址的 wallByGeo（端点坐标 mm 取整、无序）
COMMON_B = """
var doc = ctx.Document;
Func<double,double> FT = mm => mm / 304.8;
var log = new System.Collections.Generic.List<string>();
var lvAll = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
    .GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First());
var lv = lvAll[@LV@];
var wtNames = new string[]{ @WTN@ };
var wtMap = new System.Collections.Generic.Dictionary<int, WallType>();
for (int i = 0; i < wtNames.Length; i++)
{
    var hit = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == wtNames[i]);
    if (hit == null) { log.Add("MISSING-WALLTYPE " + wtNames[i]); }
    else wtMap[i] = hit;
}
var walls = new double[][]{ @WALLS@ };
var wallByGeo = new System.Collections.Generic.Dictionary<string, Wall>();
foreach (var wl in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().Cast<Wall>())
{
    var loc = wl.Location as LocationCurve;
    if (loc == null) continue;
    var ln = loc.Curve as Line;
    if (ln == null) continue;
    var a = ln.Evaluate(0, true); var b = ln.Evaluate(1, true);
    string pa = Math.Round(a.X * 3048).ToString() + "," + Math.Round(a.Y * 3048).ToString();
    string pb = Math.Round(b.X * 3048).ToString() + "," + Math.Round(b.Y * 3048).ToString();
    string key = pa.CompareTo(pb) <= 0 ? pa + "|" + pb : pb + "|" + pa;
    wallByGeo[key] = wl;
}
Func<int, Wall> findWall = k =>
{
    var r = walls[k];
    string pa = Math.Round(FT(r[0]) * 3048).ToString() + "," + Math.Round(FT(r[1]) * 3048).ToString();
    string pb = Math.Round(FT(r[2]) * 3048).ToString() + "," + Math.Round(FT(r[3]) * 3048).ToString();
    string key = pa.CompareTo(pb) <= 0 ? pa + "|" + pb : pb + "|" + pa;
    Wall found = null;
    wallByGeo.TryGetValue(key, out found);
    return found;
};
"""

PH_B_MAIN = """
// 硬规则：墙与洞口必须在同一事务（同一次 revit_execute_code）里建；墙顶约束下一次调用再设。
int wOk = 0, wFail = 0, oOk = 0, oFail = 0, oSkip = 0;
for (int i = 0; i < walls.Length; i++)
{
    var r = walls[i];
    try {
        if (r[4] < 0 || r[4] >= wtNames.Length || !wtMap.ContainsKey((int)r[4])) { wFail++; log.Add("wall-fail-noType[" + i + "]"); continue; }
        var p1 = new XYZ(FT(r[0]), FT(r[1]), 0);
        var p2 = new XYZ(FT(r[2]), FT(r[3]), 0);
        if (p1.DistanceTo(p2) < FT(1)) { wFail++; log.Add("wall-skip-zerolen[" + i + "]"); continue; }
        double h0 = r[6] > 0 ? r[6] : 2900;
        var w = Wall.Create(doc, Line.CreateBound(p1, p2), wtMap[(int)r[4]].Id, lv.Id, FT(h0), 0, false, false);
        wOk++;
    } catch (Exception ex) { wFail++; log.Add("wall-fail[" + i + "]: " + ex.Message); }
}
// 墙不能取名 → 建完按端点几何重建字典
foreach (var wl in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().Cast<Wall>())
{
    var loc = wl.Location as LocationCurve;
    if (loc == null) continue;
    var ln = loc.Curve as Line;
    if (ln == null) continue;
    var a = ln.Evaluate(0, true); var b = ln.Evaluate(1, true);
    string pa = Math.Round(a.X * 3048).ToString() + "," + Math.Round(a.Y * 3048).ToString();
    string pb = Math.Round(b.X * 3048).ToString() + "," + Math.Round(b.Y * 3048).ToString();
    string key = pa.CompareTo(pb) <= 0 ? pa + "|" + pb : pb + "|" + pa;
    wallByGeo[key] = wl;
}
var opens = new double[][]{ @OPENS@ };
foreach (var o in opens)
{
    try {
        int host = (int)o[0];
        if (host < 0 || host >= walls.Length) { oSkip++; continue; }
        var wall = findWall(host);
        if (wall == null) { oSkip++; log.Add("open-skip-noHost[" + host + "]"); continue; }
        double z0 = FT(o[3] + o[4]);     // 楼层标高 + 窗台
        double z1 = FT(o[3] + o[5]);     // 楼层标高 + 洞顶
        if (z1 <= z0 + FT(10)) { oSkip++; continue; }
        var wr = walls[host];
        var s = new XYZ(FT(wr[0]), FT(wr[1]), 0);
        var e = new XYZ(FT(wr[2]), FT(wr[3]), 0);
        var v = e.Subtract(s);
        double L = v.GetLength();
        if (L < FT(120)) { oSkip++; continue; }
        var dir = v.Divide(L);
        double t = new XYZ(FT(o[1]), FT(o[2]), 0).Subtract(s).DotProduct(dir);
        double half = FT(o[6]) / 2.0;
        double mrg = FT(40);
        double w0 = Math.Min(half * 2.0, L - 2 * mrg);
        if (w0 < FT(100)) { oSkip++; log.Add("open-skip-narrow[" + host + "]"); continue; }
        double tc = Math.Min(Math.Max(t, mrg + w0 / 2), L - mrg - w0 / 2);
        double lo = tc - w0 / 2, hi = tc + w0 / 2;
        var c1 = s.Add(dir.Multiply(lo));
        var c3 = s.Add(dir.Multiply(hi));
        // 两点重载：矩形对角点（z 不同）；曲边轮廓不被支持
        doc.Create.NewOpening(wall,
            new XYZ(c1.X, c1.Y, z0), new XYZ(c3.X, c3.Y, z1));
        oOk++;
    } catch (Exception ex) { oFail++; log.Add("open-exc[" + o[0] + "]: " + ex.Message); }
}
return @LV@ + "|main w=" + wOk + "/" + (wOk + wFail) + " o=" + oOk + "/" + (oOk + oFail + oSkip)
    + " fail=" + oFail + " skip=" + oSkip + "\\n" + string.Join("\\n", log.Take(30));
"""

PH_B_TOP = """
// 单独事务：只设墙顶约束（WALL_HEIGHT_TYPE + WALL_TOP_OFFSET）
var topNames = new string[]{ @TOPN@ };
var topLvs = new Level[topNames.Length];
for (int i = 0; i < topNames.Length; i++) { if (lvAll.ContainsKey(topNames[i])) topLvs[i] = lvAll[topNames[i]]; }
int tOk = 0, tFail = 0;
for (int i = 0; i < walls.Length; i++)
{
    var r = walls[i];
    if (r[5] < 0 || r[5] >= topLvs.Length || topLvs[(int)r[5]] == null) continue;
    var wall = findWall(i);
    if (wall == null) { tFail++; log.Add("top-noWall[" + i + "]"); continue; }
    try {
        var pH = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
        if (pH != null && !pH.IsReadOnly) pH.Set(topLvs[(int)r[5]].Id);
        var pO = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
        if (pO != null && !pO.IsReadOnly) pO.Set(FT(r[7]));
        tOk++;
    } catch (Exception ex) { tFail++; log.Add("top-fail[" + i + "]: " + ex.Message); }
}
return @LV@ + "|top t=" + tOk + " fail=" + tFail + "\\n" + string.Join("\\n", log.Take(30));
"""

PH_C = """
var doc = ctx.Document;
Func<double,double> FT = mm => mm / 304.8;
var log = new System.Collections.Generic.List<string>();
int fOk = 0, fFail = 0;
var lvAll = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
    .GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First());
var ftNames = new string[]{ @FT_NAMES@ };
var ftMap = new System.Collections.Generic.Dictionary<int, FloorType>();
for (int i = 0; i < ftNames.Length; i++)
{
    var hit = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(x => x.Name == ftNames[i]);
    if (hit == null) log.Add("MISSING-FLOOR-TYPE " + ftNames[i]); else ftMap[i] = hit;
}
var lvNames = new string[]{ @LV_NAMES@ };
var floors = new double[][][]{ @FLOOR_ROWS@ };
foreach (var f in floors)
{
    try {
        int li = (int)f[0][0]; int ti = (int)f[0][1];
        if (!ftMap.ContainsKey(ti)) { fFail++; log.Add("floor-fail-noType"); continue; }
        var loops = new System.Collections.Generic.List<CurveLoop>();
        for (int k = 1; k < f.Length; k++)
        {
            var pts = f[k];
            int n = pts.Length / 2;
            if (n < 3) continue;
            var xs = new List<XYZ>();
            for (int j = 0; j < n; j++) xs.Add(new XYZ(FT(pts[2 * j]), FT(pts[2 * j + 1]), 0));
            var cl = new System.Collections.Generic.List<Curve>();
            for (int j = 0; j < n; j++) cl.Add(Line.CreateBound(xs[j], xs[(j + 1) %% n]));
            loops.Add(CurveLoop.Create(cl));
        }
        if (loops.Count == 0) { fFail++; log.Add("floor-fail-noloop"); continue; }
        Floor.Create(doc, loops, ftMap[ti].Id, lvAll[lvNames[li]].Id);   // 首环外环，其余洞
        fOk++;
    } catch (Exception ex) { fFail++; log.Add("floor-fail: " + ex.Message); }
}
return "C|floors=" + fOk + "/" + (fOk + fFail) + "\\n" + string.Join("\\n", log.Take(30));
"""

PH_CLEANUP = """
var doc = ctx.Document;
var log = new System.Collections.Generic.List<string>();
var want = new System.Collections.Generic.HashSet<string>(new string[]{ @LEVEL_NAMES@ });
var drop = new System.Collections.Generic.List<Level>();
foreach (var l in new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList())
    if (!want.Contains(l.Name)) drop.Add(l);
if (drop.Count == 0) return "cleanup: no extra template levels";
var dropIds = new System.Collections.Generic.HashSet<ElementId>();
foreach (var l in drop) dropIds.Add(l.Id);
// 先删挂在这些标高上的图纸视口；枚举先物化再删
var delViews = new System.Collections.Generic.List<ElementId>();
foreach (Viewport v in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().ToList())
    if (dropIds.Contains(v.LevelId)) delViews.Add(v.Id);
foreach (var id in delViews) { try { doc.Delete(id); } catch { } }
int lvDel = 0;
foreach (var l in drop)
{
    try { doc.Delete(l.Id); lvDel++; log.Add("deleted level " + l.Name); }
    catch (Exception ex) { log.Add("lv-fail " + l.Name + ": " + ex.Message); }
}
return "cleanup: views=" + delViews.Count + " levels=" + lvDel + "/" + drop.Count + "\\n" + string.Join("\\n", log.Take(30));
"""

PH_RECEIPT = """
var doc = ctx.Document;
int nLv = 0, nGrid = 0, nWall = 0, nFloor = 0, nWt = 0;
foreach (Level l in new FilteredElementCollector(doc).OfClass(typeof(Level))) nLv++;
foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid))) nGrid++;
nWall = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().GetElementCount();
nFloor = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Floors).WhereElementIsNotElementType().GetElementCount();
foreach (WallType w in new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>())
    if (w.Name.Contains(@OWNER_LIT@)) nWt++;
return "RECEIPT levels=" + nLv + " grids=" + nGrid + " walls=" + nWall + " floors=" + nFloor + " ownerWallTypes=" + nWt + " doc=" + doc.Title;
"""


# ---------------------------------------------------------------- 生成器

def gen_A(D):
    s = PH_A
    s = s.replace("@LEVEL_NAMES@", cs_str_list(D.level_names))
    s = s.replace("@LEVEL_ELEVS@", ", ".join(repr(e) for _, e in D.levels))
    s = s.replace("@GRID_NAMES@", cs_str_list([g["name"] for g in D.grids]))
    s = s.replace("@GRID_COORDS@", ", ".join(
        "new double[]{%s}" % ", ".join(repr(float(x)) for x in
                                       [g["start"]["x"], g["start"]["y"], g["end"]["x"], g["end"]["y"]])
        for g in D.grids))
    s = s.replace("@WT_THICKS@", ", ".join(str(t) for t in D.thicks))
    s = s.replace("@WT_NAMES@", cs_str_list(D.wt_names()))
    s = s.replace("@FT_NAMES@", cs_str_list(D.floor_type_names))
    s = s.replace("@FT_THICKS@", ", ".join(repr(float(x)) for x in D.floor_type_thicks))
    s = s.replace("@TITLE@", json.dumps(D.title, ensure_ascii=False))
    s = s.replace("@OWNER_LIT@", json.dumps(D.owner, ensure_ascii=False))
    return s


def b_rows(D, level):
    ws = D.walls_by_level[level]
    rows = []
    for w in ws:
        tc = w.get("topConstraint")
        top_i = D.top_names.index(tc) if tc in D.top_names else -1
        rows.append([
            float(w["start"]["x"]), float(w["start"]["y"]),
            float(w["end"]["x"]), float(w["end"]["y"]),
            float(D.th_index[int(round(float(w["thicknessMm"])))]),
            float(top_i),
            float(w.get("unconnectedHeightMm") or 0),
            float(w.get("topOffsetMm") or 0),
        ])
    return rows


def b_common(D, level):
    return (COMMON_B
            .replace("@LV@", json.dumps(level, ensure_ascii=False))
            .replace("@WTN@", cs_str_list(D.wt_names()))
            .replace("@WALLS@", cs_doubles(b_rows(D, level))))


def gen_B_main(D, level):
    ops = cs_doubles(D.opens_by_level[level])
    lj = json.dumps(level, ensure_ascii=False)
    body = PH_B_MAIN.replace("@OPENS@", ops).replace("@LV@", lj)
    return b_common(D, level).replace("@OPENS@", ops) + body


def gen_B_top(D, level):
    tops = cs_str_list(D.top_names)
    lj = json.dumps(level, ensure_ascii=False)
    body = PH_B_TOP.replace("@TOPN@", tops).replace("@LV@", lj)
    return b_common(D, level).replace("@TOPN@", tops) + body


def gen_C(D):
    s = PH_C
    s = s.replace("@FT_NAMES@", cs_str_list(D.floor_type_names))
    s = s.replace("@LV_NAMES@", cs_str_list(D.floor_lv_names))
    rows = []
    for frow in D.floor_rows:
        parts = ["new double[]{%s}" % ", ".join(repr(float(x)) for x in sub) for sub in frow]
        rows.append("new double[][]{ " + ", ".join(parts) + " }")
    s = s.replace("@FLOOR_ROWS@", ", ".join(rows))
    # PH_C 里用了 `(j + 1) %% n`：模板不是 % 格式化，这里还原成 C# 的 %
    s = s.replace("%% n", "% n")
    return s


def gen_cleanup(D):
    return PH_CLEANUP.replace("@LEVEL_NAMES@", cs_str_list(D.level_names))


def gen_receipt(D):
    return PH_RECEIPT.replace("@OWNER_LIT@", json.dumps(D.owner, ensure_ascii=False))


# ---------------------------------------------------------------- 执行

def load_mcp():
    spec = importlib.util.spec_from_file_location("mcp_revit", os.path.join(HERE, "mcp_revit.py"))
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


class Runner:
    def __init__(self, D, save_path, template, deadline):
        self.D, self.save_path, self.template = D, save_path, template
        self.t0 = time.time()
        self.deadline = deadline
        self.m = load_mcp()
        self.cli = self.m.McpClient()

    def left(self):
        return self.deadline - (time.time() - self.t0)

    def guard(self, label):
        if self.deadline and self.left() <= 0:
            print("DEADLINE-EXCEEDED (%ss) before %s" % (self.deadline, label), flush=True)
            sys.exit(3)

    def run_cs(self, label, cs, timeout=600, accept_rollback_prefix=None):
        self.guard(label)
        r = self.m.run_write_tool(self.cli, "revit_execute_code", {"code": cs}, timeout=timeout)
        txt = r["text"]
        try:
            env = json.loads(txt)
        except Exception:
            env = {}
        data = env.get("data") or {}
        committed = data.get("committed")
        rv = data.get("returnValue")
        el = time.time() - self.t0
        print("[%6.1fs] %-18s committed=%s rolled=%s rv=%s" % (
            el, label, committed, data.get("rolledBack"), (str(rv) if rv is not None else "(null)")[:220]), flush=True)
        ok = (not r["isError"]) and (committed is True or (
            accept_rollback_prefix is not None and isinstance(rv, str) and rv.startswith(accept_rollback_prefix)))
        if data.get("needsConfirmation"):
            ok = False
        if not ok:
            print("---- FAILED ----", flush=True)
            print("message:", env.get("message"), flush=True)
            for f in (data.get("failures") or [])[:8]:
                print("failure:", json.dumps(f, ensure_ascii=False)[:400], flush=True)
            for dg in (data.get("diagnostics") or [])[:12]:
                print("diag:", json.dumps(dg, ensure_ascii=False)[:400], flush=True)
            if not env:
                print(txt[:3000], flush=True)
            raise SystemExit(2)
        return rv or ""

    def active_title(self):
        r = self.cli.call("revit_documents", {}, timeout=60)
        try:
            env = json.loads(r["text"])
            docs_ = env.get("data") or []
            for x in docs_:
                if isinstance(x, dict) and x.get("isActive"):
                    return x.get("title")
        except Exception:
            pass
        return None

    def cmd_newdoc(self):
        self.guard("newdoc")
        args = {"template": self.template, "kind": "project", "activate": True}
        r = self.m.run_write_tool(self.cli, "revit_new_document", args, timeout=300)
        try:
            env = json.loads(r["text"]); ok = env.get("success") and not r["isError"]
        except Exception:
            ok = not r["isError"]
        print("[%6.1fs] newdoc ok=%s title=%s" % (time.time() - self.t0, ok, self.active_title()), flush=True)
        if not ok:
            print(r["text"][:2000], flush=True)
            raise SystemExit(2)

    def cmd_A(self):
        self.run_cs("A", gen_A(self.D), 180)

    def levels_with_walls(self, only_level=None):
        return [n for n, _ in sorted(self.D.levels, key=lambda x: x[1])
                if self.D.walls_by_level.get(n) and (only_level is None or n == only_level)]

    def cmd_B(self, only_level=None):
        for lvl in self.D.levels_with_walls(only_level):
            self.run_cs("B1 %s" % lvl, gen_B_main(self.D, lvl), 300)
            rows = b_rows(self.D, lvl)
            if any(r[5] >= 0 for r in rows):
                self.run_cs("B2 %s" % lvl, gen_B_top(self.D, lvl), 300)
            else:
                print("[%6.1fs] B2 %-15s skipped (no topConstraint walls)" % (time.time() - self.t0, lvl), flush=True)

    def cmd_C(self):
        if self.D.floor_rows:
            self.run_cs("C floors", gen_C(self.D), 300)

    def cmd_cleanup(self):
        v = self.run_cs("cleanup", gen_cleanup(self.D), 180,
                        accept_rollback_prefix="cleanup: no extra template levels")
        for line in v.splitlines():
            print("    " + line, flush=True)

    def cmd_save(self):
        self.guard("save")
        title = self.active_title()
        if not title:
            print("save: no active document title", flush=True); raise SystemExit(2)
        r = self.m.run_write_tool(self.cli, "revit_save_document",
                                  {"document": title, "save_as": self.save_path}, timeout=300)
        try:
            env = json.loads(r["text"]); ok = bool((env.get("data") or {}).get("saved"))
        except Exception:
            ok = False
        print("[%6.1fs] save saved=%s path=%s" % (time.time() - self.t0, ok,
              (env.get("data") or {}).get("path") if isinstance(env, dict) else "?"), flush=True)
        if not ok or r["isError"]:
            print(r["text"][:2000], flush=True); raise SystemExit(2)

    def cmd_receipt(self):
        v = self.run_cs("receipt", gen_receipt(self.D), 120)
        print("    " + v, flush=True)

    def close(self):
        try:
            self.cli.close()
        except Exception:
            pass


def main(argv=None):
    ap = argparse.ArgumentParser(description="全量 JSON → 新建 Revit 模型（复刻重建）")
    ap.add_argument("--json", required=True, help="全量 JSON 路径")
    ap.add_argument("--owner", required=True, help="新业主姓名（墙型 100-<姓名>）")
    ap.add_argument("--save", help="另存为目标 .rvt 路径")
    ap.add_argument("--title", help="项目名，默认取 --save 文件名")
    ap.add_argument("--template", help="先 revit_new_document；默认 D:\\Revit 2022\\Templates\\Default_M_CHS.rte")
    ap.add_argument("--wall-name-fmt", default="{thick}-{owner}")
    ap.add_argument("--phases", default="all", help="all 或逗号列表: A,B,C,cleanup,save,receipt,newdoc")
    ap.add_argument("--only-level", help="只跑 B 的某一层（断点续跑）")
    ap.add_argument("--deadline", type=int, default=1200, help="总秒数，调用前检查，超时退出码 3")
    ap.add_argument("--dry-run", action="store_true", help="只生成 C# 到 --cs-dir，不连 Revit")
    ap.add_argument("--cs-dir", default="rebuild_cs")
    a = ap.parse_args(argv)

    if not a.save and not a.dry_run:
        ap.error("--save 必填（除非 --dry-run）")
    title = a.title or (os.path.splitext(os.path.basename(a.save))[0] if a.save else "rebuild")
    D = Dump(a.json, a.owner, title, a.wall_name_fmt)
    print("DATA:", json.dumps(D.summary(), ensure_ascii=False), flush=True)

    if a.dry_run:
        os.makedirs(a.cs_dir, exist_ok=True)
        files = {"A.cs": gen_A(D), "C.cs": gen_C(D), "cleanup.cs": gen_cleanup(D), "receipt.cs": gen_receipt(D)}
        for lvl in D.levels_with_walls(a.only_level):
            files["B1_%s.cs" % lvl] = gen_B_main(D, lvl)
            files["B2_%s.cs" % lvl] = gen_B_top(D, lvl)
        for fn, cs in files.items():
            with open(os.path.join(a.cs_dir, fn), "w", encoding="utf-8") as fh:
                fh.write(cs)
        print("DRY-RUN wrote %d C# files -> %s" % (len(files), os.path.abspath(a.cs_dir)), flush=True)
        return 0

    phases = ["A", "B", "C", "cleanup", "save", "receipt"] if a.phases == "all" else [x.strip() for x in a.phases.split(",")]
    template = a.template or r"D:\Revit 2022\Templates\Default_M_CHS.rte"
    R = Runner(D, a.save, template, a.deadline)
    try:
        if "newdoc" in phases or (a.phases == "all" and a.template):
            R.cmd_newdoc()
        for p in phases:
            if p == "A": R.cmd_A()
            elif p == "B": R.cmd_B(a.only_level)
            elif p == "C": R.cmd_C()
            elif p == "cleanup": R.cmd_cleanup()
            elif p == "save": R.cmd_save()
            elif p == "receipt": R.cmd_receipt()
            elif p == "newdoc": pass
            else: raise SystemExit("unknown phase: " + p)
        print("DONE in %.1fs" % (time.time() - R.t0), flush=True)
        return 0
    finally:
        R.close()


if __name__ == "__main__":
    sys.exit(main())
