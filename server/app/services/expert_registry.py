"""
专家：草稿和发布的快照、编辑时的可选项、让 AI 按一句话起草一个专家。

一个专家就是一份配置（工作方式、知识、名片、几项可选的限制），员工端用同一个智能体循环来跑。
技能、连接器、工具默认全部沿用，以后新加的自动可用；这里列出的只是「优先用」或「不让用」。
"""

from __future__ import annotations

import json
import logging
import re

import httpx
from datetime import datetime, timedelta, timezone

from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Expert, ExpertUsageDaily, McpVendor, ModelConfig, SkillPackage
from ..schemas import EXPERT_ID_PATTERN, ExpertFields
from . import model_router

log = logging.getLogger("flyknit.experts")

#: 草稿和快照里的内容（不含 id、状态、版本这些管理信息）
FIELDS: tuple[str, ...] = tuple(ExpertFields.model_fields)

#: 员工端的内置工具。专家可以禁用其中一部分；连接器的工具按连接器限定
BUILTIN_TOOLS: dict[str, str] = {
    "read_file": "读取文件",
    "list_dir": "查看文件夹",
    "search_files": "搜索文件",
    "write_file": "写文件",
    "edit_file": "修改文件",
    "create_document": "生成 Word / Excel / PPT",
    "read_document": "读取 Word / Excel / PPT",
    "edit_document": "修改 Word / Excel / PPT",
    "delete_path": "删除文件",
    "run_shell": "执行命令",
    "open_app": "打开软件",
    "update_plan": "制定计划",
    "memory_write": "记住信息",
    "project_remember": "记到项目里",
    "memory_search": "查找记忆",
    "load_skill": "使用技能",
    "search_skills": "查找技能",
}

MAX_EXAMPLES = 8
MAX_TAGS = 4


def snapshot(e: Expert) -> dict:
    # 升级时新加的列在老行里是 NULL（例如 tags、author），按默认值算
    return from_snapshot({name: getattr(e, name) for name in FIELDS}).model_dump()


def normalize(data: dict) -> dict:
    """整理一份专家内容：去空白、去重、截断列表。"""
    out = dict(data)
    for key in ("name", "tagline", "category", "author", "description", "instructions", "knowledge", "avatar"):
        out[key] = (out.get(key) or "").strip()
    out["examples"] = _unique(out.get("examples") or [])[:MAX_EXAMPLES]
    out["tags"] = [t[:20] for t in _unique(out.get("tags") or [])][:MAX_TAGS]
    for key in ("preferred_skills", "mcp_servers", "disallowed_tools"):
        out[key] = _unique(out.get(key) or [])[:50]
    return out


def apply(e: Expert, data: ExpertFields) -> None:
    for name, value in normalize(data.model_dump()).items():
        if name in FIELDS:
            setattr(e, name, value)


def from_snapshot(snap: dict | None) -> ExpertFields:
    """快照 → 内容。老快照里没有的字段（以后新加的）按默认值补上，已经去掉的字段忽略。"""
    return ExpertFields.model_validate({k: v for k, v in (snap or {}).items() if k in FIELDS and v is not None})


def is_dirty(e: Expert) -> bool:
    """草稿和已发布的不一样。还没发布过的不算（状态已经说明了）。"""
    if not e.version:
        return False
    # 都补齐默认值再比：老快照里没有后来新加的字段，不算改过
    return from_snapshot(e.published).model_dump() != snapshot(e)


def _unique(items: list) -> list[str]:
    seen: list[str] = []
    for item in items:
        text = str(item).strip()
        if text and text not in seen:
            seen.append(text)
    return seen


# ---------- 使用量 ----------
def _today(tz_offset_hours: int = 8) -> str:
    return (datetime.now(timezone.utc) + timedelta(hours=tz_offset_hours)).strftime("%Y-%m-%d")


async def record_use(session: AsyncSession, expert_id: str, device_id: int) -> None:
    """员工向专家发了一句话：这台设备今天的次数 +1。"""
    day = _today()
    row = await session.scalar(select(ExpertUsageDaily).where(
        ExpertUsageDaily.expert_id == expert_id, ExpertUsageDaily.device_id == device_id, ExpertUsageDaily.day == day))
    if row is None:
        row = ExpertUsageDaily(expert_id=expert_id, device_id=device_id, day=day, uses=0)
        session.add(row)
    row.uses = (row.uses or 0) + 1
    await session.commit()


async def usage_totals(session: AsyncSession) -> dict[str, tuple[int, int]]:
    """每位专家的累计使用次数和用过的设备数。"""
    rows = await session.execute(
        select(ExpertUsageDaily.expert_id, func.sum(ExpertUsageDaily.uses), func.count(func.distinct(ExpertUsageDaily.device_id)))
        .group_by(ExpertUsageDaily.expert_id))
    return {expert_id: (int(uses or 0), int(users or 0)) for expert_id, uses, users in rows.all()}


# ---------- 编辑时的可选项 ----------
async def options(session: AsyncSession) -> dict:
    skills = (await session.scalars(
        select(SkillPackage).where(SkillPackage.enabled.is_(True)).order_by(SkillPackage.name))).all()
    vendors = (await session.scalars(
        select(McpVendor).where(McpVendor.enabled.is_(True)).order_by(McpVendor.sort_order, McpVendor.name))).all()
    models = (await session.scalars(
        select(ModelConfig).where(ModelConfig.enabled.is_(True)).order_by(ModelConfig.id))).all()
    return {
        "tools": [{"value": k, "label": v} for k, v in BUILTIN_TOOLS.items()],
        "skills": [{"value": s.name, "label": s.name, "detail": s.description[:200]} for s in skills],
        "mcp": [{"value": v.id, "label": v.name, "detail": v.description} for v in vendors],
        "models": [{"value": str(m.id), "label": m.name, "detail": m.model} for m in models
                   if not model_router.NON_CHAT_MODEL.search(m.model)],
    }


# ---------- AI 起草 ----------
class DraftError(Exception):
    pass


DRAFT_PROMPT = """你是企业智能体平台的「专家设计师」。管理员用一句话描述想要的专家，你据此设计这个专家的完整配置。

专家运行在员工电脑上的 AI 助手里：它能读写文件、执行命令、使用公司技能库里的技能、调用已接入的外部系统（MCP 连接器）。
你设计的是它的名片、工作方式和限制。

公司技能库里现有的技能（只能从这里选，没有合适的就留空）：
{skills}

已接入的外部系统（MCP 连接器，只能从这里选；留空表示员工连上的全部都能用）：
{mcp}

内置工具（disallowed_tools 只能从这里选）：
{tools}

只输出一个 JSON 对象，不要任何解释，字段如下：
{{
  "id": "英文小写标识，字母开头，只含字母数字下划线，如 mes_analyst",
  "name": "中文名称，如 MES生产分析专家",
  "avatar": "一个合适的 emoji",
  "tagline": "一句话介绍（20 字以内，显示在卡片上）",
  "category": "分类，如 生产 / 供应链 / IT / 行政 / 财务",
  "tags": ["2～3 个能力标签，每个 2～6 个字，如 产量分析、设备停机"],
  "description": "名片，固定四行：\\n负责：……\\n适合：……\\n不负责：……\\n需要的信息：……",
  "instructions": "工作方式（给这个专家的提示词）：它是谁、怎么理解任务、按什么思路分析、查数据时注意什么、结论怎么组织（结论先行，给出依据和数据来源，不确定的地方明确说明）、什么情况下停下来问用户。300～800 字，分条写",
  "knowledge": "",
  "examples": ["3～5 个员工会这样问的示例问题"],
  "preferred_skills": ["从上面技能列表里挑相关的，没有就空数组"],
  "mcp_servers": ["只在明确只该用某几个系统时才填，否则空数组"],
  "disallowed_tools": ["这个专家不该用的内置工具，如分析类专家不需要 delete_path"],
  "read_only": true 或 false（只做查询分析、不该改动任何文件的专家设为 true）,
  "helper": true 或 false（只有不绑定具体业务、谁都用得上的通用助手才设为 true，如信息调查、文件与内容理解、交付物评审；生产、财务这类业务专家一律 false）,
  "notes": ["给管理员的提示：比如需要的系统还没有接入 MCP、技能库里缺什么技能、知识里建议补充哪些固定信息"]
}}

knowledge 留空字符串，除非管理员的描述里给出了具体的固定信息（产线对应关系、编码规则等），那就整理进去。"""


def _listing(items: list[dict], empty: str) -> str:
    if not items:
        return empty
    lines = []
    for i in items[:80]:
        head = i["value"] if i["label"] == i["value"] else f"{i['value']}（{i['label']}）"
        lines.append(f"- {head}" + (f"：{i['detail']}" if i.get("detail") else ""))
    return "\n".join(lines)


def parse_json(text: str) -> dict:
    """模型的回答里取出 JSON 对象：可能包在 ```json 里，前后可能还有话。"""
    text = re.sub(r"<think>.*?</think>", "", text, flags=re.S)
    start = text.find("{")
    end = text.rfind("}")
    if start < 0 or end <= start:
        raise DraftError("AI 没有按格式返回，请再试一次")
    try:
        data = json.loads(text[start:end + 1])
    except json.JSONDecodeError as exc:
        raise DraftError("AI 返回的内容格式不对，请再试一次") from exc
    if not isinstance(data, dict):
        raise DraftError("AI 返回的内容格式不对，请再试一次")
    return data


def clean_draft(data: dict, opts: dict) -> dict:
    """AI 的草稿只留认得的东西：技能、连接器、工具必须是真实存在的。"""
    known = {key: {o["value"] for o in opts[key]} for key in ("skills", "mcp", "tools")}
    notes = [str(n).strip() for n in (data.get("notes") or []) if str(n).strip()][:8]

    def pick(key: str, kind: str) -> list[str]:
        raw = data.get(key) or []
        if not isinstance(raw, list):
            return []
        values = _unique(raw)
        dropped = [v for v in values if v not in known[kind]]
        if dropped and kind != "tools":
            notes.append(f"AI 建议的 {'、'.join(dropped)} 在{'技能库' if kind == 'skills' else '连接器'}里没有，已去掉")
        return [v for v in values if v in known[kind]]

    def text(key: str, limit: int) -> str:
        value = data.get(key)
        return str(value).strip()[:limit] if value is not None else ""

    slug = text("id", 40).lower()
    if not re.match(EXPERT_ID_PATTERN, slug):
        slug = ""
    examples = data.get("examples") if isinstance(data.get("examples"), list) else []
    out = {
        "id": slug,
        "name": text("name", 100) or "新专家",
        "avatar": text("avatar", 16),
        "tagline": text("tagline", 200),
        "category": text("category", 50),
        "tags": [str(t).strip()[:20] for t in _unique(data.get("tags") if isinstance(data.get("tags"), list) else [])][:MAX_TAGS],
        "description": text("description", 4000),
        "instructions": text("instructions", 20000),
        "knowledge": text("knowledge", 20000),
        "examples": _unique(examples)[:MAX_EXAMPLES],
        "preferred_skills": pick("preferred_skills", "skills"),
        "mcp_servers": pick("mcp_servers", "mcp"),
        "disallowed_tools": pick("disallowed_tools", "tools"),
        "read_only": bool(data.get("read_only")),
        "helper": bool(data.get("helper")),
        "notes": notes,
    }
    return out


async def draft(session: AsyncSession, http: httpx.AsyncClient, text: str) -> dict:
    opts = await options(session)
    prompt = DRAFT_PROMPT.format(
        skills=_listing(opts["skills"], "（技能库是空的）"),
        mcp=_listing(opts["mcp"], "（还没有接入任何外部系统）"),
        tools=_listing(opts["tools"], ""),
    )
    return clean_draft(await ask_json(session, http, prompt, text), opts)


async def ask_json(session: AsyncSession, http: httpx.AsyncClient, system: str, user: str, max_tokens: int | None = None) -> dict:
    """用「办事」场景的模型回答一次，取出回答里的 JSON 对象。按路由顺序，前一个不可用就换下一个。"""
    try:
        targets = await model_router.resolve(session, "agent")
    except model_router.NoRouteError as exc:
        raise DraftError("还没有配置「办事」场景的模型，没法让 AI 起草。请先在模型路由里配置") from exc
    messages = [{"role": "system", "content": system}, {"role": "user", "content": user}]
    payload: dict = {"messages": messages, "temperature": 0.3, "stream": False}
    if max_tokens:
        payload["max_tokens"] = max_tokens
    last_error = ""
    for target in targets:
        body = model_router.build_body(payload, target)
        try:
            resp = await http.post(target.url, json=body, headers=model_router.headers_for(target), timeout=180)
        except httpx.HTTPError as exc:
            last_error = f"连不上模型服务：{exc}"
            continue
        if resp.status_code in model_router.RETRYABLE_STATUS:
            last_error = f"模型服务暂时不可用（{resp.status_code}）"
            continue
        if resp.status_code >= 400:
            raise DraftError(f"模型返回错误（{resp.status_code}）：{resp.text[:200]}")
        try:
            content = resp.json()["choices"][0]["message"]["content"] or ""
        except (ValueError, KeyError, IndexError, TypeError) as exc:
            raise DraftError("模型返回的内容看不懂，请再试一次") from exc
        return parse_json(content)
    raise DraftError(last_error or "没有可用的模型")
