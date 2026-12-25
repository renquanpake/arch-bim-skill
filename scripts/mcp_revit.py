# -*- coding: utf-8 -*-
"""
arch-bim-skill <-> revit-model-mcp 桥接层 (stdio JSON-RPC)

所有 Revit 侧动作统一走 revit-model-mcp（外部安装，`uv tool install revit-model-mcp --python 3.11`）。

用法:
  python scripts/mcp_revit.py probe
  python scripts/mcp_revit.py ping
  python scripts/mcp_revit.py call revit_document_info --args '{}'
  python scripts/mcp_revit.py newdoc --save D:\\models\\a.rvt
  python scripts/mcp_revit.py types --thickness 100,200,250,300
  python scripts/mcp_revit.py build --request headless\\revit\\req.json [--dry-run] [--save out.rvt]
  python scripts/mcp_revit.py dump --out dump.txt
  python scripts/mcp_revit.py shot --view "标高 1" --out plan.png [--pixel 2400]

设计要点:
  1) 常驻单进程 stdio 会话, 一个 CLI 调用内多次 tools/call 复用同一连接。
  2) Revit 内部单位为英尺, 脚本内统一 FT(mm)=mm/304.8 转换; 不用 ctx.FromMm 以免 API 差异。
  3) 写操作 (revit_execute_code / revit_save_document) 一律先拿 confirmToken 再二次确认;
     --dry-run 时只跑 dry_run 不落盘。
  4) 所有失败返回码非 0, 并在 stderr 打明确原因, 上层脚本可直接判定。
"""
from __future__ import annotations

import argparse
import io
import json
import os
import subprocess
import sys
import threading
import time

# ---------------------------------------------------------------- MCP client

DEFAULT_EXE = [
    os.path.expandvars(r"%APPDATA%\uv\tools\revit-model-mcp\Scripts\revit-model-mcp.exe"),
    os.path.expanduser(r"~\.local\bin\revit-model-mcp.exe"),
]


def find_exe() -> str:
    envp = os.environ.get("REVIT_MCP_EXE")
    cands = ([envp] if envp else []) + DEFAULT_EXE
    for p in cands:
        if p and os.path.isfile(p):
            return p
    raise SystemExit(
        "找不到 revit-model-mcp server: 尝试 %s\n"
        "修复: uv tool install revit-model-mcp --python 3.11 --force, "
        "或设置 REVIT_MCP_EXE 环境变量。" % cands
    )


class McpError(RuntimeError):
    pass


class McpClient:
    def __init__(self, exe: str | None = None, cwd: str | None = None):
        self.exe = exe or find_exe()
        env = dict(os.environ)
        env.setdefault("REVIT_MCP_HOST", "local")
        env.setdefault("PYTHONIOENCODING", "utf-8")
        self.proc = subprocess.Popen(
            [self.exe],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", errors="replace", bufsize=1,
            env=env, cwd=cwd or os.getcwd(),
        )
        self._id = 0
        self.stderr_lines: list[str] = []
        threading.Thread(target=self._drain, daemon=True).start()
        self._handshake()

    # -- low level
    def _drain(self):
        try:
            for line in self.proc.stderr:
                self.stderr_lines.append(line.rstrip())
                if len(self.stderr_lines) > 400:
                    del self.stderr_lines[:200]
        except Exception:
            pass

    def _send(self, obj: dict):
        assert self.proc.stdin
        self.proc.stdin.write(json.dumps(obj, ensure_ascii=False) + "\n")
        self.proc.stdin.flush()

    def _request(self, method: str, params=None, timeout: float = 120.0) -> dict:
        self._id += 1
        mid = self._id
        msg = {"jsonrpc": "2.0", "id": mid, "method": method}
        if params is not None:
            msg["params"] = params
        self._send(msg)
        t0 = time.time()
        while time.time() - t0 < timeout:
            line = self.proc.stdout.readline() if self.proc.stdout else ""
            if not line:
                raise McpError(
                    "MCP server 提前关闭 (method=%s)。stderr: %s"
                    % (method, " | ".join(self.stderr_lines[-3:]))
                )
            line = line.strip()
            if not line:
                continue
            try:
                rep = json.loads(line)
            except Exception:
                continue
            if rep.get("id") != mid:
                continue
            if rep.get("error"):
                raise McpError("%s -> %s" % (method, json.dumps(rep["error"], ensure_ascii=False)[:600]))
            return rep.get("result") or {}
        raise McpError("MCP 调用超时 %.0fs (method=%s)" % (timeout, method))

    def _handshake(self):
        r = self._request("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "arch-bim-skill", "version": "1.0"},
        }, timeout=90)
        self.server_info = r.get("serverInfo") or {}
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    # -- tools
    def list_tools(self) -> list[dict]:
        return self._request("tools/list", {}, timeout=90).get("tools") or []

    def call(self, tool: str, arguments: dict | None = None, timeout: float = 300.0) -> dict:
        """返回 {'text': str, 'json': obj|None, 'isError': bool}"""
        res = self._request("tools/call", {"name": tool, "arguments": arguments or {}}, timeout=timeout)
        text = "".join(b.get("text", "") for b in (res.get("content") or []) if isinstance(b, dict))
        parsed = None
        if text.strip():
            try:
                parsed = json.loads(text)
            except Exception:
                parsed = None
        return {"text": text, "json": parsed, "isError": bool(res.get("isError"))}

    def close(self):
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.terminate()
        except Exception:
            pass


# ---------------------------------------------------------------- helpers

FT = 1.0 / 304.8  # mm -> feet 系数


def jdump(obj, indent=2):
    return json.dumps(obj, ensure_ascii=False, indent=indent)


def die(msg: str, code: int = 1):
    sys.stderr.write("[mcp_revit] " + msg + "\n")
    sys.exit(code)


def confirm_token_of(result: dict) -> str | None:
    """递归挖 confirmToken（实测位于 data.confirmToken）"""
    found: list[str] = []

    def walk(o):
        if isinstance(o, dict):
            for k, v in o.items():
                if isinstance(v, str) and "confirm" in k.lower() and "token" in k.lower() and v:
                    found.append(v)
                else:
                    walk(v)
        elif isinstance(o, list):
            for x in o:
                walk(x)

    walk(result.get("json"))
    return found[0] if found else None


def run_write_tool(cli: McpClient, tool: str, args: dict, timeout: float = 600.0) -> dict:
    """写操作两步确认：首次拿 token，二次带 token 执行。"""
    first = cli.call(tool, args, timeout=timeout)
    if first["isError"]:
        return first
    tok = confirm_token_of(first)
    if not tok:
        return first  # 不需要确认（或已直接执行）
    args2 = dict(args)
    args2["confirm_token"] = tok
    return cli.call(tool, args2, timeout=timeout)


# ---------------------------------------------------------------- C# 生成

CS_HEADER = r"""
Func<double,double> FT = mm => mm / 304.8;
var log = new System.Collections.Generic.List<string>();
Func<string,string> L = s => { log.Add(s); return s; };
"""


def build_cs(request: dict, level_override: str | None, type_prefix: str) -> str:
    """把 skill 的 revit request (mm 制) 编译成 C# 脚本。"""
    els = request.get("elements") or []
    walls = [e for e in els if e.get("type") == "wall"]
    floors = [e for e in els if e.get("type") == "floor"]
    columns = [e for e in els if e.get("type") == "column"]
    beams = [e for e in els if e.get("type") == "beam"]
    grids = request.get("grids") or []
    levels = request.get("levels") or []

    body = [CS_HEADER]
    body.append('var doc = ctx.Document;')

    # ---- 收集厚度
    thicks = sorted({int(round(float(w.get("thickness") or 200))) for w in walls}) or [200]
    body.append('var thickList = new double[]{%s};' % ",".join(str(t) for t in thicks))

    # ---- 基础墙类型
    body.append(r"""
var basicWt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
    .FirstOrDefault(x => x.Kind == WallKind.Basic);
if (basicWt == null) return "ERROR: 文档内没有 Basic 墙类型";
""")

    # ---- 标高：默认取第一个不叫"室外地坪"的 Level；level_override 优先
    lv_name = level_override or (levels[0].get("name") if levels and isinstance(levels[0], dict) else None)
    if lv_name and isinstance(levels[0], dict) and levels[0].get("elevation") is not None and not level_override:
        elev = float(levels[0]["elevation"])
        body.append(r"""
double wantElev = %s;
var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
    .OrderBy(x => Math.Abs(x.Elevation - FT(wantElev))).FirstOrDefault();
if (lv == null) return "ERROR: 文档内没有 Level";
L("level=" + lv.Name + " elev=" + (lv.Elevation * 304.8).ToString("F1") + "mm");
""" % repr(elev))
    else:
        name_lit = json.dumps(lv_name) if lv_name else "null"
        body.append(r"""
var lv = (%s == null)
    ? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(x => x.Elevation).FirstOrDefault()
    : new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(x => x.Name == %s);
if (lv == null) return "ERROR: 找不到标高 " + %s;
L("level=" + lv.Name);
""" % (name_lit if name_lit != "null" else "null", name_lit, name_lit))

    # ---- 墙类型：按厚度幂等创建
    body.append(r"""
var wtMap = new System.Collections.Generic.Dictionary<int, WallType>();
var exist = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
foreach (var t in thickList)
{
    string nm = "%s" + (int)t + "mm";
    var hit = exist.FirstOrDefault(x => x.Name == nm);
    if (hit == null)
    {
        var dup = basicWt.Duplicate(nm) as WallType;
        var cs = dup.GetCompoundStructure();
        if (cs != null)
        {
            cs.SetLayerWidth(0, FT(t));
            dup.SetCompoundStructure(cs);
        }
        hit = dup;
        L("created walltype " + nm);
    }
    wtMap[(int)t] = hit;
}
""" % type_prefix)

    # ---- 墙
    body.append(r"""
int wOk = 0, wFail = 0; var wallIds = new System.Collections.Generic.List<ElementId>();
var topLv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
    .Where(x => x.Elevation > lv.Elevation + 1e-6).OrderBy(x => x.Elevation).FirstOrDefault();
if (topLv != null) L("topLevel=" + topLv.Name + " (墙顶约束到该标高, 基线B2)");
""")
    for w in walls:
        bp = w.get("basePoint") or [0, 0, 0]
        ln = float(w.get("length") or 0)
        ang = float(w.get("angle") or 0)
        h = float(w.get("height") or 3000)
        th = int(round(float(w.get("thickness") or 200)))
        body.append(r"""
try {
    double bx_ = %(bx)s, by_ = %(by)s, ln_ = %(ln)s, ang_ = %(ang)s;
    var p1_ = new XYZ(FT(bx_), FT(by_), 0);
    var p2_ = new XYZ(FT(bx_ + ln_ * Math.Cos(ang_)), FT(by_ + ln_ * Math.Sin(ang_)), 0);
    if (p1_.DistanceTo(p2_) < FT(1)) { L("skip-zerolen " + %(nm)s); wFail++; }
    else {
        var w_ = Wall.Create(doc, Line.CreateBound(p1_, p2_), wtMap[%(th)d].Id, lv.Id, FT(%(h)s), 0, false, false);
if (topLv != null) {
    var pT_ = w_.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
    if (pT_ != null && !pT_.IsReadOnly) pT_.Set(topLv.Id);
    var pO_ = w_.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
    if (pO_ != null && !pO_.IsReadOnly) pO_.Set(FT(%(topoff)s));
}
        L("wall " + %(nm)s + " len=%(ln)s th=%(th)d"); wallIds.Add(w_.Id); wOk++;
    }
} catch (Exception ex) { L("wall-fail " + %(nm)s + ": " + ex.Message); wFail++; }
""" % {"bx": repr(bp[0]), "by": repr(bp[1]), "ln": repr(ln), "ang": repr(ang),
               "h": repr(h), "th": th, "nm": json.dumps(w.get("name") or "W"),
               "topoff": repr(float(w.get("topOffset") or 0))})

    # ---- 楼板
    for f in floors:
        outline = f.get("outline") or []
        if len(outline) < 3:
            continue
        pts = ", ".join("new XYZ(FT(%r), FT(%r), 0)" % (float(p[0]), float(p[1])) for p in outline)
        body.append(r"""
try {
    var arr_ = new System.Collections.Generic.List<XYZ>{ %s };
    var crv_ = new System.Collections.Generic.List<Curve>();
    for (int i = 0; i < arr_.Count; i++) crv_.Add(Line.CreateBound(arr_[i], arr_[(i + 1) %% arr_.Count]));
    var loop_ = CurveLoop.Create(crv_);
    var ft_ = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault();
    var fl_ = Floor.Create(doc, new System.Collections.Generic.List<CurveLoop>{ loop_ }, ft_.Id, lv.Id);
    L("floor " + %s);
} catch (Exception ex) { L("floor-fail " + %s + ": " + ex.Message); }
""" % (pts, json.dumps(f.get("name") or "F"), json.dumps(f.get("name") or "F")))

    # ---- 柱
    for cidx, c in enumerate(columns):
        bp = c.get("basePoint") or [0, 0, 0]
        body.append(r"""
try {
    var fwt_ = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol))
        .Cast<FamilySymbol>().FirstOrDefault(s => s.Category != null && s.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns);
    if (fwt_ != null) {
        if (!fwt_.IsActive) fwt_.Activate();
        var p_ = new XYZ(FT(%r), FT(%r), FT(%r));
        var inst_ = doc.Create.NewFamilyInstance(p_, fwt_, lv, StructuralType.Column);
        L("column " + %s);
    } else L("column-skip: 无结构柱族");
} catch (Exception ex) { L("column-fail " + %s + ": " + ex.Message); }
""" % (float(bp[0]), float(bp[1]), float(bp[2]), json.dumps(c.get("name") or "C"), json.dumps(c.get("name") or "C")))

    # ---- 梁
    for b in beams:
        s = b.get("start") or [0, 0, 0]
        e = b.get("end") or [0, 0, 0]
        body.append(r"""
try {
    var bwt_ = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol))
        .Cast<FamilySymbol>().FirstOrDefault(s => s.Category != null && s.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralFraming);
    if (bwt_ != null) {
        if (!bwt_.IsActive) bwt_.Activate();
        var l2_ = Line.CreateBound(new XYZ(FT(%r), FT(%r), FT(%r)), new XYZ(FT(%r), FT(%r), FT(%r)));
        doc.Create.NewFamilyInstance(l2_, bwt_, lv, StructuralType.Beam);
        L("beam " + %s);
    } else L("beam-skip: 无结构框架族");
} catch (Exception ex) { L("beam-fail " + %s + ": " + ex.Message); }
""" % (float(s[0]), float(s[1]), float(s[2]), float(e[0]), float(e[1]), float(e[2]),
               json.dumps(b.get("name") or "B"), json.dumps(b.get("name") or "B")))

    # ---- 轴网
    if grids:
        body.append('int gOk = 0;')
        for g in grids:
            s = g.get("start") or g.get("p1")
            e = g.get("end") or g.get("p2")
            nm = g.get("name") or ""
            if not s or not e:
                continue
            body.append(r"""
try {
    var g_ = Grid.Create(doc, Line.CreateBound(new XYZ(FT(%r), FT(%r), 0), new XYZ(FT(%r), FT(%r), 0)));
    if (%s != "") g_.Name = %s;
    gOk++;
} catch (Exception ex) { L("grid-fail: " + ex.Message); }
""" % (float(s[0]), float(s[1]), float(e[0]), float(e[1]), json.dumps(nm), json.dumps(nm)))

    body.append(r"""
L("SUMMARY walls_ok=" + wOk + " walls_fail=" + wFail);
return string.Join("\n", log);
""")
    return "\n".join(body)


# ---------------------------------------------------------------- commands

def cmd_probe(cli: McpClient, a):
    tools = cli.list_tools()
    print("server:", cli.server_info, "tools:", len(tools))
    print("names:", ", ".join(t["name"] for t in tools))


def cmd_ping(cli: McpClient, a):
    r = cli.call("revit_ping", {}, timeout=90)
    if r["isError"]:
        die("Revit 未就绪: " + r["text"][:400])
    print(r["text"])


def cmd_call(cli: McpClient, a):
    args = json.loads(a.args) if a.args else {}
    if getattr(a, "write", False):
        r = run_write_tool(cli, a.tool, args, timeout=a.timeout)
    else:
        r = cli.call(a.tool, args, timeout=a.timeout)
    print(r["text"] or "(empty)")
    sys.exit(2 if r["isError"] else 0)


def cmd_newdoc(cli: McpClient, a):
    args = {
        "template": a.template,
        "kind": "project",
        "activate": True,
    }
    if a.save:
        args["save_as"] = a.save
    r = run_write_tool(cli, "revit_new_document", args)
    print(r["text"])
    sys.exit(2 if r["isError"] else 0)


def cmd_types(cli: McpClient, a):
    thicks = [int(x) for x in a.thickness.split(",") if x.strip()]
    cs = CS_HEADER + r"""
var doc = ctx.Document;
var basicWt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
    .FirstOrDefault(x => x.Kind == WallKind.Basic);
if (basicWt == null) return "ERROR: no Basic WallType";
var exist = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
var log = new System.Collections.Generic.List<string>();
""" + "\n".join(r"""
foreach (var t in new double[]{%s})
{
    string nm = "%s" + (int)t + "mm";
    var hit = exist.FirstOrDefault(x => x.Name == nm);
    if (hit == null) {
        var dup = basicWt.Duplicate(nm) as WallType;
        var cs2 = dup.GetCompoundStructure();
        if (cs2 != null) { cs2.SetLayerWidth(0, FT(t)); dup.SetCompoundStructure(cs2); }
        log.Add("created " + nm + " ok");
    } else log.Add("exists " + nm);
}
return string.Join("\n", log);
""" % (t, a.prefix) for t in thicks)
    r = run_write_tool(cli, "revit_execute_code", {"code": cs, "transaction": "auto"})
    print(r["text"])
    sys.exit(2 if r["isError"] else 0)


def cmd_build(cli: McpClient, a):
    req = json.load(open(a.request, encoding="utf-8-sig"))
    cs = build_cs(req, a.level, a.prefix)
    if a.dump_cs:
        open(a.dump_cs, "w", encoding="utf-8").write(cs)
        print("[mcp_revit] C# 已写入", a.dump_cs)
    args = {"code": cs, "transaction": "auto"}
    if a.dry_run:
        args["dry_run"] = True
        r = cli.call("revit_execute_code", args, timeout=600)
        print(r["text"])
        sys.exit(2 if r["isError"] else 0)
    r = run_write_tool(cli, "revit_execute_code", args, timeout=900)
    print(r["text"])
    if r["isError"]:
        sys.exit(2)
    if a.save:
        docname = a.document
        if not docname:
            p = cli.call("revit_ping", {}, timeout=90)
            ad = ((p.get("json") or {}).get("responder") or {}).get("activeDocument") or {}
            docname = ad.get("title") or ""
        if not docname:
            die("存档失败: 无法确定目标文档, 请用 --document 指定标题或文件名子串")
        rs = run_write_tool(cli, "revit_save_document",
                            {"document": docname, "save_as": a.save,
                             "overwrite": bool(a.overwrite)}, timeout=600)
        print(rs["text"])
        if rs["isError"]:
            sys.exit(3)


def _load_cs(name):
    """读取 dump_facts_<name>.cs（与脚本同目录），供 revit_execute_code 执行。"""
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "dump_facts_%s.cs" % name)
    with io.open(path, "r", encoding="utf-8") as f:
        return f.read()


def _exec_code(cli, cs, a, label):
    args = {"code": cs, "dry_run": True}
    if getattr(a, "document", None):
        args["document"] = a.document
    r = cli.call("revit_execute_code", args, timeout=a.timeout)
    if r["isError"]:
        die("dump 段 %s 执行失败: %s" % (label, (r["text"] or "")[:500]))
    data = ((r.get("json") or {}).get("data") or {})
    rv = data.get("returnValue")
    if not rv:
        diag = data.get("diagnostics") or []
        if diag:
            detail = "; ".join(
                "%s line %s:%s %s" % (d.get("id"), d.get("line"), d.get("column"), d.get("message"))
                for d in diag)
        else:
            detail = (r["text"] or "").replace("\r", " ").replace("\n", " ")[:400]
        die("dump 段 %s 编译/执行失败: %s" % (label, detail))
    return rv


def cmd_dump(cli: McpClient, a):
    """导出模型事实行（TAG|k=v），供 tools/verify_baseline.py 直接校验。

    默认走 revit_execute_code：在 Revit 内一次算完 19 项检查所需事实，
    输出 `TAG|k=v|k2=v2` 行文本。旧的多工具 JSON 明细实现保留为 --raw
    （仅供人工排查：该实现的工具参数名会随 server 版本漂移而失效）。
    """
    if getattr(a, "raw", False):
        return _dump_raw(cli, a)

    parts = [_exec_code(cli, _load_cs("a"), a, "A"),
             _exec_code(cli, _load_cs("b"), a, "B")]
    txt = "\n".join(parts).replace("\r\n", "\n").replace("\r", "\n")
    lines = [ln for ln in txt.split("\n") if ln.strip()]
    txt = "\n".join(lines) + "\n"
    if a.out:
        d = os.path.dirname(os.path.abspath(a.out))
        if d:
            os.makedirs(d, exist_ok=True)
        with io.open(a.out, "w", encoding="utf-8", newline="\n") as f:
            f.write(txt)
        print("[mcp_revit] dump ->", a.out, len(lines), "行,", len(txt), "字符")
    else:
        sys.stdout.write(txt)


def _dump_raw(cli: McpClient, a):
    """旧实现：多工具 JSON 明细（--raw 保留，人工排查用）。

    注意：revit_query_elements 的 elevation/length 字段名与
    revit_list_warnings 的 limit 参数在当前 server 版本已不存在，
    该书路径会产出 FAILED 段，仅作排查参考，不要用于门禁。
    """
    out = []
    cats = a.categories.split(",")

    def q(tool, args):
        r = cli.call(tool, args, timeout=a.timeout)
        if r["isError"]:
            out.append("## %s FAILED: %s" % (tool, r["text"][:300]))
            return None
        return r["json"] if r["json"] is not None else r["text"]

    info = q("revit_document_info", {})
    out.append("## DOCUMENT\n" + (jdump(info) if isinstance(info, dict) else str(info)))
    views = q("revit_list_views", {})
    out.append("## VIEWS\n" + (jdump(views) if isinstance(views, list) else str(views)))
    levels = q("revit_query_elements", {"categories": ["Levels"], "fields": ["name", "elevation"], "limit": 100})
    out.append("## LEVELS\n" + jdump(levels))
    grids = q("revit_query_elements", {"categories": ["Grids"], "limit": 200, "fields": ["name"]})
    out.append("## GRIDS\n" + jdump(grids))
    for cat in cats:
        cat = cat.strip()
        if not cat:
            continue
        agg = q("revit_aggregate_elements", {"group_by": ["type", "level"], "categories": [cat]})
        out.append("## AGG %s\n%s" % (cat, jdump(agg)))
        det = q("revit_query_elements", {
            "categories": [cat], "limit": a.limit,
            "fields": ["id", "type", "level", "width"],
            "include_geometry": True,
        })
        out.append("## ELEMENTS %s\n%s" % (cat, jdump(det)))
    warn = q("revit_list_warnings", {})
    out.append("## WARNINGS\n" + jdump(warn))
    health = q("revit_model_health", {})
    out.append("## HEALTH\n" + jdump(health))

    txt = "\n\n".join(out)
    if a.out:
        os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
        open(a.out, "w", encoding="utf-8").write(txt)
        print("[mcp_revit] raw dump ->", a.out, len(txt), "chars")
    else:
        print(txt)


def dig_list(obj, keys=("views", "items", "elements", "data", "rows")):
    """在任意深度找到第一个 list[dict]。"""
    if isinstance(obj, list):
        return obj if (not obj or isinstance(obj[0], dict)) else []
    if isinstance(obj, dict):
        for k in keys:
            if k in obj:
                got = dig_list(obj[k], keys)
                if got:
                    return got
        for v in obj.values():
            got = dig_list(v, keys)
            if got:
                return got
    return []


def cmd_views(cli: McpClient, a):
    r = cli.call("revit_list_views", {}, timeout=120)
    if r["isError"]:
        die(r["text"][:400])
    views = dig_list(r["json"])
    if not views:
        die("解析不到视图列表, 原始返回: " + (r["text"] or "")[:400])
    rows = [v for v in views if not a.type or v.get("type") == a.type]
    print("%-8s %-10s %s" % ("id", "type", "name"))
    for v in rows:
        print("%-8s %-10s %s" % (v.get("id"), v.get("type"), v.get("name")))
    if a.json:
        print(jdump(rows))


def cmd_shot(cli: McpClient, a):
    args = {"view": a.view, "pixel_size": a.pixel, "output_path": a.out}
    r = cli.call("revit_export_view", args, timeout=a.timeout)
    print(r["text"])
    sys.exit(2 if r["isError"] else 0)


def main(argv=None):
    ap = argparse.ArgumentParser(description="arch-bim-skill MCP 桥接 (revit-model-mcp)")
    ap.add_argument("--exe", help="revit-model-mcp server 路径")
    sub = ap.add_subparsers(dest="cmd", required=True)

    sub.add_parser("probe")
    sub.add_parser("ping")

    p = sub.add_parser("call");  p.add_argument("tool"); p.add_argument("--args")
    p.add_argument("--timeout", type=float, default=300)
    p.add_argument("--write", action="store_true", help="写操作: 自动两步 confirm_token 确认")

    p = sub.add_parser("newdoc")
    p.add_argument("--template", default=os.environ.get("ARCHBIM_RTE", r"D:\Revit 2022\Templates\Default_M_CHS.rte"))
    p.add_argument("--save")

    p = sub.add_parser("types")
    p.add_argument("--thickness", default="100,200,250,300")
    p.add_argument("--prefix", default="A02-QT-")

    p = sub.add_parser("build")
    p.add_argument("--request", required=True)
    p.add_argument("--level")
    p.add_argument("--prefix", default="A02-QT-")
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--save")
    p.add_argument("--overwrite", action="store_true")
    p.add_argument("--document", help="多文档时指定目标文档标题/文件名子串")
    p.add_argument("--dump-cs")

    p = sub.add_parser("dump")
    p.add_argument("--out", help="输出 TAG| 行文本路径（直接喂 tools/verify_baseline.py）")
    p.add_argument("--document", help="多文档时指定目标文档标题/文件名子串")
    p.add_argument("--raw", action="store_true", help="旧行为：多工具 JSON 明细，仅供人工排查")
    p.add_argument("--categories", default="Walls,Doors,Windows,Floors")
    p.add_argument("--limit", type=int, default=3000)
    p.add_argument("--timeout", type=float, default=300)

    p = sub.add_parser("views")
    p.add_argument("--type", help="FloorPlan / CeilingPlan / Elevation / ThreeD / Sheet ...")
    p.add_argument("--json", action="store_true")

    p = sub.add_parser("shot")
    p.add_argument("--view", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--pixel", type=int, default=2400)
    p.add_argument("--timeout", type=float, default=300)

    a = ap.parse_args(argv)

    cli = McpClient(a.exe)
    try:
        {
            "probe": cmd_probe, "ping": cmd_ping, "call": cmd_call,
            "newdoc": cmd_newdoc, "types": cmd_types, "build": cmd_build,
            "dump": cmd_dump, "shot": cmd_shot, "views": cmd_views,
        }[a.cmd](cli, a)
    finally:
        cli.close()


if __name__ == "__main__":
    main()
