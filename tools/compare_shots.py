#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""compare_shots.py — 两套出图并排对比 + 信息量量化。

把"手搓 PIL 拼图"固化成 skill 能力：给定两个出图目录（如标杆 vs 自研），
按 <tag>_<楼层/iso>_<样式>.png 的**去 tag 后缀**配对，输出：
  1. 每对并排对比图（左 A 右 B，同高缩放）
  2. 信息量表：像素数 / 文件体积 / 墨水覆盖率，并给倍率
用来回答"图上到底少了多少东西"，替代肉眼看图扯皮。

用法：
  python compare_shots.py --a <目录A> --b <目录B> --a-tag good --b-tag v10 \
      --out <对比图输出目录> [--json stat.json]
退出码：0 有配对产出；1 无任何配对
"""
import argparse
import json
import os
import sys

try:
    from PIL import Image, ImageDraw
except ImportError:
    print("需要 Pillow：pip install pillow")
    sys.exit(2)


def index_dir(d, tag):
    """文件名去掉 '<tag>_' 前缀作为配对 key。

    两个 tag 共用同一目录时必须按前缀过滤，否则 A 索引会混入 B 的文件，
    only_a / only_b 统计全错（实测会报出"仅标杆有 10 张"这种鬼数字）。
    """
    out = {}
    if not os.path.isdir(d):
        return out
    for f in os.listdir(d):
        if not f.lower().endswith(".png"):
            continue
        key = f
        if tag:
            if not f.startswith(tag):
                continue
            key = f[len(tag):].lstrip("_-")
        out[key] = os.path.join(d, f)
    return out


def ink(path):
    with Image.open(path) as raw:
        im = raw.convert("L")
        w, h = im.size
        if w * h > 400000:
            step = max(int((w * h / 400000) ** 0.5), 1)
            im = im.resize((max(w // step, 1), max(h // step, 1)), Image.NEAREST)
        data = im.tobytes()
    return 100.0 * sum(1 for b in data if b < 245) / max(len(data), 1)


def stack(paths, labels, out, height=900, pad=16, bar=34):
    scaled = []
    for p in paths:
        with Image.open(p) as raw:
            im = raw.convert("RGB")
            r = height / im.height if im.height > height else 1.0
            scaled.append(im.resize((max(int(im.width * r), 1), max(int(im.height * r), 1)), Image.LANCZOS))
    W = sum(i.width for i in scaled) + pad * (len(scaled) + 1)
    H = max(i.height for i in scaled) + pad * 2 + bar
    canvas = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(canvas)
    x = pad
    for im, lab in zip(scaled, labels):
        canvas.paste(im, (x, pad + bar))
        d.text((x + 4, 10), lab, fill=(0, 0, 0))
        d.rectangle([x - 1, pad + bar - 1, x + im.width, pad + bar + im.height], outline=(180, 180, 180))
        x += im.width + pad
    os.makedirs(os.path.dirname(out) or ".", exist_ok=True)
    canvas.save(out)
    return canvas.size


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--a", required=True)
    ap.add_argument("--b", required=True)
    ap.add_argument("--a-tag", default="")
    ap.add_argument("--b-tag", default="")
    ap.add_argument("--a-label", default="A")
    ap.add_argument("--b-label", default="B")
    ap.add_argument("--out", required=True)
    ap.add_argument("--json", default="")
    a = ap.parse_args()

    ia, ib = index_dir(a.a, a.a_tag), index_dir(a.b, a.b_tag)
    keys = sorted(set(ia) & set(ib))
    rows, made = [], []
    for k in keys:
        pa, pb = ia[k], ib[k]
        with Image.open(pa) as _ia:
            wa, ha = _ia.size
        with Image.open(pb) as _ib:
            wb, hb = _ib.size
        ia_pct, ib_pct = ink(pa), ink(pb)
        sa, sb = os.path.getsize(pa), os.path.getsize(pb)
        dst = os.path.join(a.out, "cmp_" + os.path.splitext(k)[0] + ".png")
        size = stack([pa, pb], ["%s %dx%d" % (a.a_label, wa, ha), "%s %dx%d" % (a.b_label, wb, hb)], dst)
        made.append(dst)
        rows.append({
            "key": k,
            "a": {"file": os.path.basename(pa), "w": wa, "h": ha, "kb": round(sa / 1024, 1), "ink_pct": round(ia_pct, 2)},
            "b": {"file": os.path.basename(pb), "w": wb, "h": hb, "kb": round(sb / 1024, 1), "ink_pct": round(ib_pct, 2)},
            "ratio": {
                "ink": round(ia_pct / ib_pct, 2) if ib_pct else None,
                "kb": round(sa / sb, 2) if sb else None,
                "px": round((wa * ha) / float(wb * hb), 2) if wb * hb else None,
            },
            "compare_png": dst,
            "compare_size": list(size),
        })

    only_a = sorted(set(ia) - set(ib))
    only_b = sorted(set(ib) - set(ia))
    out = {"a": a.a, "b": a.b, "paired": len(rows), "only_a": only_a, "only_b": only_b,
           "rows": rows, "compare_files": made}
    print(json.dumps(out, ensure_ascii=False, indent=2))
    if a.json:
        jdir = os.path.dirname(os.path.abspath(a.json))
        if jdir:
            os.makedirs(jdir, exist_ok=True)
        with open(a.json, "w", encoding="utf-8") as f:
            json.dump(out, f, ensure_ascii=False, indent=2)
    print("[compare] 配对 %d 组，仅 %s 有 %d 张，仅 %s 有 %d 张"
          % (len(rows), a.a_label, len(only_a), a.b_label, len(only_b)))
    return 0 if rows else 1


if __name__ == "__main__":
    sys.exit(main())
