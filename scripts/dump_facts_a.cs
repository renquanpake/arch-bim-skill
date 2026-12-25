// arch-bim-skill / dump 段 A：单位 / 标高 / 轴网 / 墙实例 / 墙高分布 / 墙类型与材质
// 由 scripts/mcp_revit.py dump 经 revit_execute_code 执行。
// 输出为 `TAG|k=v|k2=v2` 行文本，直接对接 tools/verify_baseline.py 的 load_dump。
var doc = ctx.Document;
var sb = new System.Text.StringBuilder();
var CI = System.Globalization.CultureInfo.InvariantCulture;

// F1 单位：必须是英文规范名，LabelUtils 在中文版返"毫米"会让 F1 误判
string ul = "?"; string ua = "?";
try {
    var u = doc.GetUnits();
    var f1 = u.GetFormatOptions(SpecTypeId.Length); var id1 = f1.GetUnitTypeId();
    if (id1 == UnitTypeId.Millimeters) ul = "millimeters";
    else if (id1 == UnitTypeId.Meters) ul = "meters";
    else if (id1 == UnitTypeId.FeetFractionalInches) ul = "feetFractionalInches";
    else if (id1 == UnitTypeId.Feet) ul = "feet";
    else ul = LabelUtils.GetLabelForUnit(id1);
    var f2 = u.GetFormatOptions(SpecTypeId.Area); var id2 = f2.GetUnitTypeId();
    if (id2 == UnitTypeId.SquareMeters) ua = "squareMeters";
    else if (id2 == UnitTypeId.SquareFeet) ua = "squareFeet";
    else ua = LabelUtils.GetLabelForUnit(id2);
} catch (Exception ex) { ul = "ERR:" + ex.Message; }
sb.AppendLine("UNITS|Length=" + ul + "|Area=" + ua);

// 标高 / 轴网
foreach (Level lv in new FilteredElementCollector(doc).OfClass(typeof(Level)))
    sb.AppendLine("LEVEL|name=" + lv.Name + "|elev=" + Math.Round(lv.Elevation * 304.8, 1).ToString(CI) + "mm");
foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)))
    sb.AppendLine("GRID|name=" + g.Name);

// 墙实例：高度取"顶约束标高(或用户高度) + 顶偏移 − 底标高 − 底偏移"
var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();
int uncTop = 0; var hDist = new Dictionary<double, int>();
foreach (Wall w in walls) {
    var bl = doc.GetElement(w.LevelId) as Level; double bz = bl != null ? bl.Elevation : 0;
    double boff = 0, toff = 0;
    var pb = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET); if (pb != null) boff = pb.AsDouble();
    var pt = w.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);  if (pt != null) toff = pt.AsDouble();
    var ptop = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
    bool unc = (ptop == null || ptop.AsElementId() == ElementId.InvalidElementId);
    double topz = bz + boff;
    if (!unc) { var tl = doc.GetElement(ptop.AsElementId()) as Level; if (tl != null) topz = tl.Elevation; }
    else { var pu = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM); topz = bz + boff + (pu != null ? pu.AsDouble() : 0); }
    double h = Math.Round((topz + toff - (bz + boff)) * 304.8, 1);
    if (unc) uncTop++;
    double hk = Math.Round(h, 0);
    if (!hDist.ContainsKey(hk)) hDist[hk] = 0;
    hDist[hk] = hDist[hk] + 1;
    sb.AppendLine("WALL|id=" + w.Id.IntegerValue + "|type=" + w.WallType.Name
        + "|level=" + (bl != null ? bl.Name : "?") + "|height=" + h.ToString(CI) + "mm");
    // 矮墙（<=1500mm 固定高度）：女儿墙 / 设备基础。
    // 标杆实测：屋顶层 24 面 200 厚 1200mm 女儿墙走 TopConstraint=未连接 + 用户高度，
    // 这类墙不参与"墙高=标高间距"判定，但必须只出现在顶层标高。
    if (h > 0 && h <= 1500)
        sb.AppendLine("LOW_WALL|id=" + w.Id.IntegerValue + "|level=" + (bl != null ? bl.Name : "?")
            + "|type=" + w.WallType.Name + "|h=" + h.ToString(CI)
            + "|topConst=" + (unc ? "none" : "level"));
}
sb.AppendLine("WALL_FLAGS|unconnectedTop=" + uncTop + "|total=" + walls.Count);
foreach (var kv in hDist)
    sb.AppendLine("WALL_HEIGHT|" + kv.Key.ToString(CI) + "mm=" + kv.Value);

// 墙类型：在用数量 + 复合层首个材质（F7 材质覆盖率）
foreach (WallType wt in new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()) {
    int use = walls.Count(x => x.WallType.Id == wt.Id);
    if (use > 0) sb.AppendLine("WALL_TYPE_USE|" + wt.Name + "=" + use);
    sb.AppendLine("WT|" + wt.Name);
    string mat = "-";
    try {
        var cs = wt.GetCompoundStructure();
        if (cs != null) {
            foreach (var li in cs.GetLayers()) {
                if (li.MaterialId != ElementId.InvalidElementId) {
                    var m = doc.GetElement(li.MaterialId);
                    if (m != null) { mat = m.Name; break; }
                }
            }
        }
    } catch { }
    sb.AppendLine("WT_LAYER|" + wt.Name + "|mat=" + mat);
}
return sb.ToString();
