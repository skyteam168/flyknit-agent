"""工具规则的读取：后台写的 + 这台电脑范围内插件带来的（审计 P1-03 从 routers/tool_rules 挪来）。

员工端配置（routers/client）和执行池（routers/runner）都要下发规则，原来各自 import 另一个路由；
规则怎么写、后台接口仍在 routers/tool_rules。
"""

from __future__ import annotations

from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device
from . import plugin_scope, settings_store

KEY = "tool_rules"


async def current(session: AsyncSession, device: Device | None = None) -> list[dict]:
    """员工端配置里下发的规则（只带启用的）：后台写的 + 这台电脑范围内插件带来的。"""
    items = list((await settings_store.get_value(session, KEY, {"items": []})).get("items", []))
    for p in await plugin_scope.visible(session, device):
        for r in (p.manifest or {}).get("rules", []):
            items.append({**r, "name": f"[{p.name or p.id}] {r.get('name', '')}".strip()})
    return [r for r in items if r.get("enabled", True)]
