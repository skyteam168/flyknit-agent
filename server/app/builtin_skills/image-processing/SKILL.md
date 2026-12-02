---
name: image-processing
description: 批量处理图片：统一尺寸、裁剪、压缩、加文字或图片水印、转换格式（JPG/PNG/WEBP）、拼图、加白边、查看图片信息。员工要「把这些产品图统一成 800×800」「压缩到 500KB 以内」「加公司水印」「拼成一张图」「转成 JPG」时使用。
version: 1.0.0
author: FlyknitBuddy
category: design
---

# 图片批量处理

用自带的脚本 `scripts/img.py`（Python + Pillow）处理图片。**原图不动**，结果默认放到输入文件夹旁边的「处理后」文件夹里。

## 先准备

1. 确认有 Python：`python --version`。没有的话告诉员工请 IT 在后台「运行环境」下发 Python，不要换别的办法绕。
2. 确认有 Pillow：`python -c "import PIL"`。没有就 `python -m pip install pillow`（会请员工确认）。
3. 脚本路径：用 load_skill 时给出的技能目录，`python "<技能目录>\scripts\img.py" <命令> ...`。

## 命令

所有命令都能接**文件或文件夹**（文件夹会处理里面所有图片，加 `--recursive` 包含子文件夹），`--out` 指定输出文件夹。

| 要做什么 | 命令 |
| --- | --- |
| 看图片信息（尺寸、格式、大小） | `info <输入>` |
| 统一尺寸（等比缩放到框里，`--pad` 补白边成正好这个尺寸） | `resize <输入> --size 800x800 [--pad] [--bg white]` |
| 按宽度或高度缩放 | `resize <输入> --width 1200` / `--height 600` |
| 裁剪（居中裁成这个比例或尺寸） | `crop <输入> --ratio 1:1` / `--size 800x600` |
| 压缩到多大以内（自动降质量，必要时缩小） | `compress <输入> --max-kb 500 [--format jpg]` |
| 转格式 | `convert <输入> --format jpg|png|webp [--quality 90]` |
| 文字水印 | `watermark <输入> --text "仅供内部使用" [--position bottom-right|center|tile] [--opacity 0.35] [--size 0.05]` |
| 图片水印（如公司 logo） | `watermark <输入> --image logo.png [--position bottom-right] [--scale 0.18]` |
| 拼图 | `collage <输入> --cols 3 [--cell 600x600] [--gap 12] [--bg white] --output 拼图.jpg` |
| 加边框 / 留白 | `border <输入> --width 20 [--color white]` |

## 要点

- 先 `info` 看一眼有多少张、多大，再处理；处理完把输出文件夹和张数告诉员工。
- 中文水印字体：脚本自动找 Windows 的微软雅黑 / 黑体，找不到会提示。
- 压缩做不到目标大小时脚本会说明（比如图本身很复杂），如实告诉员工，不要反复重试。
- 不要直接覆盖原图；员工明确要求覆盖时，先说明不能撤销再确认。
