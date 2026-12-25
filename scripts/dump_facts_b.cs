// arch-bim-skill / dump 段 B：门窗 / 类别计数 / 视图 / 明细表 / 材质 / 对象样式 / 项目信息
// 由 scripts/mcp_revit.py dump 经 revit_execute_code 执行。
// 输出为 `TAG|k=v|k2=v2` 行文本，直接对接 tools/verify_baseline.py 的 load_dump。
var doc = ctx.Document;
var sb = new System.Text.StringBuilder();
var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();

// F4 门窗：真实族实例数（不是类型数）
int nDoor = 0, nWin = 0;
foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType()) nDoor++;
foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Windows).WhereElementIsNotElementType()) nWin++;
sb.AppendLine("OPENING|OST_Doors|count=" + nDoor);
sb.AppendLine("OPENING|OST_Windows|count=" + nWin);

// H5 门窗类型名（规格码 M0923 / C1514 / FM甲0923）
foreach (FamilySymbol s in new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
        .Where(x => x.Category != null && x.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Doors))
    sb.AppendLine("OPENING_TYPE|OST_Doors::" + s.Name);
foreach (FamilySymbol s in new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
        .Where(x => x.Category != null && x.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Windows))
    sb.AppendLine("OPENING_TYPE|OST_Windows::" + s.Name);

int nStair = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Stairs).WhereElementIsNotElementType().GetElementCount();
int nRail  = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StairsRailing).WhereElementIsNotElementType().GetElementCount();
int nFloor = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Floors).WhereElementIsNotElementType().GetElementCount();
int nGen   = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GenericModel).WhereElementIsNotElementType().GetElementCount();
int nOpen  = new FilteredElementCollector(doc).OfClass(typeof(Opening)).GetElementCount();
int nDim   = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Dimensions).WhereElementIsNotElementType().GetElementCount();
int nMat   = new FilteredElementCollector(doc).OfClass(typeof(Material)).GetElementCount();
int nSched = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).GetElementCount();
int nGrid  = new FilteredElementCollector(doc).OfClass(typeof(Grid)).GetElementCount();

// H7 门窗标记：按被标记构件的类别分门/窗
int nDoorTag = 0, nWinTag = 0;
foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
        .Where(x => !x.IsTemplate && x.ViewType == ViewType.FloorPlan)) {
    try {
        foreach (IndependentTag t in new FilteredElementCollector(doc, v.Id).OfClass(typeof(IndependentTag))) {
            var ids = t.GetTaggedLocalElementIds();
            if (ids == null) continue;
            foreach (var id in ids) {
                var el = doc.GetElement(id);
                if (el == null || el.Category == null) continue;
                int c = el.Category.Id.IntegerValue;
                if (c == (int)BuiltInCategory.OST_Doors) nDoorTag++;
                else if (c == (int)BuiltInCategory.OST_Windows) nWinTag++;
            }
        }
    } catch { }
}

sb.AppendLine("CAT|墙=" + walls.Count);
sb.AppendLine("CAT|门=" + nDoor);
sb.AppendLine("CAT|窗=" + nWin);
sb.AppendLine("CAT|楼梯=" + nStair);
sb.AppendLine("CAT|栏杆=" + nRail);
sb.AppendLine("CAT|楼板=" + nFloor);
sb.AppendLine("CAT|常规模型=" + nGen);
sb.AppendLine("CAT|矩形直墙洞口=" + nOpen);
sb.AppendLine("CAT|尺寸标注=" + nDim);
sb.AppendLine("CAT|自动绘制尺寸标注=0");
sb.AppendLine("CAT|材质=" + nMat);
sb.AppendLine("CAT|明细表=" + nSched);
sb.AppendLine("CAT|轴网=" + nGrid);
sb.AppendLine("CAT|门标记=" + nDoorTag);
sb.AppendLine("CAT|窗标记=" + nWinTag);

// H1/H2 视图与类型构成
int nView = 0;
foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(x => !x.IsTemplate)) {
    nView++;
    sb.AppendLine("VIEW|" + v.Name);
    sb.AppendLine("VIEW_ITEM|" + v.ViewType.ToString() + "|name=" + v.Name + "|scale=" + v.Scale);
}
sb.AppendLine("CAT|视图=" + nView);

// H4/F6 明细表与材质
foreach (ViewSchedule vs in new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>())
    if (!vs.IsTemplate) sb.AppendLine("SCHEDULE|name=" + vs.Name);
foreach (Material m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()) {
    sb.AppendLine("MATERIAL|name=" + m.Name);
    sb.AppendLine("MAT|name=" + m.Name);
}

// M3 对象样式线宽
foreach (var bic in new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors,
                            BuiltInCategory.OST_Windows, BuiltInCategory.OST_Floors }) {
    Category cat = null;
    try { cat = doc.Settings.Categories.get_Item(bic); } catch { }
    if (cat == null) continue;
    string lw = "-";
    try { lw = cat.GetLineWeight(GraphicsStyleType.Projection).ToString(); } catch { }
    sb.AppendLine("OBJSTYLE|" + cat.Name + "|lineWeight=" + lw);
}

// M2 项目信息（BuiltInParameter 无 PROJECT_OWNER，取 NAME/NUMBER 两个标准参数）
string piName = "", piNum = "";
try {
    var pn = doc.ProjectInformation.get_Parameter(BuiltInParameter.PROJECT_NAME);
    if (pn != null) piName = pn.AsString();
    var pnum = doc.ProjectInformation.get_Parameter(BuiltInParameter.PROJECT_NUMBER);
    if (pnum != null) piNum = pnum.AsString();
} catch { }
sb.AppendLine("PI|Name=" + (piName ?? "") + "|Number=" + (piNum ?? ""));
return sb.ToString();
