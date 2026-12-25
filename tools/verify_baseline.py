#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""建筑基线卡口 —— 对 MarvisAnalyze 的 rvt dump 做 34 项硬基线体检。

用法:
    python tools/verify_baseline.py <dump.txt> [--json out.json] [--min-level F|H|M]

退出码:
    0  无 F 级失败（--min-level 决定门槛）
    1  存在未通过项
    2  输入不可解析

规则编号对应 docs/baseline-golden-rvt.md §4。标杆样本:
    %USERPROFILE%\\OneDrive\\Desktop\\住宅-1F  1F.rvt  ->  全部 PASS
"""
from __future__ import print_function
import io
import json
import re
import sys
import collections

# ---------------------------------------------------------------- 解析

def load_dump(path):
    """把 dump 文本读成 {TAG: [行]}，自动去重（Idling 会重复写同一批行）。"""
    d = collections.defaultdict(list)
    seen = set()
    with io.open(path, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.rstrip("\r\n")
            if not line or line in seen:
                continue
            seen.add(line)
            tag = line.split("|", 1)[0]
            d[tag].append(line)
    if not d:
        raise ValueError("empty dump")
    return d


def kv(line):
    """`TAG|k=v|k2=v2` -> dict"""
    out = {}
    parts = line.split("|")
    for p in parts[1:]:
        if "=" in p:
            k, v = p.split("=", 1)
            out[k] = v
    return out


def one(d, tag, key, default=None):
    for line in d.get(tag, []):
        m = kv(line)
        if key in m:
            return m[key]
    return default


def count_of(d, tag):
    v = one(d, tag, "count")
    return int(v) if v is not None else None


def parse_mm(s):
    if s is None:
        return None
    m = re.search(r"(-?\d+(?:\.\d+)?)\s*mm", s)
    return float(m.group(1)) if m else None


# ---------------------------------------------------------------- 提取事实

def extract(d):
    f = {}
    f["unit_len"] = one(d, "UNITS", "Length", "")
    f["unit_area"] = one(d, "UNITS", "Area", "")
    f["n_levels"] = len([x for x in d.get("LEVEL", []) if "elev=" in x])
    elevs = []
    for line in d.get("LEVEL", []):
        m = re.search(r"elev=(-?\d+(?:\.\d+)?)mm", line)
        if m:
            elevs.append(float(m.group(1)))
    f["level_elev"] = elevs
    # 标高名 -> 绝对高程（F8 判断矮墙是否只出现在顶层要用）
    lv_by_name = {}
    for line in d.get("LEVEL", []):
        m = re.match(r"LEVEL\|name=(.+?)\|elev=(-?\d+(?:\.\d+)?)mm$", line)
        if m:
            lv_by_name[m.group(1)] = float(m.group(2))
    f["level_by_name"] = lv_by_name
    # 矮墙明细（<=1500mm 固定高度：女儿墙 / 设备基础）
    low_walls = []
    for line in d.get("LOW_WALL", []):
        m = kv(line)
        try:
            h = float(m.get("h"))
        except (TypeError, ValueError):
            h = None
        low_walls.append({"level": m.get("level"), "type": m.get("type"),
                          "h": h, "top": m.get("topConst")})
    f["low_walls"] = low_walls
    # 墙数：CAT|墙= 优先（WALL 明细行不带 count= 键），退化到 WALL 行数
    n_wall_cat = None
    for line in d.get("CAT", []):
        m = re.match(r"CAT\|墙=(\d+)$", line)
        if m:
            n_wall_cat = int(m.group(1))
            break
    f["n_wall"] = n_wall_cat if n_wall_cat is not None else \
        len([x for x in d.get("WALL", []) if "id=" in x])
    f["unconnected_top"] = int(one(d, "WALL_FLAGS", "unconnectedTop", 0) or 0)

    # 门 / 窗 实例数：优先 OPENING|OST_*, 退化用 CAT
    doors = windows = None
    for line in d.get("OPENING", []):
        if "OST_Doors" in line:
            doors = int(kv(line).get("count", 0))
        elif "OST_Windows" in line:
            windows = int(kv(line).get("count", 0))
    cat = {}
    for line in d.get("CAT", []):
        m = re.match(r"CAT\|(.+?)=(\d+)$", line)
        if m:
            cat[m.group(1)] = int(m.group(2))
    f["cat"] = cat
    f["n_door"] = max(doors or 0, cat.get("门", 0))
    f["n_window"] = max(windows or 0, cat.get("窗", 0))
    f["n_wallopening"] = cat.get("矩形直墙洞口", 0) + cat.get("墙洞口", 0)
    f["n_regularmodel"] = cat.get("常规模型", 0)
    f["n_schedule"] = count_of(d, "SCHEDULE") or cat.get("明细表", 0)
    f["n_view"] = count_of(d, "VIEW") or cat.get("视图", 0)
    f["n_material"] = count_of(d, "MATERIAL") or cat.get("材质", 0)
    f["n_dim"] = cat.get("尺寸标注", 0)
    f["n_autodim"] = cat.get("自动绘制尺寸标注", 0)
    f["n_tag"] = cat.get("门标记", 0) + cat.get("窗标记", 0)
    f["n_grid"] = count_of(d, "GRID") or cat.get("轴网", 0)
    f["n_floor"] = cat.get("楼板", 0)

    # 视图构成
    types = collections.Counter()
    ratios = set()
    for line in d.get("VIEW_ITEM", []):
        p = line.split("|")
        if len(p) > 1:
            types[p[1]] += 1
        m = re.search(r"scale=(\d+)", line)
        if m:
            ratios.add(int(m.group(1)))
    f["view_types"] = dict(types)
    f["view_scales"] = sorted(ratios)

    # 墙高分布
    heights = {}
    for line in d.get("WALL_HEIGHT", []):
        m = re.match(r"WALL_HEIGHT\|(\d+(?:\.\d+)?)mm=(\d+)$", line)
        if m:
            heights[float(m.group(1))] = int(m.group(2))
    f["wall_heights"] = heights

    # 墙厚分布
    thickness = {}
    for line in d.get("WALL_TYPE_USE", []):
        m = re.match(r"WALL_TYPE_USE\|(.+)=(\d+)$", line)
        if not m:
            continue
        name, n = m.group(1), int(m.group(2))
        t = parse_mm(name)
        if t is None:
            mm = re.search(r"(\d+(?:\.\d+)?)\s*mm", name)
            if mm:
                t = float(mm.group(1))
            else:
                # 命名规范：`200-原业主` / `200旧业主` / `内部 - 砌块墙 190`
                num = re.findall(r"(\d{2,4})", name)
                if num:
                    t = float(num[-1])
        if t is not None:
            thickness[t] = thickness.get(t, 0) + n
    f["wall_thickness"] = thickness

    # 墙类型材质覆盖率（只统计有复合层记录的类型）
    wt_names = set()
    for line in d.get("WT", []):
        p = line.split("|")
        if len(p) > 1:
            wt_names.add(p[1])
    # 只在"在用"墙类型上统计材质覆盖率（样板自带未用类型可忽略）
    in_use = set()
    for line in d.get("WALL_TYPE_USE", []):
        m = re.match(r"WALL_TYPE_USE\|(.+)=\d+$", line)
        if m:
            in_use.add(m.group(1))
    wt_with_mat = set()
    wt_all = set()
    layer_types = set()
    for line in d.get("WT_LAYER", []):
        p = line.split("|")
        if len(p) < 2:
            continue
        name = p[1]
        layer_types.add(name)
        if in_use and name not in in_use:
            continue
        wt_all.add(name)
        mat = None
        for seg in p[2:]:
            if seg.startswith("mat="):
                mat = seg[4:].strip()
                break
        if mat and mat not in ("-", "", "无"):
            wt_with_mat.add(name)
    if not wt_all:
        wt_all = in_use or layer_types or wt_names
    f["wt_total"] = len(wt_all)
    f["wt_with_mat"] = len(wt_with_mat)

    # 材质命名质量
    mat_blast = " ".join(d.get("MAT", []))
    f["mat_fake"] = len(re.findall(r"渲染材质\d+-\d+-\d+", mat_blast))

    # 门窗规格命名
    spec = 0
    for line in d.get("OPENING_TYPE", []):
        tail = line.rsplit("::", 1)[-1]
        if re.search(r"[A-Z]{1,3}[甲乙丙]?\d{4}", tail) or re.search(r"[A-Z]{2}\d{4}", tail):
            spec += 1
    f["n_opening_spec"] = spec

    # 项目信息
    f["pi_name"] = one(d, "PI", "Name", "") or ""

    # 对象样式线宽
    lws = []
    for line in d.get("OBJSTYLE", []):
        m = re.search(r"lineWeight=(\d+)", line)
        if m:
            lws.append(int(m.group(1)))
    f["max_lineweight"] = max(lws) if lws else None
    return f


# ---------------------------------------------------------------- 规则

class Result(object):
    def __init__(self, rid, level, name, ok, detail, fix):
        self.rid, self.level, self.name = rid, level, name
        self.ok, self.detail, self.fix = ok, detail, fix

    def as_dict(self):
        return {"id": self.rid, "level": self.level, "name": self.name,
                "pass": bool(self.ok), "detail": self.detail, "fix": self.fix}


def check(f):
    R = []

    def add(rid, lvl, name, ok, detail, fix):
        R.append(Result(rid, lvl, name, ok, detail, fix))

    # --- F 级（一票否决）
    add("F1", "F", "长度单位为公制 mm",
        "millimeters" in (f["unit_len"] or ""),
        "Length=%s" % (f["unit_len"] or "?"),
        "新建文档用中文建筑样板或 Units.SetUnits(mm)")

    n_wall = f["n_wall"] or 0
    ut = f["unconnected_top"]
    ratio = (ut / float(n_wall)) if n_wall else 0.0
    add("F2", "F", "墙顶约束到标高（未连接比例 ≤5%）",
        n_wall > 0 and ratio <= 0.05,
        "unconnectedTop=%d/%d (%.0f%%)" % (ut, n_wall, ratio * 100),
        "Wall.Create 后设 TopConstraint = 上一层 Level + TopOffset")

    thick = f["wall_thickness"]
    over = sum(v for k, v in thick.items() if k > 350)
    t_ratio = (over / float(sum(thick.values()))) if thick else 0.0
    add("F3", "F", "墙厚上限 ≤350mm（>350 占比 ≤2%）",
        bool(thick) and t_ratio <= 0.02,
        "厚度分布=%s；>350mm 共 %d 面 (%.0f%%)" % (
            ", ".join("%g:%d" % (k, v) for k, v in sorted(thick.items())),
            over, t_ratio * 100),
        "双线配对加厚度上限；>350 视为配错，回查图纸重新配对")

    n_open = (f["n_door"] or 0) + (f["n_window"] or 0)
    opening_share = (f["n_wallopening"] / float(n_open + f["n_wallopening"])) \
        if (n_open + f["n_wallopening"]) else 0.0
    add("F4", "F", "门窗用真实族实例（洞口占比 ≤10%）",
        n_open > 0 and opening_share <= 0.10,
        "门=%d 窗=%d 矩形直墙洞口=%d" % (f["n_door"], f["n_window"], f["n_wallopening"]),
        "从族库载入门窗族，NewFamilyInstance 落位，禁 Opening 凑数")

    rm_share = (f["n_regularmodel"] / float(n_wall)) if n_wall else 0.0
    add("F5", "F", "不用常规模型凑构件（≤5% 墙数）",
        rm_share <= 0.05,
        "常规模型=%d / 墙=%d (%.0f%%)" % (f["n_regularmodel"], n_wall, rm_share * 100),
        "楼梯/栏杆/散水改用对应类别构件，常规模型只能做真正的异形")

    add("F6", "F", "明细表 ≥8 张",
        f["n_schedule"] >= 8,
        "明细表=%d" % f["n_schedule"],
        "从样板继承；缺则复制标准明细表（材料/外墙/内墙/楼板/楼梯/柱/门窗）")

    cov = (f["wt_with_mat"] / float(f["wt_total"])) if f["wt_total"] else 0.0
    add("F7", "F", "墙类型材质覆盖率 ≥80%",
        cov >= 0.80,
        "%d/%d 类型有材质 (%.0f%%)" % (f["wt_with_mat"], f["wt_total"], cov * 100),
        "复合层 Structure 层挂建筑材料（混凝土砌块/混凝土等）")

    n_h = len([k for k, v in f["wall_heights"].items() if v > 0])
    lv = sorted(f["level_elev"])
    if len(lv) >= 2:
        spans = set()
        for i in range(len(lv) - 1):
            spans.add(round(lv[i + 1] - lv[i]))
        # 女儿墙 / 设备基础矮墙豁免。
        # 标杆实测（住宅.rvt 全楼栋）：屋顶层 24 面 200 厚 1200mm 墙，
        # TopConstraint=未连接 + 固定用户高度 1200，本就不落任何标高间距。
        # 豁免须同时满足三条，否则回到主判：
        #   ① 所有矮墙 h <= PARAPET_MAX(1500)
        #   ② 矮墙全部位于最高的两个标高（女儿墙只能在顶/屋面层）
        #   ③ 矮墙面数占全部墙 <= 3%
        PARAPET_MAX = 1500.0
        top_names = set()
        for name, elev in (f.get("level_by_name") or {}).items():
            if lv[-2] - 5 <= elev <= lv[-1] + 5:
                top_names.add(name)
        lows = f.get("low_walls") or []
        low_h = sorted(set(int(round(x["h"])) for x in lows if x["h"]))
        low_out = [x for x in lows if x["level"] not in top_names]
        total_wall = sum(f["wall_heights"].values()) or 0
        low_share = (len(lows) / float(total_wall)) if total_wall else 0.0
        parapet_ok = (bool(lows) and all(h <= PARAPET_MAX for h in low_h)
                      and not low_out and low_share <= 0.03)
        allowed = set(spans)
        if parapet_ok:
            allowed |= set(low_h)
        bad = [h for h in f["wall_heights"] if h > 0 and not any(
            abs(h - s) <= 5 for s in allowed)]
        detail = "标高=%s 间距=%s 墙高=%s 非法=%s" % (
            lv, sorted(spans), sorted(f["wall_heights"]), sorted(bad))
        if lows:
            detail += "；矮墙 %d 面 %smm 位于 %s（%s）" % (
                len(lows), low_h, sorted(set(str(x["level"]) for x in lows)),
                "按女儿墙豁免(%.1f%%)" % (low_share * 100) if parapet_ok
                else "不满足豁免: 限顶层/<=%dmm/<=3%%" % int(PARAPET_MAX))
        add("F8", "F", "墙高必须等于某相邻标高间距（顶层矮墙豁免）",
            not bad, detail,
            "层高以图纸尺寸链为准；墙高取自标高间距，禁取 DXF z 跨度；"
            "女儿墙走 TopConstraint=未连接 + 固定高度 1200，且只准出现在顶层")
    else:
        add("F8", "F", "墙高必须等于某相邻标高间距", n_h <= 2,
            "标高不足2个，降级为墙高种类≤2：%s" % sorted(f["wall_heights"]),
            "至少建立 -1F/1F/2F 三个标高再判定")

    # --- H 级（必须修）
    vt = f["view_types"]
    has_elev = vt.get("Elevation", 0) >= 2
    add("H1", "H", "真立面 ≥2 个（非 Section 冒充）",
        has_elev,
        "Elevation=%d, Section=%d" % (vt.get("Elevation", 0), vt.get("Section", 0)),
        "View.CreateElevation 建东南西北立面，不要用剖面替代")

    add("H2", "H", "视图总数 ≥20 且含天花板/面积平面（数量下限，非质量）",
        f["n_view"] >= 20 and (vt.get("CeilingPlan", 0) + vt.get("AreaPlan", 0)) >= 1,
        "视图=%d，构成=%s" % (f["n_view"], vt),
        "数量达标≠可用：过此项后必须另查 视图样板≥1 / 平面 CropBoxActive=开 / 面积视图 Area>0；"
        "标杆此项 PASS 但其 8 个面积视图 Area=0、样板 0、过滤器 0、裁剪框全关")

    add("H3", "H", "无伪材质（渲染材质RGB 命名 ≤0）",
        f["mat_fake"] == 0,
        "伪材质=%d 项" % f["mat_fake"],
        "材质从建筑材料库选，禁手敲 渲染材质128-128-128")

    add("H4", "H", "墙类型数 4~20（4 档厚度复用类型）",
        4 <= f["wt_total"] <= 20,
        "墙类型=%d" % f["wt_total"],
        "按 100/200/250/300 建 4 档类型复用；逐段建型会让明细表与改层高一起失控"
        "（旧判据「材质数≥40」已废：标杆 89 个材质全是样板默认、自定义 0，数量与质量无关）")

    add("H5", "H", "门窗有规格命名（M0923/C1514 类 ≥4 型）",
        f["n_opening_spec"] >= 4,
        "带规格名类型=%d" % f["n_opening_spec"],
        "族类型命名带规格码，防火门带 FM甲/FM乙/FM丙 前缀")

    add("H6", "H", "墙碎化指数（每层 ≤150 面）",
        (n_wall / float(max(f["n_levels"], 1))) <= 150,
        "墙=%d / 标高=%d = %.0f 面/层" % (n_wall, f["n_levels"],
                                      n_wall / float(max(f["n_levels"], 1))),
        "只合并端点重合的同厚共线墙（区间重叠且间隙≈0）；"
        "门窗之间的墙垛（<1000mm 短墙）禁止按间隙阈值合并——标杆自身就有 34 段短墙全属墙垛")

    add("H7", "H", "门窗标记 ≥1 或显式声明不要",
        f["n_tag"] > 0,
        "门标记+窗标记=%d" % f["n_tag"],
        "视图放 Tag；不需标记时在交付说明写明理由")

    # --- M 级（记录）
    add("M1", "M", "有尺寸标注",
        (f["n_dim"] + f["n_autodim"]) > 0,
        "尺寸标注=%d 自动尺寸=%d" % (f["n_dim"], f["n_autodim"]),
        "出图视图补轴网与总尺寸")

    add("M2", "M", "项目信息已填",
        bool(f["pi_name"].strip()),
        "ProjectInfo.Name=%r" % f["pi_name"],
        "填项目名称/编号/所有者")

    add("M3", "M", "对象样式线宽 ≤1",
        f["max_lineweight"] is not None and f["max_lineweight"] <= 1,
        "最大线宽=%s" % f["max_lineweight"],
        "墙/门/窗/楼板线宽设 1")

    add("M4", "M", "轴网 ≥28",
        (f["n_grid"] or 0) >= 28,
        "轴网=%d" % (f["n_grid"] or 0),
        "按图纸尺寸链建全部轴线，含辅助轴")

    return R


# ---------------------------------------------------------------- main

LEVEL_ORDER = {"F": 0, "H": 1, "M": 2}


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    path = argv[1]
    min_level = "M"
    json_out = None
    for i, a in enumerate(argv):
        if a == "--json" and i + 1 < len(argv):
            json_out = argv[i + 1]
        if a == "--min-level" and i + 1 < len(argv):
            min_level = argv[i + 1].upper()
    if min_level not in LEVEL_ORDER:
        print("[ERR] --min-level 仅支持 F|H|M，收到: %r" % min_level)
        return 2

    try:
        d = load_dump(path)
        f = extract(d)
    except Exception as e:
        print("[ERR] 无法解析 dump: %s" % e)
        return 2

    results = check(f)
    gate = [r for r in results
            if (not r.ok) and LEVEL_ORDER[r.level] <= LEVEL_ORDER[min_level]]

    print("=" * 74)
    print("建筑基线体检  %s" % path)
    print("=" * 74)
    print("%-5s %-3s %-34s %-6s %s" % ("ID", "级", "检查项", "结果", "实测"))
    print("-" * 74)
    for r in results:
        print("%-5s %-3s %-34s %-6s %s" % (
            r.rid, r.level, r.name, "PASS" if r.ok else "FAIL", r.detail))
    print("-" * 74)

    f_fail = [r for r in results if not r.ok and r.level == "F"]
    h_fail = [r for r in results if not r.ok and r.level == "H"]
    m_fail = [r for r in results if not r.ok and r.level == "M"]
    total = len(results)
    passed = len([r for r in results if r.ok])
    print("合计 %d/%d 通过 | F 失败 %d | H 失败 %d | M 失败 %d" % (
        passed, total, len(f_fail), len(h_fail), len(m_fail)))

    if gate:
        print("\n[阻断项] 门槛=%s，以下必须修复后才可交付：" % min_level)
        for r in gate:
            print("  - [%s] %s：%s → %s" % (r.level, r.name, r.detail, r.fix))
    else:
        print("\n[通过] 门槛=%s，无阻断项。" % min_level)

    if json_out:
        payload = {"file": path, "facts": f, "results": [r.as_dict() for r in results],
                   "passed": passed, "total": total,
                   "gate_failed": [r.rid for r in gate]}
        with io.open(json_out, "w", encoding="utf-8") as fp:
            fp.write(json.dumps(payload, ensure_ascii=False, indent=2))
        print("JSON 已写: %s" % json_out)

    return 0 if not gate else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
