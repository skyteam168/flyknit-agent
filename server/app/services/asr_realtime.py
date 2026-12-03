"""
实时语音识别中转（录音纪要，docs/meeting-minutes.md）。

员工端把 16kHz 单声道 16 位 PCM 一小块一小块推给我们的服务端（WebSocket），服务端再转给百炼，
识别结果按统一格式推回去：{"type": "partial" | "final", "text", "begin", "end"}（毫秒）。
密钥、上游地址只在服务端，员工电脑只认我们的服务端。

上游两套协议，按模型名选（和阿里官方 dashscope SDK 2.x 一致）：

- task（任务式）：paraformer-realtime-*、fun-asr-realtime、gummy-realtime-*
  wss://{host}/api-ws/v1/inference，先发 run-task，等 task-started，之后发二进制音频；
  结果是 result-generated，payload.output.sentence = {text, begin_time, end_time, sentence_end?}，
  end_time 为空（或 sentence_end=false）时是这句还没说完的临时结果；最后发 finish-task，等 task-finished。
- realtime（会话式）：qwen3-asr-flash-realtime、qwen3-livetranslate-*
  wss://{host}/api-ws/v1/realtime?model=…，发 session.update（server_vad 自动断句），
  音频用 input_audio_buffer.append（base64），结果是
  conversation.item.input_audio_transcription.text（临时）/ .completed（定稿），最后发 session.finish。
"""

from __future__ import annotations

import base64
import json
import logging
import uuid
from dataclasses import dataclass, field
from typing import Any, AsyncIterator, Awaitable, Callable

log = logging.getLogger("flyknit.asr_realtime")

SAMPLE_RATE = 16000
BYTES_PER_SECOND = SAMPLE_RATE * 2

#: 连上游用的函数（测试里换成假的）。签名同 websockets.connect(url, additional_headers=..., open_timeout=...)
Connect = Callable[..., Awaitable[Any]]


async def _default_connect(url: str, headers: dict[str, str]) -> Any:
    import websockets

    return await websockets.connect(url, additional_headers=headers, open_timeout=15, max_size=2 ** 22)


CONNECT: Callable[[str, dict[str, str]], Awaitable[Any]] = _default_connect


class RealtimeError(Exception):
    """能直接给员工看的中文；kind 给员工端判断。"""

    def __init__(self, message: str, kind: str = "asr_failed"):
        super().__init__(message)
        self.kind = kind


@dataclass
class RealtimeTarget:
    model: str
    base_url: str
    api_key: str
    display_name: str = ""
    api: str = "auto"  # auto / task / realtime
    vocabulary_id: str | None = None
    hotwords: list[str] = field(default_factory=list)
    #: 额外参数：task 协议并进 parameters，realtime 协议并进 session
    parameters: dict[str, Any] | None = None

    @property
    def ws_root(self) -> str:
        u = self.base_url.rstrip("/")
        for suffix in ("/compatible-mode/v1", "/api/v1", "/v1"):
            if u.endswith(suffix):
                u = u[: -len(suffix)]
                break
        if u.startswith("https://"):
            return "wss://" + u[len("https://"):]
        if u.startswith("http://"):
            return "ws://" + u[len("http://"):]
        return u

    def protocol(self) -> str:
        if self.api in ("task", "realtime"):
            return self.api
        m = self.model.lower()
        return "realtime" if m.startswith("qwen") and ("asr" in m or "livetranslate" in m) else "task"


def short_lang(language: str) -> str:
    return (language or "zh").split("-")[0].lower()


class Upstream:
    """一次识别会话。start → 反复 send_audio → finish；events() 按统一格式吐结果，上游结束后停止。"""

    def __init__(self, target: RealtimeTarget, language: str, connect: Callable[..., Awaitable[Any]] | None = None):
        self.target = target
        self.language = short_lang(language)
        self._connect = connect or CONNECT
        self._ws: Any = None
        self._proto = target.protocol()
        self._task_id = uuid.uuid4().hex
        # realtime 协议的时间：speech_started / stopped 给的毫秒
        self._begin = 0
        self._end = 0

    @property
    def protocol(self) -> str:
        return self._proto

    def _headers(self) -> dict[str, str]:
        return {"Authorization": f"Bearer {self.target.api_key}"}

    async def start(self) -> None:
        root = self.target.ws_root
        try:
            if self._proto == "task":
                self._ws = await self._connect(f"{root}/api-ws/v1/inference", self._headers())
                params: dict[str, Any] = {"format": "pcm", "sample_rate": SAMPLE_RATE, "language_hints": [self.language]}
                if self.target.vocabulary_id:
                    params["vocabulary_id"] = self.target.vocabulary_id
                params.update(self.target.parameters or {})
                await self._ws.send(json.dumps({
                    "header": {"action": "run-task", "task_id": self._task_id, "streaming": "duplex"},
                    "payload": {"task_group": "audio", "task": "asr", "function": "recognition",
                                "model": self.target.model, "parameters": params, "input": {}},
                }))
                while True:
                    msg = json.loads(await self._ws.recv())
                    header = msg.get("header") or {}
                    if header.get("event") == "task-started":
                        return
                    if header.get("event") == "task-failed":
                        raise _task_error(header)
            else:
                self._ws = await self._connect(f"{root}/api-ws/v1/realtime?model={self.target.model}", self._headers())
                transcription: dict[str, Any] = {"language": self.language}
                if self.target.hotwords:
                    transcription["corpus"] = {"text": " ".join(self.target.hotwords)}
                session: dict[str, Any] = {
                    "modalities": ["text"],
                    "input_audio_format": "pcm",
                    "sample_rate": SAMPLE_RATE,
                    "input_audio_transcription": transcription,
                    "turn_detection": {"type": "server_vad", "silence_duration_ms": 800},
                }
                session.update(self.target.parameters or {})
                await self._ws.send(json.dumps({"event_id": uuid.uuid4().hex, "type": "session.update", "session": session}))
        except RealtimeError:
            raise
        except Exception as exc:  # noqa: BLE001  连不上、握手失败
            log.warning("连实时识别上游失败：%s", type(exc).__name__)
            raise RealtimeError("连不上语音识别服务，请稍后再试", "busy") from exc

    async def send_audio(self, pcm: bytes) -> None:
        if not pcm:
            return
        if self._proto == "task":
            await self._ws.send(pcm)
        else:
            await self._ws.send(json.dumps({
                "event_id": uuid.uuid4().hex, "type": "input_audio_buffer.append",
                "audio": base64.b64encode(pcm).decode(),
            }))

    async def finish(self) -> None:
        try:
            if self._proto == "task":
                await self._ws.send(json.dumps({
                    "header": {"action": "finish-task", "task_id": self._task_id, "streaming": "duplex"},
                    "payload": {"input": {}},
                }))
            else:
                await self._ws.send(json.dumps({"event_id": uuid.uuid4().hex, "type": "session.finish"}))
        except Exception:  # noqa: BLE001  上游已经断了
            pass

    async def close(self) -> None:
        try:
            if self._ws is not None:
                await self._ws.close()
        except Exception:  # noqa: BLE001
            pass

    async def events(self) -> AsyncIterator[dict[str, Any]]:
        while True:
            try:
                raw = await self._ws.recv()
            except Exception:  # noqa: BLE001  上游关了
                return
            if isinstance(raw, (bytes, bytearray)):
                continue
            try:
                msg = json.loads(raw)
            except ValueError:
                continue
            if self._proto == "task":
                header = msg.get("header") or {}
                event = header.get("event")
                if event == "task-failed":
                    raise _task_error(header)
                if event == "task-finished":
                    return
                if event != "result-generated":
                    continue
                sentence = ((msg.get("payload") or {}).get("output") or {}).get("sentence") or {}
                if sentence.get("heartbeat"):
                    continue
                text = str(sentence.get("text") or "")
                done = sentence.get("sentence_end")
                done = bool(done) if done is not None else sentence.get("end_time") is not None
                if not text and not done:
                    continue
                event = {"type": "final" if done else "partial", "text": text,
                         "begin": int(sentence.get("begin_time") or 0), "end": int(sentence.get("end_time") or 0)}
                # 说话人分离（模型配置 realtime_parameters 里开 diarization_enabled、且模型支持时才有）：透传编号
                if done and isinstance(sentence.get("speaker_id"), int):
                    event["speaker"] = sentence["speaker_id"]
                yield event
            else:
                kind = str(msg.get("type") or "")
                if kind == "error":
                    err = msg.get("error") if isinstance(msg.get("error"), dict) else {}
                    raise _realtime_error(err)
                if kind == "input_audio_buffer.speech_started":
                    self._begin = int(msg.get("audio_start_ms") or self._end)
                elif kind == "input_audio_buffer.speech_stopped":
                    self._end = int(msg.get("audio_end_ms") or self._end)
                elif kind.endswith("input_audio_transcription.completed"):
                    text = str(msg.get("transcript") or msg.get("text") or "")
                    if text:
                        yield {"type": "final", "text": text, "begin": self._begin, "end": self._end}
                elif kind.endswith("input_audio_transcription.text") or kind.endswith("input_audio_transcription.delta"):
                    text = str(msg.get("text") or "") + str(msg.get("stash") or msg.get("delta") or "")
                    if text:
                        yield {"type": "partial", "text": text, "begin": self._begin, "end": 0}
                elif kind in ("session.finished", "session.closed"):
                    return


_FRIENDLY = {
    "InvalidApiKey": ("语音识别服务的密钥不对，请联系 IT 检查后台配置", "asr_failed"),
    "Arrearage": ("语音识别服务的账户欠费了，请联系 IT", "asr_failed"),
    "Throttling": ("语音识别服务太忙了，请过一会儿再试", "busy"),
    "Model.AccessDenied": ("这个实时识别模型没有开通，请联系 IT", "asr_failed"),
}


def _friendly(code: str, message: str) -> RealtimeError:
    log.warning("实时识别上游出错 code=%s message=%s", code, message[:200])
    for prefix, (text, kind) in _FRIENDLY.items():
        if code.startswith(prefix):
            return RealtimeError(text, kind)
    return RealtimeError(f"语音识别出错了（{code or '未知'}）：{message[:120]}")


def _task_error(header: dict[str, Any]) -> RealtimeError:
    return _friendly(str(header.get("error_code") or ""), str(header.get("error_message") or ""))


def _realtime_error(err: dict[str, Any]) -> RealtimeError:
    return _friendly(str(err.get("code") or err.get("type") or ""), str(err.get("message") or ""))
