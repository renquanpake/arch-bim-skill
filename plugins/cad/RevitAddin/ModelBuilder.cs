using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitAddin
{
    /// <summary>
    /// JSON 元素协议 -> Revit 模型。与 CAD 侧 CadJsonPlugin 同构：
    /// 单位统一毫米（内部换算英尺）；支持 wall/column/beam/floor/roof/door/window/polyline2d/text2d/openings。
    /// </summary>
    internal class ModelBuilder
    {
        public const double MmToFt = 1.0 / 304.8;
        public const double Ft3ToM3 = 0.028316846592;

        private readonly Document _doc;
        private readonly Level _level;
        private readonly ElementId _textTypeId;
        private readonly List<string> _created = new List<string>();
        private readonly List<string> _errors = new List<string>();
        private readonly HashSet<ElementId> _ids = new HashSet<ElementId>();
        private readonly List<string> _skipped = new List<string>();
        private readonly Dictionary<string, int> _typeCounts = new Dictionary<string, int>();
        private readonly Dictionary<int, ElementId> _wallTypeCache = new Dictionary<int, ElementId>();
        private int _openingsCount;
        private readonly double _tol;
        private double _volumeFt3;

        public ModelBuilder(Document doc)
        {
            _doc = doc;
            _level = GetBaseLevel(doc);
            _textTypeId = GetTextTypeId(doc);
            // Revit 最短曲线容差（约 0.8mm），放大 2 倍做安全边界
            _tol = Math.Max(doc.Application.ShortCurveTolerance * 2.0, 1e-4);
        }

        /// <summary>构件因几何退化（如 CAD 侧 0.6mm 的踏步细线）被跳过，不计为错误</summary>
        private class SkipElementException : Exception
        {
            public SkipElementException(string msg) : base(msg) { }
        }

        public Dictionary<string, object> Build(Dictionary<string, object> request)
        {
            var elements = Json.Arr(Json.Get(request, "elements"));
            int ok = 0;
            int linksCreated = 0;
            // 标高必须先建：墙体按自身底标高归层（LevelFor）
            int levelsCreated = 0;
            try { levelsCreated = CreateLevels(Json.Arr(Json.Get(request, "levels"))); }
            catch (Exception ex) { _errors.Add("levels: " + ex.Message); }
            if (elements != null)
            {
                using (Transaction tr = new Transaction(_doc, "Marvis AI Modeling"))
                {
                    // 无头批处理：警告全部吞掉；错误尽量就地删除失败图元，避免模态框阻塞
                    var fho = tr.GetFailureHandlingOptions();
                    fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                    fho.SetForcedModalHandling(false);
                    fho.SetClearAfterRollback(true);
                    tr.SetFailureHandlingOptions(fho);
                    tr.Start();
                    foreach (var raw in elements)
                    {
                        var el = raw as Dictionary<string, object>;
                        if (el == null) continue;
                        string type = (Json.Str(el, "type", "") ?? "").Trim().ToLowerInvariant();
                        string name = Json.Str(el, "name", type);
                        try
                        {
                            switch (type)
                            {
                                case "wall": CreateWall(el, name); break;
                                case "column": CreateColumn(el, name); break;
                                case "beam": CreateBeam(el, name); break;
                                case "box": CreateBox(el, name); break;
                                case "floor": CreateSlab(el, name, BuiltInCategory.OST_Floors); break;
                                case "roof": CreateRoof(el, name); break;
                                case "door": CreatePanel(el, name, BuiltInCategory.OST_Doors); break;
                                case "window": CreatePanel(el, name, BuiltInCategory.OST_Windows); break;
                                case "polyline2d": CreatePolyline2d(el, name); break;
                                case "text2d": CreateText2d(el, name); break;
                                case "link": CreateLink(el, name); break;
                                default: throw new Exception("unsupported type: " + type);
                            }
                            ok++;
                            _created.Add(name);
                            int tc;
                            _typeCounts.TryGetValue(type, out tc);
                            _typeCounts[type] = tc + 1;
                            Config.Log("OK " + name + " (" + type + ")");
                        }
                        catch (SkipElementException sx)
                        {
                            _skipped.Add(name + ":" + type);
                            Config.Log("SKIP " + name + " (" + type + ") " + sx.Message);
                        }
                        catch (Exception ex)
                        {
                            _errors.Add(name + ":" + type + " " + ex.Message);
                            Config.Log("FAIL " + name + " (" + type + ") " + ex.Message);
                        }
                    }
                    // DXF 链接必须在事务内（Revit 禁止无事务修改文档）
                    try
                    {
                        var linkRaw = Json.Arr(Json.Get(request, "links"));
                        if (linkRaw != null)
                        {
                            foreach (var raw in linkRaw)
                            {
                                var ld = raw as Dictionary<string, object>;
                                if (ld == null) continue;
                                CreateLink(ld, Json.Str(ld, "name", "link"));
                                linksCreated++;
                            }
                        }
                    }
                    catch (Exception ex) { _errors.Add("links: " + ex.Message); }
                    tr.Commit();
                }
            }

            int roomsCreated = 0, gridsCreated = 0;
            try { roomsCreated = CreateRooms(Json.Arr(Json.Get(request, "rooms")), levelsCreated); }
            catch (Exception ex) { _errors.Add("rooms: " + ex.Message); }
            try { gridsCreated = CreateGrids(Json.Get(request, "grids")); }
            catch (Exception ex) { _errors.Add("grids: " + ex.Message); }
            int drawingsCreated = 0;
            try { drawingsCreated = CreateDrawings(Json.Get(request, "drawings")); }
            catch (Exception ex) { _errors.Add("drawings: " + ex.Message); }

            var r = new Dictionary<string, object>();
            r["status"] = _errors.Count == 0 ? "ok" : (ok > 0 ? "partial" : "error");
            r["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            r["created"] = _created;
            r["errors"] = _errors;
            r["entityCount"] = _ids.Count;
            r["volumeM3"] = Math.Round(_volumeFt3 * Ft3ToM3, 4);
            r["count"] = ok;
            r["byType"] = _typeCounts;
            r["openings"] = _openingsCount;
            r["skipped"] = _skipped;
            r["skippedCount"] = _skipped.Count;
            r["levelsCreated"] = levelsCreated;
            r["roomsCreated"] = roomsCreated;
            r["gridsCreated"] = gridsCreated;
            r["drawingsCreated"] = drawingsCreated;
            r["linksCreated"] = linksCreated;
            Config.Log("Build 完成: ok=" + ok + ", errors=" + _errors.Count + ", skipped=" + _skipped.Count +
                       ", volumeFt3=" + _volumeFt3 + ", volumeM3=" + r["volumeM3"]);
            return r;
        }        // ---------- elements ----------

        private void CreateWall(Dictionary<string, object> el, string name)
        {
            double[] s = Json.NumArr(el, "start", 2);
            double[] e = Json.NumArr(el, "end", 2);
            if (s == null || e == null)
            {
                // 兼容 CAD 侧 wall schema: basePoint + angle(rad) + length
                double[] bp = Json.NumArr(el, "basePoint", 2);
                double wlen = Json.Num(el, "length", 0);
                double ang = Json.Num(el, "angle", 0);
                if (bp == null || wlen <= 0) throw new Exception("wall missing start/end or basePoint+length");
                s = new[] { bp[0], bp[1], 0.0 };
                e = new[] { bp[0] + wlen * Math.Cos(ang), bp[1] + wlen * Math.Sin(ang), 0.0 };
            }
            double height = Json.Num(el, "height", 3000) * MmToFt;
            double thicknessMm = Json.Num(el, "thickness", 200);
            double thickness = thicknessMm * MmToFt;
            ElementId wallTypeId = GetOrCreateWallType(thicknessMm);
            // 逐层墙：brief 的 basePoint[2] / elevation 就是本层底标高（mm）
            double baseZ = (s.Length > 2 ? s[2] : Json.Num(el, "elevation", 0)) * MmToFt;

            XYZ p1 = new XYZ(s[0] * MmToFt, s[1] * MmToFt, 0);
            XYZ p2 = new XYZ(e[0] * MmToFt, e[1] * MmToFt, 0);
            double len = p1.DistanceTo(p2);
            if (len <= _tol) throw new Exception("wall length invalid");

            // openings: offset / width / sillHeight / height (mm, offset from start along wall)
            var ops = new List<double[]>();
            var arr = Json.Arr(Json.Get(el, "openings"));
            if (arr != null)
            {
                foreach (var o in arr)
                {
                    var od = o as Dictionary<string, object>;
                    if (od == null) continue;
                    double off = Json.Num(od, "offset", Json.Num(od, "startX", 0)) * MmToFt;
                    double wid = Json.Num(od, "width", 0) * MmToFt;
                    double sill = Json.Num(od, "sillHeight", Json.Num(od, "sill", 0)) * MmToFt;
                    double h = Json.Num(od, "height", 2000) * MmToFt;
                    if (wid <= 0) continue;
                    ops.Add(new[] { off, off + wid, sill, h });
                }
                ops.Sort((a, b) => a[0].CompareTo(b[0]));
            }

            // 1) full-height wall segments between openings
            double cursor = 0;
            var spans = new List<double[]>();
            foreach (var o in ops)
            {
                double a = Math.Max(0, Math.Min(o[0], len));
                if (a - cursor > _tol) spans.Add(new[] { cursor, a, 0.0, height });
                cursor = Math.Max(cursor, Math.Min(o[1], len));
            }
            if (len - cursor > _tol) spans.Add(new[] { cursor, len, 0.0, height });

            // 2) lintel segments above each opening
            foreach (var o in ops)
            {
                double top = o[2] + o[3];
                if (height - top > _tol && Math.Min(o[1], len) - Math.Min(o[0], len) > _tol)
                    spans.Add(new[] { Math.Min(o[0], len), Math.Min(o[1], len), top, height - top });
            }

            // 3) 窗下墙：sill > 0 的洞口下方补一段（否则 Revit 里窗洞一路通到地面）
            foreach (var o in ops)
            {
                if (o[2] > _tol && Math.Min(o[1], len) - Math.Min(o[0], len) > _tol)
                    spans.Add(new[] { Math.Min(o[0], len), Math.Min(o[1], len), 0.0, o[2] });
            }

            _openingsCount += ops.Count;
            int idx = 0;
            foreach (var sp in spans)
            {
                if (sp[1] - sp[0] <= _tol) continue;
                XYZ a = PointAt(p1, p2, sp[0] / len);
                XYZ b = PointAt(p1, p2, sp[1] / len);
                if (a.DistanceTo(b) <= _tol) continue;
                Level lvSeg = LevelFor(baseZ);
                Wall wall = Wall.Create(_doc, Line.CreateBound(a, b), wallTypeId, lvSeg.Id,
                                        sp[3], baseZ - lvSeg.Elevation + sp[2], false, false);
                DisableJoin(wall);
                TagWall(wall, name, idx, thicknessMm, sp[1] - sp[0], baseZ);
                _ids.Add(wall.Id);
                _volumeFt3 += (sp[1] - sp[0]) * thickness * (sp[3] - sp[2]);
                idx++;
            }
            if (idx == 0)
            {
                // 兜底：洞口覆盖整面墙时，按整墙创建（不切洞）
                Level lvFull = LevelFor(baseZ);
                Wall full = Wall.Create(_doc, Line.CreateBound(p1, p2), wallTypeId, lvFull.Id,
                                        height, baseZ - lvFull.Elevation, false, false);
                DisableJoin(full);
                TagWall(full, name, 0, thicknessMm, len, baseZ);
                _ids.Add(full.Id);
                _volumeFt3 += len * thickness * height;
                Config.Log("WARN " + name + " 洞口覆盖整墙，已按整墙创建");
            }
        }

        /// <summary>按厚度取/建墙类型：类型名 = "{厚度mm}郭一岩"，宽度 = 厚度</summary>
        private ElementId GetOrCreateWallType(double widthMm)
        {
            int mm = (int)(Math.Round(widthMm / 10.0) * 10);   // 取整到 10mm，避免 99.6 之类零碎厚度
            if (mm < 20) mm = 20;
            ElementId cached;
            if (_wallTypeCache.TryGetValue(mm, out cached)) return cached;

            string typeName = mm + "郭一岩";
            WallType wt = new FilteredElementCollector(_doc).OfClass(typeof(WallType))
                .Cast<WallType>().FirstOrDefault(t => t.Name == typeName);
            if (wt == null)
            {
                WallType baseType = new FilteredElementCollector(_doc).OfClass(typeof(WallType))
                    .Cast<WallType>().FirstOrDefault(t => t.Kind == WallKind.Basic);
                if (baseType == null) throw new Exception("doc 内无基本墙类型，无法建墙");
                wt = baseType.Duplicate(typeName) as WallType;
                if (wt == null) throw new Exception("复制墙类型失败: " + typeName);
            }
            Parameter wp = wt.get_Parameter(BuiltInParameter.WALL_ATTR_WIDTH_PARAM);
            if (wp != null && !wp.IsReadOnly)
            {
                try { wp.Set(mm * MmToFt); } catch (Exception ex) { Config.Log("WARN 墙厚设置失败 " + typeName + ": " + ex.Message); }
            }
            _wallTypeCache[mm] = wt.Id;
            Config.Log("WALLTYPE " + typeName + " width=" + mm + "mm id=" + wt.Id.IntegerValue);
            return wt.Id;
        }

        /// <summary>给墙写数据：类型名已是「厚度+郭一岩」，实例再补 Mark 与注释（长度/底标高）</summary>
        private void TagWall(Wall wall, string name, int idx, double thicknessMm, double lenFt, double baseZft)
        {
            int mm = (int)(Math.Round(thicknessMm / 10.0) * 10);
            Parameter cm = wall.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (cm != null && !cm.IsReadOnly)
                cm.Set(string.Format("{0}#{1} 厚{2} L{3} 底{4}", name, idx, mm,
                                     Math.Round(lenFt / MmToFt), Math.Round(baseZft / MmToFt)));
            Parameter mk = wall.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
            if (mk != null && !mk.IsReadOnly) mk.Set(mm + "郭一岩");
        }

        private void CreateColumn(Dictionary<string, object> el, string name)
        {
            double[] bp = Json.NumArr(el, "basePoint", 2) ?? new double[] { 0, 0, 0 };
            double w = Json.Num(el, "width", 400) * MmToFt;
            double d = Json.Num(el, "depth", 400) * MmToFt;
            double h = Json.Num(el, "height", 3000) * MmToFt;
            double x = bp[0] * MmToFt, y = bp[1] * MmToFt, z = (bp.Length > 2 ? bp[2] : 0) * MmToFt;
            Solid solid = Extrude(RectLoop(x - w / 2, y - d / 2, w, d, z), h);
            AddShape(solid, BuiltInCategory.OST_Columns, name);
            _volumeFt3 += w * d * h;
        }        private void CreateBeam(Dictionary<string, object> el, string name)
        {
            double[] s = Json.NumArr(el, "start", 2);
            double[] e = Json.NumArr(el, "end", 2);
            if (s == null || e == null)
            {
                // 兼容 CAD 侧 schema: basePoint + angle(rad) + length
                double[] bp = Json.NumArr(el, "basePoint", 2);
                double blen = Json.Num(el, "length", 0);
                double bang = Json.Num(el, "angle", 0);
                if (bp == null || blen <= 0) throw new Exception("beam missing start/end or basePoint+length");
                s = new[] { bp[0], bp[1], 0.0 };
                e = new[] { bp[0] + blen * Math.Cos(bang), bp[1] + blen * Math.Sin(bang), 0.0 };
            }
            double bw = Json.Num(el, "width", 300) * MmToFt;
            double bh = Json.Num(el, "height", 600) * MmToFt;
            double z = Json.Num(el, "elevation", 0) * MmToFt;
            XYZ p1 = new XYZ(s[0] * MmToFt, s[1] * MmToFt, z);
            XYZ p2 = new XYZ(e[0] * MmToFt, e[1] * MmToFt, z);
            XYZ dir = (p2 - p1).Normalize();
            XYZ up = XYZ.BasisZ;
            double len = p1.DistanceTo(p2);
            if (len <= 1e-6) throw new Exception("beam length invalid");
            XYZ n = dir.CrossProduct(up).Normalize();
            XYZ[] pts = new XYZ[]
            {
                p1 + n * (bw / 2) - up * bh,
                p2 + n * (bw / 2) - up * bh,
                p2 - n * (bw / 2) - up * bh,
                p1 - n * (bw / 2) - up * bh
            };
            var loop = new List<Curve>();
            for (int i = 0; i < 4; i++) loop.Add(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
            Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(
                new List<CurveLoop> { CurveLoop.Create(loop) }, up, bh);
            AddShape(solid, BuiltInCategory.OST_StructuralFraming, name);
            _volumeFt3 += bw * bh * len;
        }

        /// <summary>通用实体方块：basePoint 为最小角点（左下底），与 AutoCAD 侧 CreateBoxEx 同语义。
        /// 供楼梯踏步等离散体使用，直接出 DirectShape 实体，不依赖楼梯族。</summary>
        private void CreateBox(Dictionary<string, object> el, string name)
        {
            double[] bp = Json.NumArr(el, "basePoint", 2) ?? new double[] { 0, 0, 0 };
            double w = Json.Num(el, "width", 1.0) * MmToFt;
            double d = Json.Num(el, "depth", 1.0) * MmToFt;
            double h = Json.Num(el, "height", 1.0) * MmToFt;
            double x = bp[0] * MmToFt;
            double y = bp[1] * MmToFt;
            double z = (bp.Length > 2 ? bp[2] : 0) * MmToFt;
            double ang = Json.Num(el, "angle", 0);
            if (w <= _tol || d <= _tol || h <= _tol)
                throw new SkipElementException("box 尺寸低于 Revit 容差");
            CurveLoop loop = RectLoop(x, y, w, d, z);
            if (Math.Abs(ang) > 1e-9)
            {
                // 绕 box 底面中心旋转（与 CAD 侧 CreateBoxEx 同语义）
                double cx = x + w / 2.0, cy = y + d / 2.0;
                double ca = Math.Cos(ang), sa = Math.Sin(ang);
                var pts = new XYZ[]
                {
                    new XYZ(x, y, z), new XYZ(x + w, y, z),
                    new XYZ(x + w, y + d, z), new XYZ(x, y + d, z)
                };
                var rot = new List<Curve>();
                for (int i = 0; i < 4; i++)
                {
                    XYZ a = Rot(pts[i], cx, cy, ca, sa);
                    XYZ b = Rot(pts[(i + 1) % 4], cx, cy, ca, sa);
                    rot.Add(Line.CreateBound(a, b));
                }
                loop = CurveLoop.Create(rot);
            }
            Solid solid = Extrude(loop, h);
            AddShape(solid, BuiltInCategory.OST_GenericModel, name);
            _volumeFt3 += w * d * h;
        }

        private static XYZ Rot(XYZ p, double cx, double cy, double ca, double sa)
        {
            double dx = p.X - cx, dy = p.Y - cy;
            return new XYZ(cx + dx * ca - dy * sa, cy + dx * sa + dy * ca, p.Z);
        }

        /// <summary>坡屋顶：在 YZ 平面建截面（gable/shed/flat），沿 +X 拉伸成棱柱，
        /// 与 CAD 侧 CreateRoof 同几何（此前误用平板，导致体积少 20%）。</summary>
        private void CreateRoof(Dictionary<string, object> el, string name)
        {
            var pts = ReadPoints(Json.Get(el, "outline"));
            if (pts.Count < 3) throw new Exception("roof outline invalid");
            double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
            double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
            double W = maxY - minY, L = maxX - minX;
            if (W <= _tol || L <= _tol) throw new Exception("roof outline degenerate");

            double th = Json.Num(el, "thickness", 0.12) * MmToFt;
            double hh = Json.Num(el, "height", 1.5) * MmToFt;
            double z = Json.Num(el, "elevation", 0) * MmToFt;
            string rt = (Json.Str(el, "roofType", "gable") ?? "gable").ToLowerInvariant();

            var yz = new List<XYZ>();
            if (rt == "flat")
            {
                yz.Add(new XYZ(0, 0, z)); yz.Add(new XYZ(0, W, z));
                yz.Add(new XYZ(0, W, z + th)); yz.Add(new XYZ(0, 0, z + th));
            }
            else if (rt == "shed")
            {
                yz.Add(new XYZ(0, 0, z)); yz.Add(new XYZ(0, W, z));
                yz.Add(new XYZ(0, W, z + hh + th)); yz.Add(new XYZ(0, 0, z + th));
            }
            else
            {
                yz.Add(new XYZ(0, 0, z)); yz.Add(new XYZ(0, W, z));
                yz.Add(new XYZ(0, W, z + th)); yz.Add(new XYZ(0, W / 2.0, z + hh));
                yz.Add(new XYZ(0, 0, z + th));
            }

            var curves = new List<Curve>();
            for (int i = 0; i < yz.Count; i++)
                curves.Add(Line.CreateBound(yz[i], yz[(i + 1) % yz.Count]));
            Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(
                new List<CurveLoop> { CurveLoop.Create(curves) }, XYZ.BasisX, L);
            solid = SolidUtils.CreateTransformed(solid, Transform.CreateTranslation(new XYZ(minX, minY, 0)));
            AddShape(solid, BuiltInCategory.OST_Roofs, name);

            // 体积按截面 shoelace × 长度
            double area = 0;
            for (int i = 0; i < yz.Count; i++)
            {
                XYZ a = yz[i], b = yz[(i + 1) % yz.Count];
                area += a.Y * b.Z - b.Y * a.Z;
            }
            _volumeFt3 += Math.Abs(area / 2.0) * L;
        }

        private void CreateSlab(Dictionary<string, object> el, string name, BuiltInCategory cat)
        {
            var pts = ReadPoints(Json.Get(el, "outline"));
            if (pts.Count < 3) throw new Exception("outline vertices insufficient");
            double th = Json.Num(el, "thickness", 150) * MmToFt;
            double z = Json.Num(el, "elevation", 0) * MmToFt;
            var curves = new List<Curve>();
            for (int i = 0; i < pts.Count; i++)
            {
                XYZ a = pts[i]; XYZ b = pts[(i + 1) % pts.Count];
                if (a.DistanceTo(b) <= 1e-6) continue;
                curves.Add(Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z)));
            }
            if (curves.Count < 3) throw new Exception("outline invalid");
            var loops = new List<CurveLoop> { CurveLoop.Create(curves) };
            var holeArr = Json.Get(el, "holes") as List<object>;
            if (holeArr != null)
            {
                foreach (var h in holeArr)
                {
                    var hp = ReadPoints(h);
                    if (hp == null || hp.Count < 3) continue;
                    var hc = new List<Curve>();
                    for (int k = hp.Count - 1; k >= 0; k--)
                    {
                        XYZ a2 = hp[k]; XYZ b2 = hp[(k - 1 + hp.Count) % hp.Count];
                        if (a2.DistanceTo(b2) <= 1e-6) continue;
                        hc.Add(Line.CreateBound(new XYZ(a2.X, a2.Y, z), new XYZ(b2.X, b2.Y, z)));
                    }
                    if (hc.Count >= 3) loops.Add(CurveLoop.Create(hc));
                }
            }
            Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, th);
            AddShape(solid, cat, name);
            double area = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                XYZ A = pts[i], B = pts[(i + 1) % pts.Count];
                area += A.X * B.Y - B.X * A.Y;
            }
            _volumeFt3 += Math.Abs(area / 2.0) * th;
        }

        private void CreatePanel(Dictionary<string, object> el, string name, BuiltInCategory cat)
        {
            double[] pos = Json.NumArr(el, "position", 2);
            double w = Json.Num(el, "width", 900) * MmToFt;
            double h = Json.Num(el, "height", 2100) * MmToFt;
            double th = Json.Num(el, "thickness", 80) * MmToFt;
            double x = (pos != null ? pos[0] : 0) * MmToFt;
            double y = (pos != null ? pos[1] : 0) * MmToFt;
            double z = (pos != null && pos.Length > 2 ? pos[2] : Json.Num(el, "elevation", 0)) * MmToFt;
            Solid solid = Extrude(RectLoop(x - w / 2, y - th / 2, w, th, z), h);
            AddShape(solid, cat, name);
            _volumeFt3 += w * th * h;
        }        private void CreateLink(Dictionary<string, object> el, string name)
        {
            string path = Json.Str(el, "path", null);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new Exception("link 文件不存在: " + path);

            string levelName = Json.Str(el, "levelName", null);
            double[] pos = Json.NumArr(el, "position", 3);
            double unit = Json.Num(el, "unit", 1.0);
            bool visible = Json.Bool(el, "visible", true);

            Level lvl = null;
            if (!string.IsNullOrEmpty(levelName))
            {
                lvl = new FilteredElementCollector(_doc).OfClass(typeof(Level)).Cast<Level>()
                    .FirstOrDefault(x => string.Equals(x.Name, levelName, StringComparison.OrdinalIgnoreCase));
                if (lvl == null) throw new Exception("link 标高不存在: " + levelName);
            }

            var opt = new DWGImportOptions
            {
                AutoCorrectAlmostVHLines = false,
                VisibleLayersOnly = true,
                OrientToView = false,
                ThisViewOnly = false,
                Placement = ImportPlacement.Origin,
                ColorMode = ImportColorMode.BlackAndWhite,
                Unit = ImportUnit.Millimeter,
            };
            ElementId viewId = null;
            View view = null;
            if (lvl != null)
            {
                view = new FilteredElementCollector(_doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && v.GenLevel.Id.Equals(lvl.Id));
                if (view != null) viewId = view.Id;
            }
            ElementId tid;
            bool linked = _doc.Link(path, opt, view, out tid);
            if (!linked || tid == ElementId.InvalidElementId)
                throw new Exception("link 失败: " + path);
            var inst = _doc.GetElement(tid) as ImportInstance;
            if (inst == null) throw new Exception("link 未产生 ImportInstance: " + path);
            var c = inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (c != null && !c.IsReadOnly) c.Set("MARVIS_LINK:" + Path.GetFileName(path));
            _ids.Add(inst.Id);
            Config.Log("LINK " + name + " " + path);
        }

        private int CreateLinks(object[] raw)
        {
            if (raw == null) return 0;
            int n = 0;
            foreach (var el in raw)
            {
                var d = el as Dictionary<string, object>;
                if (d == null) continue;
                CreateLink(d, Json.Str(d, "name", "link"));
                n++;
            }
            return n;
        }

        private void CreatePolyline2d(Dictionary<string, object> el, string name)
        {
            var pts = ReadPoints(Json.Get(el, "points"));
            if (pts.Count < 2) throw new Exception("polyline2d vertices insufficient");
            double z = Json.Num(el, "elevation", 0) * MmToFt;
            var lines = new List<GeometryObject>();
            var clean = new List<XYZ>();
            foreach (var p in pts)
            {
                if (clean.Count == 0 || clean[clean.Count - 1].DistanceTo(p) > _tol) clean.Add(p);
            }
            for (int i = 0; i < clean.Count - 1; i++)
            {
                XYZ a = new XYZ(clean[i].X, clean[i].Y, z), b = new XYZ(clean[i + 1].X, clean[i + 1].Y, z);
                if (a.DistanceTo(b) <= _tol) continue;
                lines.Add(Line.CreateBound(a, b));
            }
            if (clean.Count > 2 && clean[clean.Count - 1].DistanceTo(clean[0]) > _tol)
                lines.Add(Line.CreateBound(new XYZ(clean[clean.Count - 1].X, clean[clean.Count - 1].Y, z),
                                           new XYZ(clean[0].X, clean[0].Y, z)));
            if (lines.Count == 0) throw new SkipElementException("线段长度均低于 Revit 容差");
            DirectShape ds = DirectShape.CreateElement(_doc, new ElementId(BuiltInCategory.OST_GenericModel));
            ds.ApplicationId = "Marvis";
            ds.ApplicationDataId = name;
            ds.SetShape(lines);
            _ids.Add(ds.Id);
        }

        private void CreateText2d(Dictionary<string, object> el, string name)
        {
            string text = Json.Str(el, "text", "");
            if (string.IsNullOrEmpty(text)) throw new Exception("text2d missing text");
            double[] pos = Json.NumArr(el, "position", 2) ?? Json.NumArr(el, "insertPoint", 2);
            if (pos == null) throw new Exception("text2d missing position/insertPoint");
            double z = (pos.Length > 2 ? pos[2] : 0) * MmToFt;
            View view = GetTextView();
            if (view == null) throw new Exception("no plan view available");
            TextNote note = TextNote.Create(_doc, view.Id,
                new XYZ(pos[0] * MmToFt, pos[1] * MmToFt, z), text,
                _textTypeId ?? ElementId.InvalidElementId);
            _ids.Add(note.Id);
        }

        // ---------- levels / rooms / grids ----------

        private readonly List<Level> _levels = new List<Level>();

        /// <summary>按 request.levels（mm 标高）建楼层；已存在同名/同标高则复用</summary>
        private int CreateLevels(object[] specs)
        {
            _levels.Clear();
            _levels.AddRange(new FilteredElementCollector(_doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation));
            int created = 0;
            if (specs == null) return 0;
            using (Transaction tr = new Transaction(_doc, "Marvis Levels"))
            {
                var fho = tr.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                fho.SetForcedModalHandling(false);
                tr.SetFailureHandlingOptions(fho);
                tr.Start();
                foreach (var raw in specs)
                {
                    var d = raw as Dictionary<string, object>;
                    if (d == null) continue;
                    double elev = Json.Num(d, "elevation", 0) * MmToFt;
                    string name = Json.Str(d, "name", null);
                    Level exist = _levels.FirstOrDefault(l => Math.Abs(l.Elevation - elev) < 1e-4);
                    if (exist != null)
                    {
                        // 同标高已存在：仅在目标名未被其他标高占用时改名
                        if (!string.IsNullOrEmpty(name) && exist.Name != name
                            && !_levels.Any(l => l.Id != exist.Id && l.Name == name))
                        {
                            try { exist.Name = name; } catch (Exception ex) { Config.Log("LEVELRENAME FAIL " + exist.Name + "->" + name + " " + ex.Message); }
                        }
                        continue;
                    }
                    exist = Level.Create(_doc, elev);
                    if (!string.IsNullOrEmpty(name))
                    {
                        // 目标名被其他标高的旧标高占用 → 先把旧标高改名腾出名称
                        var clash = _levels.FirstOrDefault(l => l.Name == name);
                        if (clash != null && clash.Id != exist.Id)
                        {
                            string oldName = name + "__seed";
                            int n = 1;
                            while (_levels.Any(l => l.Name == oldName)) oldName = name + "__seed" + (++n);
                            try { clash.Name = oldName; Config.Log("LEVELRENAME seed " + name + "->" + oldName); }
                            catch (Exception ex) { Config.Log("LEVELRENAME seed FAIL " + ex.Message); }
                        }
                        try { exist.Name = name; }
                        catch (Exception ex) { Config.Log("LEVELNAME FAIL " + name + " " + ex.Message); }
                    }
                    _levels.Add(exist);
                    created++;
                }
                tr.Commit();
            }
            _levels.Sort((a, b) => a.Elevation.CompareTo(b.Elevation));
            foreach (var l in _levels) Config.Log("LEVEL " + l.Name + " @" + Math.Round(l.Elevation * 304.8, 1) + "mm");
            Config.Log("Levels: 现有 " + _levels.Count + "，新建 " + created);
            return created;
        }

        /// <summary>按 request.rooms 建房间：name/number/level/center(mm)</summary>
        private int CreateRooms(object[] specs, int levelsCreated)
        {
            if (specs == null) return 0;
            int created = 0;
            using (Transaction tr = new Transaction(_doc, "Marvis Rooms"))
            {
                var fho = tr.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                fho.SetForcedModalHandling(false);
                tr.SetFailureHandlingOptions(fho);
                tr.Start();
                foreach (var raw in specs)
                {
                    var d = raw as Dictionary<string, object>;
                    if (d == null) continue;
                    int lvIdx = (int)Json.Num(d, "level", 0);
                    if (lvIdx < 0 || lvIdx >= _levels.Count) continue;
                    Level level = _levels[lvIdx];
                    double[] c = Json.NumArr(d, "center", 2);
                    if (c == null) continue;
                    try
                    {
                        Room room = _doc.Create.NewRoom(level, new UV(c[0] * MmToFt, c[1] * MmToFt));
                        string nm = Json.Str(d, "name", null);
                        string no = Json.Str(d, "number", null);
                        if (!string.IsNullOrEmpty(nm)) { var p = room.get_Parameter(BuiltInParameter.ROOM_NAME); if (p != null && !p.IsReadOnly) p.Set(nm); }
                        if (!string.IsNullOrEmpty(no)) { var p = room.get_Parameter(BuiltInParameter.ROOM_NUMBER); if (p != null && !p.IsReadOnly) p.Set(no); }
                        _ids.Add(room.Id);
                        created++;
                    }
                    catch (Exception ex) { Config.Log("ROOM 失败 " + Json.Str(d, "name", "?") + ": " + ex.Message); }
                }
                tr.Commit();
            }
            Config.Log("Rooms 创建: " + created);
            return created;
        }

        /// <summary>按 request.grids {x:[],y:[]}（mm）建轴网</summary>
        private int CreateGrids(object raw)
        {
            var d = raw as Dictionary<string, object>;
            if (d == null) return 0;
            double[] xs = Json.NumArr(d, "x", 1);
            double[] ys = Json.NumArr(d, "y", 1);
            if (ys == null || ys.Length < 2) return 0;
            double ymin = ys[0] * MmToFt, ymax = ys[ys.Length - 1] * MmToFt;
            double xmin = (xs != null && xs.Length > 0) ? xs[0] * MmToFt : 0;
            double xmax = (xs != null && xs.Length > 0) ? xs[xs.Length - 1] * MmToFt : 0;
            int created = 0;
            using (Transaction tr = new Transaction(_doc, "Marvis Grids"))
            {
                var fho = tr.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                fho.SetForcedModalHandling(false);
                tr.SetFailureHandlingOptions(fho);
                tr.Start();
                if (xs != null)
                {
                    for (int i = 0; i < xs.Length; i++)
                    {
                        double x = xs[i] * MmToFt;
                        if (ymax - ymin <= 1e-6) continue;
                        Grid g = Grid.Create(_doc, Line.CreateBound(new XYZ(x, ymin, 0), new XYZ(x, ymax, 0)));
                        g.Name = (i + 1).ToString();
                        created++;
                    }
                }
                for (int i = 0; i < ys.Length; i++)
                {
                    double y = ys[i] * MmToFt;
                    if (xmax - xmin <= 1e-6) continue;
                    Grid g = Grid.Create(_doc, Line.CreateBound(new XYZ(xmin, y, 0), new XYZ(xmax, y, 0)));
                    g.Name = ((char)('A' + i)).ToString();
                    created++;
                }
                tr.Commit();
            }
            Config.Log("Grids 创建: " + created);
            return created;
        }

        /// <summary>用包围盒建 1 个 1-1 剖面（立面由 CAD 侧 --elevations 出）。</summary>
        private List<ViewSection> BuildElevationsSections()
        {
            var result = new List<ViewSection>();
            double minx = double.MaxValue, maxx = double.MinValue, miny = double.MaxValue, maxy = double.MinValue, minz = 0, maxz = 0;
            foreach (Element e in new FilteredElementCollector(_doc).WhereElementIsNotElementType())
            {
                BoundingBoxXYZ bb = null;
                try { bb = e.get_BoundingBox(null); } catch { }
                if (bb == null) continue;
                if (bb.Min.X < minx) minx = bb.Min.X; if (bb.Max.X > maxx) maxx = bb.Max.X;
                if (bb.Min.Y < miny) miny = bb.Min.Y; if (bb.Max.Y > maxy) maxy = bb.Max.Y;
                if (bb.Min.Z < minz) minz = bb.Min.Z; if (bb.Max.Z > maxz) maxz = bb.Max.Z;
            }
            if (minx > maxx) return result;
            var secType = new FilteredElementCollector(_doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(x => x.ViewFamily == ViewFamily.Section);
            if (secType == null) return result;
            double mx = (maxx - minx), my = (maxy - miny), mz = (maxz - minz);
            using (Transaction tr = new Transaction(_doc, "Marvis Section"))
            {
                var fho = tr.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                fho.SetForcedModalHandling(false); tr.SetFailureHandlingOptions(fho);
                tr.Start();
                try
                {
                    var bb = new BoundingBoxXYZ { Enabled = true };
                    bb.Min = new XYZ(minx - mx * 0.2, miny - my * 0.5, minz - 1.0);
                    bb.Max = new XYZ(maxx + mx * 0.2, maxy + my * 0.5, maxz + mz * 0.3 + 2.0);
                    ViewSection sec = ViewSection.CreateSection(_doc, secType.Id, bb);
                    sec.Name = "SECT-1-1";
                    result.Add(sec);
                }
                catch (Exception ex) { Config.Log("SECTION 失败: " + ex.Message); }
                tr.Commit();
            }
            return result;
        }

        /// <summary>按楼层创建平面视图并导出 DWG（2D 每层一张）</summary>
        private int CreateDrawings(object raw)
        {
            var d = raw as Dictionary<string, object>;
            if (d == null) return 0;
            string dir = Json.Str(d, "dir", null);
            if (string.IsNullOrEmpty(dir)) return 0;
            System.IO.Directory.CreateDirectory(dir);
            var vf = new FilteredElementCollector(_doc).OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>().FirstOrDefault(x => x.ViewFamily == ViewFamily.FloorPlan);
            if (vf == null) { Config.Log("drawings: 无楼层平面视图类型"); return 0; }

            var created = new List<ViewPlan>();
            using (Transaction tr = new Transaction(_doc, "Marvis Drawings"))
            {
                var fho = tr.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                fho.SetForcedModalHandling(false);
                tr.SetFailureHandlingOptions(fho);
                tr.Start();
                foreach (var lv in _levels)
                {
                    try
                    {
                        ViewPlan vp = ViewPlan.Create(_doc, vf.Id, lv.Id);
                        vp.Name = "PLAN-" + lv.Name;
                        vp.DetailLevel = ViewDetailLevel.Fine;
                        created.Add(vp);
                    }
                    catch (Exception ex) { Config.Log("PLAN 创建失败 " + lv.Name + ": " + ex.Message); }
                }
                tr.Commit();
            }

            var opt = new DWGExportOptions { FileVersion = ACADVersion.R2018 };
            int n = 0;
            foreach (var vp in created)
            {
                try { _doc.Export(dir, vp.Name, new List<ElementId> { vp.Id }, opt); n++; }
                catch (Exception ex) { Config.Log("DWG 导出失败 " + vp.Name + ": " + ex.Message); }
            }

            // 立面 + 剖面（失败不影响已导出的平面）
            var sections = BuildElevationsSections();
            foreach (ViewSection v in sections)
            {
                try { _doc.Export(dir, v.Name, new List<ElementId> { v.Id }, opt); n++; }
                catch (Exception ex) { Config.Log("DWG 导出失败 " + v.Name + ": " + ex.Message); }
            }

            // ---- 原生图纸：ViewSheet + 标题栏族 + Viewport + 图纸级导出 ----
            if (Json.Bool(d, "sheets", false))
            {
                try
                {
                    FamilySymbol tb = new FilteredElementCollector(_doc)
                        .OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilySymbol))
                        .Cast<FamilySymbol>().FirstOrDefault();
                    ElementId tbId = tb != null ? tb.Id : ElementId.InvalidElementId;
                    if (tb == null) Config.Log("sheets: 无标题栏族，改用手绘图签");
                    {
                        int scale = (int)Json.Num(d, "scale", 100);
                        var sheets = new List<ViewSheet>();
                        using (Transaction tr = new Transaction(_doc, "Marvis Sheets"))
                        {
                            var fho = tr.GetFailureHandlingOptions();
                            fho.SetFailuresPreprocessor(new WarningSwallower(_errors));
                            fho.SetForcedModalHandling(false);
                            tr.SetFailureHandlingOptions(fho);
                            tr.Start();
                            for (int i = 0; i < created.Count; i++)
                            {
                                try
                                {
                                    ViewSheet sh = ViewSheet.Create(_doc, tbId);
                                    sh.SheetNumber = "A-1" + (i + 1).ToString("00");
                                    sh.Name = created[i].Name;
                                    try { created[i].Scale = scale; } catch { }
                                    Viewport.Create(_doc, sh.Id, created[i].Id, new XYZ(0.30, 1.10, 0));
                                    if (tb == null) DrawSheetTitleBlock(sh);
                                    sheets.Add(sh);
                                }
                                catch (Exception ex) { Config.Log("SHEET 失败 L" + i + ": " + ex.Message); }
                            }
                            if (sections.Count > 0 && sheets.Count > 0)
                            {
                                try
                                {
                                    try { sections[0].Scale = scale; } catch { }
                                    Viewport.Create(_doc, sheets[0].Id, sections[0].Id, new XYZ(1.30, 1.10, 0));
                                }
                                catch (Exception ex) { Config.Log("SHEET 剖面布置失败: " + ex.Message); }
                            }
                            tr.Commit();
                        }
                        foreach (var sh in sheets)
                        {
                            try { _doc.Export(dir, "SHEET-" + sh.SheetNumber, new List<ElementId> { sh.Id }, opt); n++; }
                            catch (Exception ex) { Config.Log("SHEET 导出失败 " + sh.SheetNumber + ": " + ex.Message); }
                        }
                        Config.Log("Sheets: " + sheets.Count + " 张（标题栏 " + (tb != null ? tb.Name : "手绘") + "）");
                    }
                }
                catch (Exception ex) { Config.Log("sheets 段异常: " + ex.Message); }
            }

            Config.Log("Drawings 导出 " + n + " -> " + dir);
            return n;
        }

        /// <summary>无标题栏族时，在图纸右下角用详图线+文字画图签（A1 220x70mm）。</summary>
        private void DrawSheetTitleBlock(ViewSheet sh)
        {
            try
            {
                double sw = 2.7585, shh = 1.9488;          // A1 841x594mm → ft
                double w = 0.722, h = 0.230, m = 0.03;     // 220x70mm
                double x0 = sw - m - w, y0 = m;
                double x1 = x0 + w, y1 = y0 + h;
                var pts = new[]
                {
                    new XYZ(x0, y0, 0), new XYZ(x1, y0, 0),
                    new XYZ(x1, y1, 0), new XYZ(x0, y1, 0)
                };
                for (int i = 0; i < 4; i++)
                    _doc.Create.NewDetailCurve(sh, Line.CreateBound(pts[i], pts[(i + 1) % 4]));
                for (int r = 1; r <= 2; r++)
                {
                    double yy = y0 + h * r / 3.0;
                    _doc.Create.NewDetailCurve(sh, Line.CreateBound(new XYZ(x0, yy, 0), new XYZ(x1, yy, 0)));
                }
                _doc.Create.NewDetailCurve(sh, Line.CreateBound(
                    new XYZ(x0 + w * 0.42, y0, 0), new XYZ(x0 + w * 0.42, y1, 0)));

                double th = 0.0098;                        // 3mm
                string nm = sh.Name ?? "";
                var tid = _textTypeId ?? ElementId.InvalidElementId;
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + 0.006, y1 - 0.020, 0), "工程: " + nm, tid);
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + 0.006, y0 + h / 3.0 + 0.008, 0), "图名: " + nm, tid);
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + 0.006, y0 + 0.008, 0), "阶段: 方案", tid);
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + w * 0.44, y1 - 0.020, 0), sh.SheetNumber, tid);
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + w * 0.44, y0 + h / 3.0 + 0.008, 0), "1:100", tid);
                TextNote.Create(_doc, sh.Id, new XYZ(x0 + w * 0.44, y0 + 0.008, 0), DateTime.Now.ToString("yyyy-MM-dd"), tid);
            }
            catch (Exception ex) { Config.Log("手绘图签失败: " + ex.Message); }
        }

        // ---------- helpers ----------

        private List<XYZ> ReadPoints(object raw)
        {
            var res = new List<XYZ>();
            var arr = Json.Arr(raw);
            if (arr != null)
            {
                foreach (var p in arr)
                {
                    var pa = Json.Arr(p);
                    if (pa != null && pa.Length >= 2)
                        res.Add(new XYZ(Json.Num(pa[0], 0) * MmToFt, Json.Num(pa[1], 0) * MmToFt, 0));
                }
                if (res.Count == 0 && arr.Length >= 4 && arr.Length % 2 == 0)
                {
                    bool allScalar = arr.All(x => !(x is object[]));
                    if (allScalar)
                        for (int i = 0; i + 1 < arr.Length; i += 2)
                            res.Add(new XYZ(Json.Num(arr[i], 0) * MmToFt, Json.Num(arr[i + 1], 0) * MmToFt, 0));
                }
            }
            return res;
        }

        private CurveLoop RectLoop(double x, double y, double w, double d, double z)
        {
            var c = new List<Curve>();
            XYZ p0 = new XYZ(x, y, z), p1 = new XYZ(x + w, y, z), p2 = new XYZ(x + w, y + d, z), p3 = new XYZ(x, y + d, z);
            c.Add(Line.CreateBound(p0, p1));
            c.Add(Line.CreateBound(p1, p2));
            c.Add(Line.CreateBound(p2, p3));
            c.Add(Line.CreateBound(p3, p0));
            return CurveLoop.Create(c);
        }

        private Solid Extrude(CurveLoop loop, double height)
        {
            if (height <= 1e-6) throw new Exception("height invalid");
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, height);
        }

        private void AddShape(Solid solid, BuiltInCategory cat, string name)
        {
            DirectShape ds = DirectShape.CreateElement(_doc, new ElementId(cat));
            ds.ApplicationId = "Marvis";
            ds.ApplicationDataId = name;
            ds.SetShape(new List<GeometryObject> { solid });
            _ids.Add(ds.Id);
        }

        private static XYZ PointAt(XYZ p1, XYZ p2, double t)
        {
            return p1 + (p2 - p1) * t;
        }

        private static void SetParam(Element e, BuiltInParameter bip, double val)
        {
            Parameter p = e.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(val);
        }

        /// <summary>禁用墙端自动连接：批量建模时墙段/墙与种子文档重叠，
        /// 自动连接会触发「无法使图元保持连接」错误并弹模态框卡死无头流程。</summary>
        private static void DisableJoin(Wall wall)
        {
            try
            {
                WallUtils.DisallowWallJoinAtEnd(wall, 0);
                WallUtils.DisallowWallJoinAtEnd(wall, 1);
            }
            catch { }
        }

        /// <summary>按构件底标高（ft）选取不高于它的最高标高，用于逐层归层；无匹配退化到基级</summary>
        private Level LevelFor(double baseZft)
        {
            Level best = null;
            if (_levels != null)
            {
                foreach (var l in _levels)
                {
                    if (l.Elevation <= baseZft + 1e-4 && (best == null || l.Elevation > best.Elevation)) best = l;
                }
            }
            return best ?? _level;
        }

        private static Level GetBaseLevel(Document doc)
        {
            Level lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(x => x.Elevation).FirstOrDefault();
            if (lv == null) throw new Exception("no Level in document");
            return lv;
        }

        private static ElementId GetTextTypeId(Document doc)
        {
            try { return new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).FirstElementId(); }
            catch { return ElementId.InvalidElementId; }
        }

        private View GetTextView()
        {
            try
            {
                if (_doc.ActiveView is ViewPlan) return _doc.ActiveView;
                ViewPlan vp = new FilteredElementCollector(_doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.CanBePrinted);
                return vp ?? _doc.ActiveView;
            }
            catch { return _doc.ActiveView; }
        }
    }

    /// <summary>
    /// 无头建模的失败处理器：警告直接删除（不弹窗），错误尝试删除失败图元后继续，
    /// 无法处理的错误交给上层（SetForcedModalHandling(false) 已避免模态阻塞）。
    /// </summary>
    internal class WarningSwallower : IFailuresPreprocessor
    {
        private readonly List<string> _errors;

        public WarningSwallower(List<string> errors)
        {
            _errors = errors;
        }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            try
            {
                var failures = a.GetFailureMessages();
                foreach (var f in failures)
                {
                    if (f.GetSeverity() == FailureSeverity.Warning)
                    {
                        try { a.DeleteWarning(f); } catch { }
                        continue;
                    }
                    if (f.GetSeverity() == FailureSeverity.Error)
                    {
                        _errors.Add("failure: " + f.GetDescriptionText());
                        try
                        {
                            var bad = f.GetFailingElementIds();
                            if (bad != null && bad.Count > 0) a.DeleteElements(new List<ElementId>(bad));
                        }
                        catch { }
                    }
                }
                return FailureProcessingResult.Continue;
            }
            catch (Exception ex)
            {
                _errors.Add("failure handler: " + ex.Message);
                return FailureProcessingResult.Continue;
            }
        }
    }
}