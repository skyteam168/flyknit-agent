"""
文字转语音（朗读回答），docs/read-aloud.md。

上游按模型名选接口（和阿里官方 dashscope SDK 2.x 的 resources/audio/http_tts.py 一致）：

- qwen3-tts-flash / qwen-tts 系列：POST {根}/api/v1/services/aigc/multimodal-generation/generation
- qwen-audio-*-tts / cosyvoice 系列：POST {根}/api/v1/services/audio/tts/SpeechSynthesizer
  两个都是 {"model", "input": {"text", "voice", "language_type"?}}，非流式时音频在 output.audio.url（24 小时内有效）。
- 其他厂商 / 自建：OpenAI 兼容 POST {base}/audio/speech，直接回音频字节。

服务端把音频下载下来再交给员工端：上游地址只有服务端连得上，员工电脑也不用知道是哪家。
"""

from __future__ import annotations

import base64
import logging
from dataclasses import dataclass, field
from typing import Any

import httpx

log = logging.getLogger("flyknit.tts")

#: 一次请求最多多少字（百炼 qwen3-tts-flash 单次上限 600 字左右，留余量）。长回答由员工端按句子切开分段要
MAX_TEXT = 500
MAX_AUDIO_BYTES = 20 * 1024 * 1024
REQUEST_TIMEOUT_SECONDS = 60.0

#: 没配音色时的默认值：只给明确支持的语言。越南语 qwen3-tts-flash 不支持，要 IT 换支持越南语的模型并配音色
DEFAULT_VOICES: dict[str, dict[str, str]] = {
    "qwen3-tts": {"zh": "Cherry", "en": "Cherry"},
    "qwen-tts": {"zh": "Cherry", "en": "Cherry"},
}
DEFAULT_LANGUAGE_TYPES = {"zh": "Chinese", "en": "English"}


class TtsError(Exception):
    """失败原因是能直接给员工看的中文。kind 给员工端判断要不要退回本机语音。"""

    def __init__(self, message: str, *, status: int = 502, kind: str = "tts_failed"):
        super().__init__(message)
        self.status = status
        self.kind = kind


@dataclass
class TtsTarget:
    model: str
    base_url: str
    api_key: str
    display_name: str = ""
    api: str = "auto"  # auto / dashscope_qwen / dashscope_speech / openai
    #: 语言 → 音色（"zh" / "en" / "vi"，也认 "zh-CN" 这样的写法）。IT 在模型配置 extra_body.tts_voices 里填
    voices: dict[str, str] = field(default_factory=dict)
    #: 语言 → language_type（qwen3-tts 用，比如 Chinese / English）
    language_types: dict[str, str] = field(default_factory=dict)
    #: 透传给上游的 parameters / 额外 input 字段（语速、音量、采样率……）
    parameters: dict[str, Any] | None = None
    extra_input: dict[str, Any] | None = None

    @property
    def root(self) -> str:
        u = self.base_url.rstrip("/")
        for suffix in ("/compatible-mode/v1", "/api/v1", "/v1"):
            if u.endswith(suffix):
                return u[: -len(suffix)]
        return u

    def protocol(self) -> str:
        if self.api in ("dashscope_qwen", "dashscope_speech", "openai"):
            return self.api
        if "dashscope" not in self.base_url and "aliyuncs.com" not in self.base_url:
            return "openai"
        if self.model.startswith("qwen-audio-"):
            return "dashscope_speech"
        return "dashscope_qwen" if self.model.startswith("qwen") else "dashscope_speech"

    def voice_for(self, lang: str) -> str | None:
        short = (lang or "zh").split("-")[0].lower()
        for key in (lang, short):
            if self.voices.get(key):
                return self.voices[key]
        for prefix, table in DEFAULT_VOICES.items():
            if self.model.startswith(prefix):
                return table.get(short)
        return None

    def language_type_for(self, lang: str) -> str | None:
        short = (lang or "zh").split("-")[0].lower()
        value = self.language_types.get(lang) or self.language_types.get(short)
        if value:
            return value
        return DEFAULT_LANGUAGE_TYPES.get(short) if self.model.startswith("qwen3-tts") else None


@dataclass
class SpeechAudio:
    data: bytes
    mime: str


def _sniff(data: bytes) -> str:
    if data[:4] == b"RIFF" and data[8:12] == b"WAVE":
        return "audio/wav"
    if data[:3] == b"ID3" or data[:2] in (b"\xff\xfb", b"\xff\xf3", b"\xff\xf2"):
        return "audio/mpeg"
    if data[:4] == b"OggS":
        return "audio/ogg"
    return "audio/wav"


_FRIENDLY = {
    "DataInspectionFailed": ("这段内容没通过语音服务的内容安全检查", "content_blocked"),
    "data_inspection_failed": ("这段内容没通过语音服务的内容安全检查", "content_blocked"),
    "Throttling": ("语音服务太忙了，请过一会儿再试", "busy"),
    "Arrearage": ("语音服务的账户欠费了，请联系 IT", "tts_failed"),
    "InvalidApiKey": ("语音服务的密钥不对，请联系 IT 检查后台配置", "tts_failed"),
    "Model.AccessDenied": ("这个语音模型没有开通，请联系 IT", "tts_failed"),
}


def _upstream_error(payload: Any, status: int) -> TtsError:
    code, message = "", ""
    if isinstance(payload, dict):
        output = payload.get("output") if isinstance(payload.get("output"), dict) else {}
        err = payload.get("error") if isinstance(payload.get("error"), dict) else {}
        code = str(payload.get("code") or output.get("code") or err.get("code") or err.get("type") or "")
        message = str(payload.get("message") or output.get("message") or err.get("message") or "")
    log.warning("语音合成上游出错 status=%s code=%s message=%s", status, code, message[:200])
    for prefix, (text, kind) in _FRIENDLY.items():
        if code.startswith(prefix):
            return TtsError(text, status=429 if kind == "busy" else 502, kind=kind)
    return TtsError(f"语音合成失败（{code or status}）：{message[:120] or '上游没有说明原因'}")


async def _json(resp: httpx.Response) -> Any:
    try:
        return resp.json()
    except ValueError:
        return {"message": resp.text[:300]}


async def _download(client: httpx.AsyncClient, url: str) -> SpeechAudio:
    if not url.startswith(("https://", "http://")):
        raise TtsError("语音服务返回的音频地址不对")
    async with client.stream("GET", url, timeout=REQUEST_TIMEOUT_SECONDS) as resp:
        if resp.status_code != 200:
            raise TtsError(f"语音生成了，但下载失败（HTTP {resp.status_code}），请再试一次")
        chunks, size = [], 0
        async for chunk in resp.aiter_bytes():
            size += len(chunk)
            if size > MAX_AUDIO_BYTES:
                raise TtsError("生成的语音太长了")
            chunks.append(chunk)
        mime = resp.headers.get("content-type", "").split(";")[0].strip()
    data = b"".join(chunks)
    return SpeechAudio(data, mime if mime.startswith("audio/") else _sniff(data))


def _headers(target: TtsTarget) -> dict[str, str]:
    return {"Authorization": f"Bearer {target.api_key}", "Content-Type": "application/json"}


async def _dashscope(client: httpx.AsyncClient, target: TtsTarget, path: str, text: str, voice: str, lang: str) -> SpeechAudio:
    input_: dict[str, Any] = dict(target.extra_input or {})
    input_["text"] = text
    input_["voice"] = voice
    if language_type := target.language_type_for(lang):
        input_["language_type"] = language_type
    body: dict[str, Any] = {"model": target.model, "input": input_}
    if target.parameters:
        body["parameters"] = target.parameters
    resp = await client.post(f"{target.root}/api/v1/{path}", json=body, headers=_headers(target),
                             timeout=REQUEST_TIMEOUT_SECONDS)
    payload = await _json(resp)
    if resp.status_code != 200 or (isinstance(payload, dict) and payload.get("code")):
        raise _upstream_error(payload, resp.status_code)
    output = payload.get("output") if isinstance(payload, dict) and isinstance(payload.get("output"), dict) else {}
    audio = output.get("audio") if isinstance(output.get("audio"), dict) else {}
    if url := audio.get("url"):
        return await _download(client, str(url))
    if data := audio.get("data"):
        raw = base64.b64decode(data)
        return SpeechAudio(raw, _sniff(raw))
    raise TtsError("语音服务没有返回音频")


async def _openai(client: httpx.AsyncClient, target: TtsTarget, text: str, voice: str) -> SpeechAudio:
    body: dict[str, Any] = {"model": target.model, "input": text, "voice": voice, "response_format": "mp3"}
    body.update(target.parameters or {})
    resp = await client.post(f"{target.base_url.rstrip('/')}/audio/speech", json=body, headers=_headers(target),
                             timeout=REQUEST_TIMEOUT_SECONDS)
    if resp.status_code != 200:
        raise _upstream_error(await _json(resp), resp.status_code)
    data = resp.content
    if not data:
        raise TtsError("语音服务没有返回音频")
    if len(data) > MAX_AUDIO_BYTES:
        raise TtsError("生成的语音太长了")
    mime = resp.headers.get("content-type", "").split(";")[0].strip()
    return SpeechAudio(data, mime if mime.startswith("audio/") else _sniff(data))


async def synthesize(client: httpx.AsyncClient, target: TtsTarget, text: str, lang: str) -> SpeechAudio:
    text = (text or "").strip()
    if not text:
        raise TtsError("没有要朗读的文字", status=400, kind="bad_request")
    if len(text) > MAX_TEXT:
        raise TtsError(f"一次最多朗读 {MAX_TEXT} 字，请分段", status=413, kind="bad_request")
    voice = target.voice_for(lang)
    if not voice:
        # 员工端收到这个就用这台电脑自带的语音念（比如 qwen3-tts-flash 不支持越南语）
        raise TtsError("语音模型没有配这种语言的音色", status=422, kind="unsupported_language")
    proto = target.protocol()
    try:
        if proto == "openai":
            return await _openai(client, target, text, voice)
        path = "services/aigc/multimodal-generation/generation" if proto == "dashscope_qwen" else "services/audio/tts/SpeechSynthesizer"
        return await _dashscope(client, target, path, text, voice, lang)
    except httpx.HTTPError as exc:
        log.warning("语音合成连不上上游：%s", type(exc).__name__)
        raise TtsError("连不上语音服务，请稍后再试", kind="busy") from exc
