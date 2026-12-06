"""
图片批量处理（FlyknitBuddy 内置技能 image-processing）。只依赖 Pillow。
原图不动：结果写到 --out（默认：输入文件夹下的「处理后」）。
用法见 SKILL.md；python img.py <命令> -h 看参数。
"""

from __future__ import annotations

import argparse
import io
import os
import sys
from pathlib import Path

try:
    from PIL import Image, ImageDraw, ImageFilter, ImageFont, ImageOps
except ImportError:  # pragma: no cover
    print("缺少 Pillow：请先运行 python -m pip install pillow", file=sys.stderr)
    sys.exit(2)

EXTS = {".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif"}
FORMATS = {"jpg": "JPEG", "jpeg": "JPEG", "png": "PNG", "webp": "WEBP"}
FONT_CANDIDATES = [r"C:\Windows\Fonts\msyh.ttc", r"C:\Windows\Fonts\msyhbd.ttc", r"C:\Windows\Fonts\simhei.ttf",
                   r"C:\Windows\Fonts\simsun.ttc", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"]


def inputs(target: str, recursive: bool) -> list[Path]:
    p = Path(target)
    if p.is_file():
        return [p]
    if not p.is_dir():
        sys.exit(f"找不到：{target}")
    pattern = "**/*" if recursive else "*"
    files = sorted(f for f in p.glob(pattern) if f.is_file() and f.suffix.lower() in EXTS and "处理后" not in f.parts)
    if not files:
        sys.exit(f"{target} 里没有图片")
    return files


def out_dir(args, first: Path) -> Path:
    d = Path(args.out) if args.out else (first.parent / "处理后")
    d.mkdir(parents=True, exist_ok=True)
    return d


def parse_size(text: str) -> tuple[int, int]:
    try:
        w, h = text.lower().replace("*", "x").replace("×", "x").split("x")
        return int(w), int(h)
    except ValueError:
        sys.exit(f"尺寸写成 宽x高，比如 800x800：{text}")


def open_image(path: Path) -> Image.Image:
    img = Image.open(path)
    return ImageOps.exif_transpose(img)  # 手机拍的照片按方向转正


def save(img: Image.Image, dest: Path, fmt: str | None = None, quality: int = 90) -> Path:
    fmt = (fmt or dest.suffix.lstrip(".") or "png").lower()
    pil = FORMATS.get(fmt, "PNG")
    dest = dest.with_suffix("." + ("jpg" if pil == "JPEG" else fmt if fmt in FORMATS else "png"))
    if pil == "JPEG" and img.mode in ("RGBA", "LA", "P"):
        bg = Image.new("RGB", img.size, "white")
        bg.paste(img.convert("RGBA"), mask=img.convert("RGBA").split()[-1])
        img = bg
    kwargs = {"quality": quality, "optimize": True} if pil in ("JPEG", "WEBP") else {"optimize": True}
    img.save(dest, pil, **kwargs)
    return dest


def kb(path: Path) -> str:
    return f"{path.stat().st_size / 1024:.0f} KB"


def font(size: int):
    for f in FONT_CANDIDATES:
        if os.path.exists(f):
            return ImageFont.truetype(f, size)
    print("提示：没找到中文字体，中文水印可能显示成方块", file=sys.stderr)
    return ImageFont.load_default()


# ---------- 命令 ----------

def cmd_info(args):
    for f in inputs(args.input, args.recursive):
        with Image.open(f) as img:
            print(f"{f.name}\t{img.width}x{img.height}\t{img.format}\t{img.mode}\t{kb(f)}")


def cmd_resize(args):
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    for f in files:
        img = open_image(f)
        if args.size:
            w, h = parse_size(args.size)
            if args.pad:
                img = ImageOps.pad(img.convert("RGBA") if img.mode == "P" else img, (w, h), color=args.bg)
            else:
                img = img.copy()
                img.thumbnail((w, h), Image.LANCZOS)
        elif args.width or args.height:
            ratio = (args.width / img.width) if args.width else (args.height / img.height)
            img = img.resize((max(1, round(img.width * ratio)), max(1, round(img.height * ratio))), Image.LANCZOS)
        else:
            sys.exit("要给 --size、--width 或 --height")
        dest = save(img, d / f.name, f.suffix.lstrip("."))
        print(f"{f.name} -> {dest.name} {img.width}x{img.height}")
    print(f"完成 {len(files)} 张，输出：{d}")


def cmd_crop(args):
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    for f in files:
        img = open_image(f)
        if args.size:
            img = ImageOps.fit(img, parse_size(args.size), Image.LANCZOS)
        elif args.ratio:
            a, b = (float(x) for x in args.ratio.split(":"))
            target = a / b
            w, h = img.size
            if w / h > target:
                nw = round(h * target)
                img = img.crop(((w - nw) // 2, 0, (w - nw) // 2 + nw, h))
            else:
                nh = round(w / target)
                img = img.crop((0, (h - nh) // 2, w, (h - nh) // 2 + nh))
        else:
            sys.exit("要给 --ratio 或 --size")
        dest = save(img, d / f.name, f.suffix.lstrip("."))
        print(f"{f.name} -> {dest.name} {img.width}x{img.height}")
    print(f"完成 {len(files)} 张，输出：{d}")


def _encode(img: Image.Image, fmt: str, quality: int) -> bytes:
    buf = io.BytesIO()
    pil = FORMATS.get(fmt, "JPEG")
    if pil == "JPEG" and img.mode not in ("RGB", "L"):
        img = img.convert("RGB")
    img.save(buf, pil, quality=quality, optimize=True)
    return buf.getvalue()


def cmd_compress(args):
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    limit = args.max_kb * 1024
    for f in files:
        img = open_image(f)
        fmt = (args.format or ("jpg" if f.suffix.lower() in (".jpg", ".jpeg", ".bmp", ".tif", ".tiff") else "webp" if f.suffix.lower() == ".webp" else "jpg")).lower()
        data, quality, scale = b"", 92, 1.0
        work = img
        for _ in range(30):
            data = _encode(work, fmt, quality)
            if len(data) <= limit:
                break
            if quality > 50:
                quality -= 7
            else:
                scale *= 0.85
                work = img.resize((max(1, round(img.width * scale)), max(1, round(img.height * scale))), Image.LANCZOS)
        dest = (d / f.name).with_suffix(".jpg" if FORMATS.get(fmt) == "JPEG" else "." + fmt)
        dest.write_bytes(data)
        note = "" if len(data) <= limit else "（压不到目标大小，已尽量压缩）"
        print(f"{f.name} {kb(f)} -> {dest.name} {len(data) / 1024:.0f} KB 质量 {quality} 尺寸 {work.width}x{work.height}{note}")
    print(f"完成 {len(files)} 张，输出：{d}")


def cmd_convert(args):
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    for f in files:
        dest = save(open_image(f), d / f.stem, args.format, args.quality)
        print(f"{f.name} -> {dest.name} {kb(dest)}")
    print(f"完成 {len(files)} 张，输出：{d}")


def _place(position: str, canvas: tuple[int, int], item: tuple[int, int], margin: int) -> tuple[int, int]:
    W, H = canvas
    w, h = item
    return {
        "top-left": (margin, margin), "top-right": (W - w - margin, margin), "bottom-left": (margin, H - h - margin),
        "center": ((W - w) // 2, (H - h) // 2),
    }.get(position, (W - w - margin, H - h - margin))


def cmd_watermark(args):
    if not args.text and not args.image:
        sys.exit("要给 --text 或 --image")
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    mark = Image.open(args.image).convert("RGBA") if args.image else None
    for f in files:
        base = open_image(f).convert("RGBA")
        layer = Image.new("RGBA", base.size, (0, 0, 0, 0))
        margin = max(8, base.width // 40)
        alpha = int(255 * max(0.05, min(1.0, args.opacity)))
        if mark is not None:
            w = max(1, round(base.width * args.scale))
            m = mark.resize((w, max(1, round(mark.height * w / mark.width))), Image.LANCZOS)
            m.putalpha(m.getchannel("A").point(lambda v: v * alpha // 255))
            positions = [_place(args.position, base.size, m.size, margin)] if args.position != "tile" else [
                (x, y) for y in range(0, base.height, m.height * 3) for x in range(0, base.width, m.width * 2)]
            for pos in positions:
                layer.alpha_composite(m, pos)
        else:
            fnt = font(max(12, round(min(base.size) * args.size)))
            draw = ImageDraw.Draw(layer)
            box = draw.textbbox((0, 0), args.text, font=fnt)
            tw, th = box[2] - box[0], box[3] - box[1]
            if args.position == "tile":
                tile = Image.new("RGBA", (tw + th * 3, th * 4), (0, 0, 0, 0))
                ImageDraw.Draw(tile).text((th, th), args.text, font=fnt, fill=(128, 128, 128, alpha))
                tile = tile.rotate(25, expand=True)
                for y in range(0, base.height, tile.height):
                    for x in range(0, base.width, tile.width):
                        layer.alpha_composite(tile, (x, y))
            else:
                x, y = _place(args.position, base.size, (tw, th), margin)
                draw.text((x + 1, y + 1), args.text, font=fnt, fill=(0, 0, 0, alpha // 2))
                draw.text((x, y), args.text, font=fnt, fill=(255, 255, 255, alpha))
        out = Image.alpha_composite(base, layer)
        dest = save(out, d / f.name, f.suffix.lstrip("."))
        print(f"{f.name} -> {dest.name}")
    print(f"完成 {len(files)} 张，输出：{d}")


def cmd_collage(args):
    files = inputs(args.input, args.recursive)
    cols = max(1, args.cols)
    cw, ch = parse_size(args.cell)
    rows = (len(files) + cols - 1) // cols
    gap = max(0, args.gap)
    sheet = Image.new("RGB", (cols * cw + (cols + 1) * gap, rows * ch + (rows + 1) * gap), args.bg)
    for i, f in enumerate(files):
        cell = ImageOps.pad(open_image(f).convert("RGB"), (cw, ch), color=args.bg)
        sheet.paste(cell, (gap + (i % cols) * (cw + gap), gap + (i // cols) * (ch + gap)))
    dest = Path(args.output) if args.output else out_dir(args, files[0]) / "拼图.jpg"
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest = save(sheet, dest, dest.suffix.lstrip(".") or "jpg")
    print(f"拼好 {len(files)} 张（{cols} 列 x {rows} 行，{sheet.width}x{sheet.height}）：{dest}")


def cmd_border(args):
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    for f in files:
        img = ImageOps.expand(open_image(f), border=args.width, fill=args.color)
        dest = save(img, d / f.name, f.suffix.lstrip("."))
        print(f"{f.name} -> {dest.name} {img.width}x{img.height}")
    print(f"完成 {len(files)} 张，输出：{d}")


#: 各平台常用尺寸（宽, 高, 说明, 默认做法）。smart = 按画面内容裁，pad = 整张放进去补底色（不丢内容）
PRESETS: dict[str, tuple[int, int, str, str]] = {
    "taobao": (800, 800, "淘宝 / 天猫主图", "smart"),
    "jd": (800, 800, "京东主图", "smart"),
    "pdd": (750, 750, "拼多多主图", "smart"),
    "amazon": (2000, 2000, "亚马逊主图（白底，商品占满约 85%）", "pad"),
    "shopee": (1024, 1024, "Shopee / Lazada 主图", "smart"),
    "douyin": (1080, 1920, "抖音 / 视频号 / 快手竖版", "smart"),
    "xhs": (1242, 1660, "小红书笔记 3:4", "smart"),
    "moments": (1080, 1080, "朋友圈 / 方图", "smart"),
    "wechat-cover": (900, 383, "公众号头条封面", "smart"),
    "banner": (1920, 600, "网站横幅 Banner", "smart"),
    "ppt": (1920, 1080, "PPT / 横屏 16:9", "smart"),
    "instagram": (1080, 1350, "Instagram 竖图 4:5", "smart"),
    "facebook": (1200, 630, "Facebook / LinkedIn 分享图", "smart"),
    "a4": (2480, 3508, "A4 竖版海报（300dpi）", "pad"),
}


def _window(weights: list[float], size: int) -> int:
    """weights 里连续 size 个加起来最大的起点（一样大取靠中间的）"""
    n = len(weights)
    if size >= n:
        return 0
    cur = sum(weights[:size])
    best, best_at, mid = cur, 0, (n - size) / 2
    for i in range(1, n - size + 1):
        cur += weights[i + size - 1] - weights[i - 1]
        if cur > best + 1e-9 or (abs(cur - best) <= 1e-9 and abs(i - mid) < abs(best_at - mid)):
            best, best_at = cur, i
    return best_at


def smart_fit(img: Image.Image, size: tuple[int, int]) -> Image.Image:
    """
    裁成目标比例再缩放：裁剪框放在边缘细节最多的地方（商品、人、字一般都在那里），
    而不是死板地居中。只按一个方向挪（另一个方向本来就占满）。
    """
    tw, th = size
    w, h = img.size
    target = tw / th
    if abs(w / h - target) < 1e-3:
        return img.resize(size, Image.LANCZOS)
    small = img.convert("L")
    small.thumbnail((240, 240))
    edges = small.filter(ImageFilter.FIND_EDGES)
    sw, sh = edges.size
    px = edges.load()
    if w / h > target:  # 太宽：左右挪
        cw = max(1, round(sw * (h * target / w)))
        cols = [sum(px[x, y] for y in range(sh)) for x in range(sw)]
        x0 = round(_window(cols, cw) * w / sw)
        nw = round(h * target)
        box = (min(x0, w - nw), 0, min(x0, w - nw) + nw, h)
    else:  # 太高：上下挪
        ch = max(1, round(sh * (w / target / h)))
        rows = [sum(px[x, y] for x in range(sw)) for y in range(sh)]
        y0 = round(_window(rows, ch) * h / sh)
        nh = round(w / target)
        box = (0, min(y0, h - nh), w, min(y0, h - nh) + nh)
    return img.crop(box).resize(size, Image.LANCZOS)


def pad_fit(img: Image.Image, size: tuple[int, int], bg: str, fill: float = 0.92) -> Image.Image:
    """整张放进去（不丢内容），四周补底色；fill 是画面最多占多少"""
    tw, th = size
    inner = (max(1, round(tw * fill)), max(1, round(th * fill)))
    work = img.convert("RGBA") if img.mode in ("P", "LA") else img
    work = work.copy()
    work.thumbnail(inner, Image.LANCZOS)
    if work.width < inner[0] and work.height < inner[1]:  # 小图放大到框里
        r = min(inner[0] / work.width, inner[1] / work.height)
        work = work.resize((max(1, round(work.width * r)), max(1, round(work.height * r))), Image.LANCZOS)
    canvas = Image.new("RGB", size, bg)
    pos = ((tw - work.width) // 2, (th - work.height) // 2)
    if work.mode == "RGBA":
        canvas.paste(work, pos, work)
    else:
        canvas.paste(work.convert("RGB"), pos)
    return canvas


def cmd_sizes(args):
    if args.list:
        for key, (w, h, label, mode) in PRESETS.items():
            print(f"{key}\t{w}x{h}\t{label}\t{'补底色' if mode == 'pad' else '智能裁剪'}")
        return
    if not args.input:
        sys.exit("要给图片文件或文件夹")
    targets: list[tuple[str, int, int, str]] = []
    keys = list(PRESETS) if args.presets.strip().lower() == "all" else [k.strip().lower() for k in args.presets.split(",") if k.strip()]
    for k in keys:
        if k not in PRESETS:
            sys.exit(f"不认识的平台：{k}。可选：{'、'.join(PRESETS)}（或 all）")
        w, h, _, mode = PRESETS[k]
        targets.append((k, w, h, mode))
    for extra in args.size or []:
        w, h = parse_size(extra)
        targets.append((f"{w}x{h}", w, h, "smart"))
    if not targets:
        sys.exit("要给 --presets 或 --size")
    files = inputs(args.input, args.recursive)
    d = out_dir(args, files[0])
    for f in files:
        img = open_image(f)
        for name, w, h, mode in targets:
            mode = args.mode or mode
            if mode == "pad":
                out = pad_fit(img, (w, h), args.bg, 0.85 if name == "amazon" else 0.92)
            elif mode == "center":
                out = ImageOps.fit(img, (w, h), Image.LANCZOS)
            else:
                out = smart_fit(img, (w, h))
            sub = d / name
            sub.mkdir(parents=True, exist_ok=True)
            dest = save(out, sub / f.name, args.format or f.suffix.lstrip("."))
            print(f"{f.name} -> {name}/{dest.name} {w}x{h}（{'补底色' if mode == 'pad' else '居中裁' if mode == 'center' else '智能裁'}）")
    print(f"完成 {len(files)} 张 x {len(targets)} 种尺寸，输出：{d}（每种尺寸一个文件夹）")


def main(argv: list[str] | None = None) -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description="图片批量处理（原图不动）")
    sub = ap.add_subparsers(dest="cmd", required=True)

    def add(name, fn, help_text, optional_input=False):
        p = sub.add_parser(name, help=help_text)
        p.add_argument("input", nargs="?" if optional_input else None, help="图片文件或文件夹")
        p.add_argument("--out", help="输出文件夹（默认：输入旁边的「处理后」）")
        p.add_argument("--recursive", action="store_true", help="包含子文件夹")
        p.set_defaults(fn=fn)
        return p

    add("info", cmd_info, "看图片信息")
    p = add("resize", cmd_resize, "缩放")
    p.add_argument("--size"); p.add_argument("--width", type=int); p.add_argument("--height", type=int)
    p.add_argument("--pad", action="store_true"); p.add_argument("--bg", default="white")
    p = add("crop", cmd_crop, "裁剪")
    p.add_argument("--ratio"); p.add_argument("--size")
    p = add("compress", cmd_compress, "压缩到多大以内")
    p.add_argument("--max-kb", type=int, required=True); p.add_argument("--format")
    p = add("convert", cmd_convert, "转格式")
    p.add_argument("--format", required=True, choices=["jpg", "jpeg", "png", "webp"]); p.add_argument("--quality", type=int, default=90)
    p = add("watermark", cmd_watermark, "加水印")
    p.add_argument("--text"); p.add_argument("--image")
    p.add_argument("--position", default="bottom-right", choices=["bottom-right", "bottom-left", "top-right", "top-left", "center", "tile"])
    p.add_argument("--opacity", type=float, default=0.35); p.add_argument("--size", type=float, default=0.05); p.add_argument("--scale", type=float, default=0.18)
    p = add("collage", cmd_collage, "拼图")
    p.add_argument("--cols", type=int, default=3); p.add_argument("--cell", default="600x600"); p.add_argument("--gap", type=int, default=12)
    p.add_argument("--bg", default="white"); p.add_argument("--output")
    p = add("border", cmd_border, "加边框")
    p.add_argument("--width", type=int, default=20); p.add_argument("--color", default="white")
    p = add("sizes", cmd_sizes, "一张图出多个平台尺寸", optional_input=True)
    p.add_argument("--presets", default="", help="平台，逗号分隔，或 all；--list 看有哪些")
    p.add_argument("--size", action="append", help="另加自定义尺寸，可写多次，比如 --size 1200x800")
    p.add_argument("--mode", choices=["smart", "center", "pad"], help="不填按平台默认：smart 智能裁剪 / center 居中裁 / pad 补底色")
    p.add_argument("--bg", default="white"); p.add_argument("--format", choices=["jpg", "jpeg", "png", "webp"])
    p.add_argument("--list", action="store_true", help="列出平台尺寸")
    args = ap.parse_args(argv)
    args.fn(args)


if __name__ == "__main__":
    main()
