using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;

namespace RevitAddin
{
    /// <summary>建模执行主流程：读 request.json -> 建模 -> 保存 -> 写 result.json -> 归档请求</summary>
    internal static class RevitRunner
    {
        public static Dictionary<string, object> Run(Document doc)
        {
            string reqPath = Config.RequestPath;
            Dictionary<string, object> result;
            try
            {
                if (!File.Exists(reqPath))
                {
                    result = Simple("error", "请求文件不存在: " + reqPath);
                    WriteResult(result);
                    return result;
                }
                string json = File.ReadAllText(reqPath, Encoding.UTF8);
                var request = Json.ParseObject(json);
                if (string.Equals(Json.Str(request, "action", ""), "report", System.StringComparison.OrdinalIgnoreCase))
                {
                    var rep = new Dictionary<string, object>();
                    rep["status"] = "ok";
                    rep["action"] = "report";
                    rep["time"] = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    rep["docPath"] = doc.PathName;
                    rep["report"] = BuildReport(doc);
                    string imgBase = Json.Str(request, "image", null);
                    if (!string.IsNullOrEmpty(imgBase))
                    {
                        string img = ExportIsoImage(doc, imgBase);
                        if (img != null) rep["image"] = img;
                    }
                    WriteResult(rep);
                    ArchiveRequest(reqPath);
                    return rep;
                }
                string act = Json.Str(request, "action", "");
                if (string.Equals(act, "rename_walltype", System.StringComparison.OrdinalIgnoreCase))
                {
                    var rr = RenameWallType(doc, json);
                    WriteResult(rr);
                    ArchiveRequest(reqPath);
                    return rr;
                }
                bool rebuildAll = string.Equals(act, "rebuild", System.StringComparison.OrdinalIgnoreCase);
                var delNames = new List<string>();
                var dnRaw = Json.Get(request, "deleteNames") as List<object>;
                if (dnRaw != null) foreach (var x in dnRaw) { var sN = x == null ? null : x.ToString(); if (!string.IsNullOrEmpty(sN)) delNames.Add(sN); }
                if (rebuildAll || delNames.Count > 0)
                {
                    int removed = 0;
                    using (var t = new Transaction(doc, "Marvis Cleanup"))
                    {
                        t.Start();
                        var olds = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                            .Where(x => x.ApplicationId == "Marvis" && (rebuildAll || delNames.Contains(x.ApplicationDataId))).ToList();
                        foreach (var ds in olds) { try { doc.Delete(ds.Id); removed++; } catch { } }
                        t.Commit();
                    }
                    Config.Log((rebuildAll ? "rebuild" : "patch") + ": 已清除旧构件 " + removed + " 个");
                }
                double unitFactor = Units.DetectScale(request);
                Units.ApplyScale(request, unitFactor);
                Config.Log("读取请求成功，开始建模: " + reqPath + "；单位倍率=" + unitFactor);

                result = new ModelBuilder(doc).Build(request);

                string savePath = Json.Str(request, "savePath", null);
                if (string.IsNullOrEmpty(savePath)) savePath = Config.SavePath;

                if (!string.IsNullOrEmpty(savePath))
                {
                    try
                    {
                        string dir = Path.GetDirectoryName(savePath);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        if (doc.PathName != savePath)
                        {
                            var opt = new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 };
                            doc.SaveAs(savePath, opt);
                        }
                        else doc.Save();
                        result["savedTo"] = savePath;
                        Config.Log("已保存文档: " + savePath);
                    }
                    catch (Exception ex)
                    {
                        result["status"] = "partial";
                        var errs = (List<string>)result["errors"];
                        errs.Add("save: " + ex.Message);
                        Config.Log("保存失败: " + ex.Message);
                    }
                }

                int cnt = Convert.ToInt32(result["count"]);
                var errors = (List<string>)result["errors"];
                int skipped = result.ContainsKey("skippedCount") ? Convert.ToInt32(result["skippedCount"]) : 0;
                result["message"] = "已创建 " + cnt + " 个构件" +
                    (skipped > 0 ? "；跳过 " + skipped + " 个（几何低于 Revit 容差）" : "") +
                    (errors.Count > 0 ? "；失败 " + errors.Count + " 个: " + string.Join(" | ", errors) : "") +
                    (result.ContainsKey("savedTo") ? "；已保存 " + result["savedTo"] : "") +
                    "；模型元素数=" + result["entityCount"] +
                    "；体积=" + result["volumeM3"] + "m3";
                result["docPath"] = doc.PathName;
            }
            catch (Exception ex)
            {
                Config.Log("建模主流程异常: " + ex.Message);
                result = Simple("error", ex.Message);
            }

            WriteResult(result);
            ArchiveRequest(reqPath);
            return result;
        }

        public static void RunAndFinish(Document doc, bool quitAfter)
        {
            Config.Log("RunAndFinish 开始，quitAfter=" + quitAfter);
            Run(doc);
            if (quitAfter)
            {
                // 活动文档无法通过 API 关闭，文档已保存，交由进程退出统一释放
                Config.Log("准备退出 Revit（文档已保存）");
                AutoRunner.RequestQuit();
                return;
            }
            try
            {
                if (doc != null && !doc.IsLinked)
                {
                    doc.Close(false);
                    Config.Log("文档已关闭");
                }
            }
            catch (Exception ex)
            {
                Config.Log("关闭文档异常: " + ex.Message);
            }
        }

        /// <summary>修改墙类型名称为「厚度+姓名」：扫描所有墙类型，按宽度mm生成名称 "250孙浩轩" 并合并（同名源取宽度值）</summary>
        private static Dictionary<string, object> RenameWallType(Document doc, string requestJson)
        {
            var r = new Dictionary<string, object>();
            r["status"] = "ok";
            List<string> errors = new List<string>();
            r["errors"] = errors;
            List<object> renamed = new List<object>();
            r["renamed"] = renamed;
            var request = Json.ParseObject(requestJson);
            var suffix = Json.Str(request, "suffix", "孙浩轩");
            try
            {
                // 墙类型是模型文件，必须包在 Transaction 里
                int n = 0;
                using (Transaction tr = new Transaction(doc, "Marvis Rename Wall Type"))
                {
                    var fho = tr.GetFailureHandlingOptions();
                    fho.SetForcedModalHandling(false);
                    tr.SetFailureHandlingOptions(fho);
                    tr.Start();
                    var collector = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>();
                    double mmToFt = 304.8;
                    foreach (WallType wt in collector)
                    {
                        double wMm = 200; // 兜底厚度
                        var wp = wt.get_Parameter(BuiltInParameter.WALL_ATTR_WIDTH_PARAM);
                        if (wp != null) try { wMm = Math.Round(wp.AsDouble() * mmToFt, 0); } catch { }
                        string newName = wMm.ToString("F0") + suffix;
                        string oldName = wt.Name;
                        double w = Math.Round(wMm);
                        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase)) { n++; continue; }
                        try
                        {
                            wt.Name = newName;
                            renamed.Add(new Dictionary<string, object> { ["id"] = wt.Id.IntegerValue, ["name"] = oldName, ["newName"] = newName, ["widthMm"] = w });
                            n++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add("walltype " + oldName + " rename fail: " + ex.Message);
                            r["status"] = "partial";
                        }
                    }
                    tr.Commit();
                }
                r["count"] = n;
                r["message"] = "墙类型重命名: 共 " + n + " 个, " + suffix;
                Config.Log(r["message"].ToString());
            }
            catch (Exception ex)
            {
                r["status"] = "error";
                errors.Add("walltype rename: " + ex.Message);
                Config.Log("RenameWallType 异常: " + ex.Message);
            }
            return r;
        }

        private static Dictionary<string, object> BuildReport(Document doc)
        {
            var walls = new List<string>();
            System.Collections.Generic.Dictionary<string, int> r_group = null;
            var shapes = new List<string>();
            var texts = new List<string>();
            var lvlStats = new System.Collections.Generic.Dictionary<string, double[]>();
            var shapeStats = new System.Collections.Generic.Dictionary<string, double[]>();
            var shapeZ = new System.Collections.Generic.Dictionary<string, double[]>();
            double minZ = double.MaxValue, maxZ = double.MinValue;
            int total = 0;
            foreach (Element e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                total++;
                if (e is Wall)
                {
                    var p = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                    string c = p != null ? p.AsString() : null;
                    if (!string.IsNullOrEmpty(c)) walls.Add(c.Split('#')[0]);
                    string lname = "?";
                    try
                    {
                        var lp = e.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT);
                        if (lp != null)
                        {
                            var lv = doc.GetElement(lp.AsElementId()) as Level;
                            if (lv != null) lname = lv.Name;
                        }
                    }
                    catch { }
                    double wz0 = double.MaxValue, wz1 = double.MinValue;
                    try
                    {
                        var wbb = e.get_BoundingBox(null);
                        if (wbb != null) { wz0 = wbb.Min.Z; wz1 = wbb.Max.Z; }
                    }
                    catch { }
                    if (wz0 < double.MaxValue)
                    {
                        double[] st;
                        if (!lvlStats.TryGetValue(lname, out st)) { st = new double[] { 0, double.MaxValue, double.MinValue }; lvlStats[lname] = st; }
                        st[0] += 1;
                        if (wz0 < st[1]) st[1] = wz0;
                        if (wz1 > st[2]) st[2] = wz1;
                    }
                }
                else if (e is DirectShape)
                {
                    var ds = (DirectShape)e;
                    if (ds.ApplicationId == "Marvis")
                    {
                        shapes.Add(ds.ApplicationDataId);
                        // 几何实测 Z 范围（英尺→毫米），用于自证实体确实有立体高度
                        try
                        {
                            var bb = ds.get_BoundingBox(null);
                            if (bb != null)
                            {
                                if (bb.Min.Z < minZ) minZ = bb.Min.Z;
                                if (bb.Max.Z > maxZ) maxZ = bb.Max.Z;
                                shapeZ[ds.ApplicationDataId ?? "?"] = new double[] { bb.Min.Z, bb.Max.Z };
                                string key = (ds.ApplicationDataId ?? "").StartsWith("B1_") ? "B1" : "F1";
                                double[] ss;
                                if (!shapeStats.TryGetValue(key, out ss)) { ss = new double[] { 0, double.MaxValue, double.MinValue }; shapeStats[key] = ss; }
                                ss[0] += 1;
                                if (bb.Min.Z < ss[1]) ss[1] = bb.Min.Z;
                                if (bb.Max.Z > ss[2]) ss[2] = bb.Max.Z;
                            }
                        }
                        catch { }
                    }
                }
                else if (e is TextNote)
                {
                    texts.Add(((TextNote)e).Text);
                }
            }
            walls.Sort();
            var wallGroups = new System.Collections.Generic.Dictionary<string, int>();
            foreach (var w in walls) { int n; wallGroups.TryGetValue(w, out n); wallGroups[w] = n + 1; }
            r_group = wallGroups;
            shapes.Sort();
            var r = new Dictionary<string, object>();
            r["allElements"] = total;
            r["marvisWallGroups"] = r_group;
            r["marvisWalls"] = walls;
            r["marvisWallsCount"] = walls.Count;
            r["marvisDirectShapes"] = shapes;
            r["marvisDirectShapesCount"] = shapes.Count;
            r["textNotes"] = texts;
            r["textNotesCount"] = texts.Count;
            var gridNames = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>()
                .Select(g => g.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            r["gridNames"] = gridNames;
            r["gridsCount"] = gridNames.Count;
            if (maxZ >= minZ)
            {
                r["marvisMinZMm"] = Math.Round(minZ * 304.8, 1);
                r["marvisMaxZMm"] = Math.Round(maxZ * 304.8, 1);
            }
            // 墙类型统计（类型名 -> 实例数），用于自证「厚度+后缀」类型命名是否真正生效
            var wtStats = new System.Collections.Generic.Dictionary<string, int>();
            foreach (Element e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                var wl = e as Wall;
                if (wl == null) continue;
                string tn = "?";
                try
                {
                    ElementId tid = wl.GetTypeId();
                    var wt = (tid == ElementId.InvalidElementId) ? null : doc.GetElement(tid) as WallType;
                    if (wt != null) tn = wt.Name;
                }
                catch { }
                int cWt; wtStats.TryGetValue(tn, out cWt); wtStats[tn] = cWt + 1;
            }
            r["wallTypeNames"] = wtStats;

            var lvOut = new Dictionary<string, object>();
            foreach (var kv in lvlStats)
                lvOut[kv.Key] = new Dictionary<string, object> { { "count", (int)kv.Value[0] }, { "zMinMm", Math.Round(kv.Value[1] * 304.8, 1) }, { "zMaxMm", Math.Round(kv.Value[2] * 304.8, 1) } };
            r["wallByLevel"] = lvOut;
            var shOut = new Dictionary<string, object>();
            foreach (var kv in shapeStats)
                shOut[kv.Key] = new Dictionary<string, object> { { "count", (int)kv.Value[0] }, { "zMinMm", Math.Round(kv.Value[1] * 304.8, 1) }, { "zMaxMm", Math.Round(kv.Value[2] * 304.8, 1) } };
            r["shapeByGroup"] = shOut;
            var szOut = new Dictionary<string, object>();
            foreach (var kv in shapeZ)
                szOut[kv.Key] = new object[] { Math.Round(kv.Value[0] * 304.8, 1), Math.Round(kv.Value[1] * 304.8, 1) };
            r["shapeZ"] = szOut;
            return r;
        }

        /// <summary>导出等轴测 3D 视图 PNG（可视化自证），返回实际文件路径</summary>
        private static string ExportIsoImage(Document doc, string basePath)
        {
            string dir = Path.GetDirectoryName(basePath);
            try
            {
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                ElementId viewId = null;
                using (Transaction tr = new Transaction(doc, "Marvis 3D View"))
                {
                    var fho = tr.GetFailureHandlingOptions();
                    fho.SetForcedModalHandling(false);
                    tr.SetFailureHandlingOptions(fho);
                    tr.Start();
                    var vf = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType))
                        .Cast<ViewFamilyType>()
                        .FirstOrDefault(x => x.ViewFamily == ViewFamily.ThreeDimensional);
                    if (vf == null) { tr.RollBack(); return null; }
                    View3D v3 = View3D.CreateIsometric(doc, vf.Id);
                    v3.DetailLevel = ViewDetailLevel.Fine;
                    try { v3.DisplayStyle = DisplayStyle.ShadingWithEdges; } catch { }
                    viewId = v3.Id;
                    tr.Commit();
                }

                var opt = new ImageExportOptions
                {
                    ZoomType = ZoomFitType.FitToPage,
                    PixelSize = 2200,
                    HLRandWFViewsFileType = ImageFileType.PNG,
                    ShadowViewsFileType = ImageFileType.PNG,
                    ExportRange = ExportRange.SetOfViews,
                    FilePath = basePath
                };
                opt.SetViewsAndSheets(new List<ElementId> { viewId });
                doc.ExportImage(opt);

                string pattern = Path.GetFileName(basePath) + "*.png";
                var f = Directory.GetFiles(dir, pattern).OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                Config.Log("已导出图像: " + (f ?? "none"));
                return f;
            }
            catch (Exception ex)
            {
                Config.Log("图像导出失败: " + ex.Message);
                return null;
            }
        }

        private static Dictionary<string, object> Simple(string status, string msg)
        {
            var r = new Dictionary<string, object>();
            r["status"] = status;
            r["message"] = msg;
            r["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            r["created"] = new List<string>();
            r["errors"] = new List<string> { msg };
            r["entityCount"] = 0;
            r["count"] = 0;
            r["volumeM3"] = 0;
            return r;
        }

        public static void WriteResult(Dictionary<string, object> result)
        {
            try
            {
                string p = Config.ResultPath;
                string dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(p, Json.Serialize(result), new UTF8Encoding(false));
                Config.Log("已写回结果: " + p);
            }
            catch (Exception ex)
            {
                Config.Log("写结果失败: " + ex.Message);
            }
        }

        private static void ArchiveRequest(string reqPath)
        {
            try
            {
                if (!File.Exists(reqPath)) return;
                string done = reqPath + ".done";
                if (File.Exists(done)) File.Delete(done);
                File.Move(reqPath, done);
                Config.Log("请求已归档: " + done);
            }
            catch (Exception ex)
            {
                Config.Log("归档请求失败: " + ex.Message);
            }
        }
    }
}