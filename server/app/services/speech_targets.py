"""语音的上游目标：从数据库里的模型配置拼出 ASR / 朗读上游（从 routers/speech.py 拆出来，审计 P1-03）。

手机端、录音纪要后台、管理后台的「测试」都要用，放在 services 里，路由之间不再互相 import。
地址、模型名、密钥都不在代码里。
"""

from sqlalchemy.ext.asyncio import AsyncSession

from . import asr, model_router, tts

#: 员工端 / 手机端可以上传的录音格式（客户端录的是 16kHz 单声道 WAV，别的格式也收，交给上游判断）
ALLOWED_FORMATS = {"wav", "mp3", "m4a", "aac", "ogg", "opus", "flac", "amr", "webm"}


async def build_target(session: AsyncSession) -> asr.AsrTarget:
    """从数据库里的模型配置拼出一个 ASR 上游。地址、模型名、密钥都不在代码里。"""
    targets = await model_router.resolve(session, "asr")
    t = targets[0]
    extra = t.extra_body or {}
    hotwords = extra.get("hotwords")
    if isinstance(hotwords, str):
        hotwords = [w for w in (p.strip() for p in hotwords.replace("，", ",").split(",")) if w]
    return asr.AsrTarget(
        model=t.upstream_model,
        # model_router 给的是 /chat/completions，这里要的是服务根地址
        base_url=t.url[: -len("/chat/completions")] if t.url.endswith("/chat/completions") else t.url,
        api_key=t.api_key,
        transport=str(extra.get("asr_transport") or "auto"),
        language=extra.get("asr_language") or None,
        vocabulary_id=extra.get("asr_vocabulary_id") or None,
        hotwords=list(hotwords or []),
        display_name=t.display_name,
    )


async def build_tts_target(session: AsyncSession) -> tts.TtsTarget:
    """「朗读」场景（tts）配的模型。音色、language_type、语速等写在模型配置的 extra_body 里。"""
    return tts_target_from((await model_router.resolve(session, "tts"))[0])


def tts_target_from(t) -> tts.TtsTarget:
    """网关的模型目标 → 朗读目标（后台「测试」朗读模型也用这个，和员工端走的完全一样）。"""
    extra = t.extra_body or {}

    def table(key: str) -> dict[str, str]:
        value = extra.get(key)
        return {str(k): str(v) for k, v in value.items() if v} if isinstance(value, dict) else {}

    return tts.TtsTarget(
        model=t.upstream_model,
        base_url=t.url.rsplit("/chat/completions", 1)[0],
        api_key=t.api_key,
        display_name=t.display_name,
        api=str(extra.get("tts_api") or "auto"),
        voices=table("tts_voices"),
        language_types=table("tts_language_types"),
        parameters=extra.get("tts_parameters") if isinstance(extra.get("tts_parameters"), dict) else None,
        extra_input=extra.get("tts_input") if isinstance(extra.get("tts_input"), dict) else None,
    )
