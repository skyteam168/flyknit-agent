"""
生图（docs/image-generation.md）：员工端只说「画什么」，模型和密钥只在服务端。

支持三种上游协议，按模型配置的 extra_body.image_api 选（不填就按模型名和地址自动判断）：

1. dashscope_sync —— 百炼 multimodal-generation 同步接口：千问 Qwen-Image（qwen-image / -plus / -max）、
   万相 2.6 以后（wan2.6-t2i、wan2.7-image）、z-image 等。
   POST {根}/api/v1/services/aigc/multimodal-generation/generation
   input.messages=[{role:user, content:[{text}]}]，图在 output.choices[].message.content[].image。
2. dashscope_async —— 百炼 text2image 异步接口：万相 2.5 及以前（wanx-v1、wanx2.x-t2i、wan2.2/2.5-t2i）。
   POST {根}/api/v1/services/aigc/text2image/image-synthesis，带 X-DashScope-Async: enable，
   拿到 output.task_id 后轮询 GET {根}/api/v1/tasks/{task_id}，SUCCEEDED 时图在 output.results[].url。
3. openai —— OpenAI 兼容的 /images/generations（其他厂商、自建服务），图在 data[].b64_json 或 data[].url。

（协议细节按阿里官方 dashscope SDK 2.x 的 resources/images.py、_jobs.py 核对过。）

百炼给的图片地址只有 24 小时有效、而且员工电脑未必连得上，所以服务端把图下载下来再交给员工端（base64），
员工端存进自己的工作区。服务端不留图片。
"""

from __future__ import annotations

import asyncio
import base64
import logging
import re
import time
from dataclasses import dataclass
from typing import Any

import httpx

log = logging.getLogger("flyknit.image_gen")

MAX_PROMPT = 800  # 百炼 Qwen-Image 描述上限 800 字
MAX_NEGATIVE = 500
MAX_N = 4
MAX_IMAGE_BYTES = 20 * 1024 * 1024
POLL_TIMEOUT_SECONDS = 180.0
REQUEST_TIMEOUT_SECONDS = 180.0

#: 走 multimodal-generation 同步接口的模型（前缀匹配，带 -plus / -max / 日期后缀的一样）
SYNC_PREFIXES = ("qwen-image", "wan2.6", "wan2.7", "z-image", "kling-image", "vidu-image")
#: 能带参考图改图的模型（改图场景没配时，生图场景的模型是这些也能改）
EDIT_PREFIXES = ("qwen-image-edit", "wan2.6-image", "wan2.7-image")
MAX_REFERENCES = 3
MAX_REFERENCE_BYTES = 10 * 1024 * 1024

#: 员工端选的「形状」→ 各协议的尺寸。百炼用 宽*高，OpenAI 用 宽x高
SHAPES: dict[str, dict[str, str]] = {
    "square": {"qwen": "1328*1328", "wan": "1024*1024", "openai": "1024x1024"},
    "landscape": {"qwen": "1664*928", "wan": "1440*810", "openai": "1536x1024"},
    "portrait": {"qwen": "928*1664", "wan": "810*1440", "openai": "1024x1536"},
}


async def _wait(seconds: float) -> None:
    """轮询间隔（单独一个函数，测试里换掉它，不动全局的 asyncio.sleep）。"""
    await asyncio.sleep(seconds)


class ImageGenError(Exception):
    """生成失败，message 是能直接给员工看的中文。"""

    def __init__(self, message: str, *, status: int = 502, kind: str = "image_failed"):
        super().__init__(message)
        self.status = status
        self.kind = kind


@dataclass
class ImageTarget:
    model: str
    base_url: str
    api_key: str
    display_name: str = ""
    api: str = "auto"  # auto / dashscope_sync / dashscope_async / openai
    #: 透传给上游的额外参数（prompt_extend、watermark、style……），IT 在模型配置的 extra_body.image_parameters 里填
    parameters: dict[str, Any] | None = None

    @property
    def root(self) -> str:
        u = self.base_url.rstrip("/")
        for suffix in ("/compatible-mode/v1", "/api/v1", "/v1"):
            if u.endswith(suffix):
                return u[: -len(suffix)]
        return u

    def protocol(self) -> str:
        if self.api in ("dashscope_sync", "dashscope_async", "openai"):
            return self.api
        if "dashscope" not in self.base_url and "aliyuncs.com" not in self.base_url:
            return "openai"
        return "dashscope_sync" if self.model.startswith(SYNC_PREFIXES) else "dashscope_async"


@dataclass
class GeneratedImage:
    data: bytes
    mime: str


@dataclass
class ImageResult:
    images: list[GeneratedImage]
    model: str
    protocol: str
    failed: int = 0  # 要了 n 张、有几张没出来（内容审核挡下等）
    note: str = ""


def size_for(target: ImageTarget, shape: str) -> str:
    sizes = SHAPES.get(shape) or SHAPES["square"]
    proto = target.protocol()
    if proto == "openai":
        return sizes["openai"]
    return sizes["qwen"] if target.model.startswith("qwen-image") else sizes["wan"]


def _headers(target: ImageTarget, extra: dict[str, str] | None = None) -> dict[str, str]:
    h = {"Authorization": f"Bearer {target.api_key}", "Content-Type": "application/json"}
    if extra:
        h.update(extra)
    return h


_FRIENDLY = {
    "DataInspectionFailed": "描述或生成的图片没通过内容安全检查，请换个说法再试",
    "data_inspection_failed": "描述或生成的图片没通过内容安全检查，请换个说法再试",
    "IPInfringementSuspect": "描述里可能涉及版权或知名形象，请换个说法再试",
    "Throttling": "生图服务太忙了，请过一会儿再试",
    "Throttling.RateQuota": "生图服务太忙了，请过一会儿再试",
    "Arrearage": "生图服务的账户欠费了，请联系 IT",
    "InvalidApiKey": "生图服务的密钥不对，请联系 IT 检查后台配置",
    "Model.AccessDenied": "这个生图模型没有开通，请联系 IT",
}


def _upstream_error(payload: Any, status: int) -> ImageGenError:
    code, message = "", ""
    if isinstance(payload, dict):
        output = payload.get("output") if isinstance(payload.get("output"), dict) else {}
        err = payload.get("error") if isinstance(payload.get("error"), dict) else {}
        code = str(payload.get("code") or output.get("code") or err.get("code") or err.get("type") or "")
        message = str(payload.get("message") or output.get("message") or err.get("message") or "")
    friendly = next((v for k, v in _FRIENDLY.items() if code.startswith(k)), None)
    log.warning("生图上游出错 status=%s code=%s message=%s", status, code, message[:200])
    if friendly:
        return ImageGenError(friendly, status=429 if code.startswith("Throttling") else 502,
                             kind="content_blocked" if "Inspection" in code or "Infringement" in code else "image_failed")
    return ImageGenError(f"生图失败（{code or status}）：{message[:120] or '上游没有说明原因'}")


async def _json(resp: httpx.Response) -> Any:
    try:
        return resp.json()
    except ValueError:
        return {"message": resp.text[:300]}


async def _download(client: httpx.AsyncClient, url: str) -> GeneratedImage:
    if not url.startswith(("https://", "http://")):
        raise ImageGenError("生图服务返回的图片地址不对")
    async with client.stream("GET", url, timeout=60.0) as resp:
        if resp.status_code != 200:
            raise ImageGenError(f"图片生成了，但下载失败（HTTP {resp.status_code}），请再试一次")
        chunks, size = [], 0
        async for chunk in resp.aiter_bytes():
            size += len(chunk)
            if size > MAX_IMAGE_BYTES:
                raise ImageGenError("生成的图片太大了")
            chunks.append(chunk)
        mime = resp.headers.get("content-type", "image/png").split(";")[0].strip() or "image/png"
    data = b"".join(chunks)
    return GeneratedImage(data, mime if mime.startswith("image/") else _sniff(data))


def _sniff(data: bytes) -> str:
    if data[:8] == b"\x89PNG\r\n\x1a\n":
        return "image/png"
    if data[:3] == b"\xff\xd8\xff":
        return "image/jpeg"
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp"
    return "image/png"


def _params(target: ImageTarget, size: str, n: int, negative: str) -> dict[str, Any]:
    p: dict[str, Any] = {"n": n}
    if size:  # 改图时不传尺寸：按原图来
        p["size"] = size
    if negative:
        p["negative_prompt"] = negative
    p.update(target.parameters or {})
    return p


async def _dashscope_sync(client, target, prompt, negative, size, n, references=None) -> tuple[list[str], int]:
    # 改图：参考图在前、文字在后（和官方 SDK 的 _build_multimodal_input 一样，图片用 data URI 的 base64）
    content: list[dict[str, Any]] = [{"image": ref} for ref in references or []]
    content.append({"text": prompt})
    body = {
        "model": target.model,
        "input": {"messages": [{"role": "user", "content": content}]},
        "parameters": _params(target, size, n, negative),
    }
    url = f"{target.root}/api/v1/services/aigc/multimodal-generation/generation"
    resp = await client.post(url, json=body, headers=_headers(target), timeout=REQUEST_TIMEOUT_SECONDS)
    payload = await _json(resp)
    if resp.status_code != 200 or (isinstance(payload, dict) and payload.get("code")):
        raise _upstream_error(payload, resp.status_code)
    urls: list[str] = []
    for choice in (payload.get("output") or {}).get("choices") or []:
        for part in ((choice or {}).get("message") or {}).get("content") or []:
            if isinstance(part, dict) and part.get("image"):
                urls.append(str(part["image"]))
    return urls, max(0, n - len(urls))


async def _dashscope_async(client, target, prompt, negative, size, n) -> tuple[list[str], int]:
    body: dict[str, Any] = {"model": target.model, "input": {"prompt": prompt}, "parameters": _params(target, size, n, "")}
    if negative:
        body["input"]["negative_prompt"] = negative
    url = f"{target.root}/api/v1/services/aigc/text2image/image-synthesis"
    resp = await client.post(url, json=body, headers=_headers(target, {"X-DashScope-Async": "enable"}), timeout=60.0)
    payload = await _json(resp)
    task_id = ((payload or {}).get("output") or {}).get("task_id") if isinstance(payload, dict) else None
    if resp.status_code != 200 or not task_id:
        raise _upstream_error(payload, resp.status_code)
    # 轮询：1 秒起，每次翻倍，最多 8 秒一次（和官方 SDK 一样），总共最多等 3 分钟
    deadline = time.monotonic() + POLL_TIMEOUT_SECONDS
    interval = 1.0
    while True:
        await _wait(interval)
        interval = min(interval * 2, 8.0)
        r = await client.get(f"{target.root}/api/v1/tasks/{task_id}", headers=_headers(target), timeout=30.0)
        data = await _json(r)
        output = (data or {}).get("output") or {} if isinstance(data, dict) else {}
        status = str(output.get("task_status") or "")
        if status == "SUCCEEDED":
            results = output.get("results") or []
            urls = [str(x["url"]) for x in results if isinstance(x, dict) and x.get("url")]
            if not urls:
                # 每张图都被挡下时，原因在 results[].code
                first = next((x for x in results if isinstance(x, dict) and x.get("code")), None)
                raise _upstream_error(first or data, 200)
            return urls, max(0, n - len(urls))
        if status in ("FAILED", "CANCELED", "UNKNOWN"):
            raise _upstream_error(data, r.status_code)
        if time.monotonic() > deadline:
            raise ImageGenError("生图排队太久了（超过 3 分钟），请过一会儿再试", status=504)


async def _openai(client, target, prompt, negative, size, n) -> tuple[list[GeneratedImage | str], int]:
    body: dict[str, Any] = {"model": target.model, "prompt": prompt if not negative else f"{prompt}\n避免：{negative}",
                            "n": n, "size": size, "response_format": "b64_json"}
    body.update(target.parameters or {})
    base = target.base_url.rstrip("/")
    resp = await client.post(f"{base}/images/generations", json=body, headers=_headers(target), timeout=REQUEST_TIMEOUT_SECONDS)
    payload = await _json(resp)
    if resp.status_code != 200:
        raise _upstream_error(payload, resp.status_code)
    out: list[GeneratedImage | str] = []
    for item in (payload or {}).get("data") or []:
        if not isinstance(item, dict):
            continue
        if item.get("b64_json"):
            raw = base64.b64decode(item["b64_json"])
            out.append(GeneratedImage(raw, _sniff(raw)))
        elif item.get("url"):
            out.append(str(item["url"]))
    return out, max(0, n - len(out))


def clean_prompt(prompt: str) -> str:
    prompt = re.sub(r"\s+", " ", prompt or "").strip()
    if not prompt:
        raise ImageGenError("要画什么还没说", status=400, kind="invalid_request")
    return prompt[:MAX_PROMPT]


def _reference_type(data: bytes) -> str | None:
    if data[:8] == b"\x89PNG\r\n\x1a\n":
        return "image/png"
    if data[:3] == b"\xff\xd8\xff":
        return "image/jpeg"
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp"
    if data[:2] == b"BM":
        return "image/bmp"
    return None


def reference_uri(data: bytes) -> str:
    """参考图 → data URI。只认常见图片格式，按文件头判断（不信员工端报的类型）。"""
    if not data:
        raise ImageGenError("参考图是空的", status=400, kind="invalid_request")
    if len(data) > MAX_REFERENCE_BYTES:
        raise ImageGenError("参考图太大了（单张最大 10 MB），请先压缩一下", status=400, kind="invalid_request")
    mime = _reference_type(data)
    if mime is None:
        raise ImageGenError("参考图只支持 PNG、JPG、WEBP、BMP", status=400, kind="invalid_request")
    return f"data:{mime};base64,{base64.b64encode(data).decode('ascii')}"


def can_edit(target: ImageTarget) -> bool:
    return target.model.startswith(EDIT_PREFIXES)


async def generate(client: httpx.AsyncClient, target: ImageTarget, prompt: str, *, negative: str = "",
                   shape: str = "square", n: int = 1, references: list[str] | None = None) -> ImageResult:
    prompt = clean_prompt(prompt)
    negative = (negative or "").strip()[:MAX_NEGATIVE]
    n = max(1, min(MAX_N, int(n or 1)))
    references = (references or [])[:MAX_REFERENCES]
    # 改图默认保持原图尺寸；员工明确要横图 / 竖图 / 方图时才传
    size = "" if references and shape in ("", "keep") else size_for(target, shape or "square")
    proto = target.protocol()
    if references and proto != "dashscope_sync":
        raise ImageGenError("现在配置的改图模型不支持参考图：请 IT 在「模型路由」给「AI 改图」选百炼的 qwen-image-edit-plus 这类模型",
                            status=503, kind="image_not_configured")
    try:
        if proto == "dashscope_sync":
            items, failed = await _dashscope_sync(client, target, prompt, negative, size, n, references)
        elif proto == "dashscope_async":
            items, failed = await _dashscope_async(client, target, prompt, negative, size, n)
        else:
            items, failed = await _openai(client, target, prompt, negative, size, n)
    except httpx.TimeoutException as exc:
        raise ImageGenError("生图服务响应太慢，请过一会儿再试", status=504) from exc
    except httpx.HTTPError as exc:
        raise ImageGenError(f"连不上生图服务：{exc.__class__.__name__}", status=502) from exc
    images: list[GeneratedImage] = []
    for item in items:
        images.append(item if isinstance(item, GeneratedImage) else await _download(client, item))
    if not images:
        raise ImageGenError("生图服务没有返回图片，请换个说法再试")
    note = f"要了 {n} 张，有 {failed} 张没有通过内容检查或没生成出来" if failed else ""
    return ImageResult(images=images, model=target.display_name or target.model, protocol=proto, failed=failed, note=note)
