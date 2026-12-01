"""
敏感保护（docs/data-protection.md「企业字典与检测规则」）：在服务端网关里、发给模型之前找出企业自己的敏感数据。

两样东西：
- **检测规则**：正则 + 关键词 + 熵值（和 gitleaks 的 TOML 格式兼容）。系统预置的是 gitleaks 那两百多条密钥规则（命中就隐藏，
  不还原）；IT 可以加企业规则（比如合约号格式），选「隐藏」或者「换成代号」（[合约号_1]，回答时换回原值）。
- **企业字典**：员工（姓名、工号、手机、身份证、银行卡）、款式 / 型号、合约号、客户 / 供应商……逐字匹配，换成代号。
  员工自己加的「我的保护词」也在这里，只对他自己的请求生效（只会加严）。

字典只放在服务端，员工电脑上没有。匹配是查表：文字扫一遍、每个词查一次哈希表，和字典大小基本无关
（10 万字的请求几十毫秒；办事任务每一步只多一段新内容，按内容缓存，通常一两毫秒）。

写法变体：英文 / 数字按「大小写、空格、横线、下划线不算」比较（VAPOR 17 = Vapor17 = vapor-17 = 文件名里的 Vapor_17），
数字串里的空格、横线不算（手机号 0981 604 905），越南 / 中国手机号前面加了国家码（84、+84、86）也认得。
容易误伤的短词（REACT、AIR 这种 5 个字母以内的单词、两个字的中文名）要附近有「款 / 型号 / 姓名 / 员工……」这类字样才换。
"""

from __future__ import annotations

import logging
import math
import re
import tomllib
import warnings
from collections import Counter, OrderedDict
from dataclasses import dataclass, field
from pathlib import Path
from typing import Iterable

log = logging.getLogger("flyknit.dlp")

# ---------- 字典的类别 ----------

#: 类别 → 代号里的名字（[姓名_1]）。custom 用条目自己的名字
CATEGORIES: dict[str, str] = {
    "person": "姓名",
    "employee_id": "工号",
    "phone": "手机号",
    "id_card": "身份证",
    "bank_card": "银行卡",
    "model": "款式",
    "contract": "合约号",
    "partner": "客户",
    "custom": "敏感词",
}

#: 附近要有这些字样才换（只对「容易误伤」的条目：短英文单词、两个字的中文名）
_CONTEXT: dict[str, tuple[str, ...]] = {
    "person": ("姓名", "员工", "工号", "同事", "组长", "班长", "主管", "经理", "先生", "女士", "师傅", "工人", "职员", "人员",
               "名字", "叫", "签字", "负责人", "nhân viên", "họ tên", "tên", "anh ", "chị ", "name", "mr", "ms"),
    "model": ("款", "型号", "鞋", "楦", "模具", "订单", "样品", "颜色", "配色", "model", "style", "sku", "art", "mẫu", "giày",
              "đơn", "po", "工艺", "工单", "量产"),
    "partner": ("客户", "供应商", "品牌", "厂商", "customer", "brand", "vendor", "supplier", "khách", "nhà cung cấp"),
}
_CONTEXT_DEFAULT = ("款", "型号", "合约", "合同", "订单", "客户", "员工", "姓名", "工号", "model", "style", "po", "contract")
_WINDOW = 16

# ---------- 文字切分 ----------

_LATIN = re.compile(r"[0-9A-Za-zÀ-ɏḀ-ỿ]+")
_CJK = re.compile(r"[㐀-䶿一-鿿]+")
#: 数字串：中间允许单个空格、横线、点（0981 604 905、6222-0212-…）
_DIGITS = re.compile(r"(?<![0-9A-Za-z])\+?\d(?:[ \-.]?\d){4,}(?![0-9A-Za-z])")
_GAP_BAD = re.compile(r"[^\s\-_.]")
#: 已经换过的代号 / 隐藏标记：后面的步骤不能再碰
PLACEHOLDER_ANY = re.compile(r"[\[【][^\[\]【】\s_]{1,12}_\d{1,4}[\]】]|〔已隐藏〕")


def norm_tokens(text: str) -> list[str]:
    return [t.casefold() for t in _LATIN.findall(text)]


def digits_of(text: str) -> str:
    return re.sub(r"\D", "", text)


def phone_variants(digits: str) -> set[str]:
    """员工手机号的各种写法：0981604905 → 84981604905、840981604905；13812345678 → 8613812345678。"""
    out = {digits}
    if digits.startswith("0") and len(digits) >= 9:
        out |= {"84" + digits[1:], "84" + digits}
    elif digits.startswith("84") and len(digits) >= 10:
        rest = digits[2:]
        out |= {rest if rest.startswith("0") else "0" + rest, "84" + ("0" + rest if not rest.startswith("0") else rest)}
    if len(digits) == 11 and digits.startswith("1"):
        out.add("86" + digits)
    elif len(digits) == 13 and digits.startswith("861"):
        out.add(digits[2:])
    return out


def shannon(s: str) -> float:
    if not s:
        return 0.0
    counts = Counter(s)
    n = len(s)
    return -sum(c / n * math.log2(c / n) for c in counts.values())


# ---------- 检测规则 ----------


def go_regex_to_python(rx: str) -> str:
    """
    gitleaks 用的是 Go（RE2）正则。Python 和它几乎一样，差两点：
    - 中途出现的 `(?i)`：Go 里从这里到所在分组结束都不区分大小写，Python 只认写在最前面的 → 改成 `(?i:…)` 包住那一段；
    - `\\z`（字符串末尾）→ Python 的 `\\Z`。
    """
    rx = rx.replace(r"\z", r"\Z")
    lead = ""
    if rx.startswith("(?i)"):
        lead, rx = "(?i)", rx[4:]
    out = []
    i = 0
    while i < len(rx):
        if rx.startswith("(?i)", i):
            if lead:
                i += 4  # 已经整体不区分大小写了
                continue
            # 找到所在分组的结尾（跳过转义和字符集）
            depth, j, in_class = 0, i + 4, False
            while j < len(rx):
                c = rx[j]
                if c == "\\":
                    j += 2
                    continue
                if in_class:
                    in_class = c != "]"
                elif c == "[":
                    in_class = True
                elif c == "(":
                    depth += 1
                elif c == ")":
                    if depth == 0:
                        break
                    depth -= 1
                j += 1
            out.append("(?i:" + go_regex_to_python(rx[i + 4:j]) + ")")
            i = j
            continue
        if rx[i] == "\\" and i + 1 < len(rx):
            out.append(rx[i:i + 2])
            i += 2
            continue
        out.append(rx[i])
        i += 1
    return lead + "".join(out)


@dataclass
class Rule:
    id: str
    name: str
    source: str  # system / enterprise
    pattern: re.Pattern[str]
    keywords: tuple[str, ...] = ()
    entropy: float | None = None
    group: int | None = None
    #: hide：换成〔已隐藏〕，不还原（密码、密钥）；replace：换成 [label_n]，回答时换回原值（合约号这类）
    action: str = "hide"
    label: str = "敏感词"
    scopes: frozenset[str] = frozenset()


def compile_rule(rid: str, name: str, source: str, regex: str, keywords: Iterable[str] = (), entropy: float | None = None,
                 group: int | None = None, action: str = "hide", label: str = "", scopes: Iterable[str] = ()) -> Rule:
    """编译一条规则；正则写错了抛 ValueError（中文说明）。"""
    try:
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", FutureWarning)
            pattern = re.compile(go_regex_to_python(regex))
    except re.error as e:
        raise ValueError(f"正则写得不对：{e}") from e
    if pattern.match(""):
        raise ValueError("正则会匹配空字符串，请写得具体一点")
    return Rule(rid, name, source, pattern, tuple(k.casefold() for k in keywords if k), entropy, group,
                "replace" if action == "replace" else "hide", (label or "敏感词")[:12], frozenset(scopes))


def parse_toml_rules(text: str) -> list[dict]:
    """解析 gitleaks 格式的 [[rules]]：id / description / regex / keywords / entropy / secretGroup。"""
    try:
        data = tomllib.loads(text)
    except tomllib.TOMLDecodeError as e:
        raise ValueError(f"TOML 格式不对：{e}") from e
    rules = data.get("rules")
    if not isinstance(rules, list) or not rules:
        raise ValueError("没有找到 [[rules]]")
    out = []
    for r in rules:
        if not isinstance(r, dict) or not isinstance(r.get("regex"), str) or not r["regex"]:
            raise ValueError("每条规则都要有 regex")
        out.append({
            "id": str(r.get("id") or ""),
            "description": str(r.get("description") or r.get("id") or ""),
            "regex": r["regex"],
            "keywords": [str(k) for k in (r.get("keywords") or []) if isinstance(k, str)],
            "entropy": float(r["entropy"]) if isinstance(r.get("entropy"), (int, float)) else None,
            "group": int(r["secretGroup"]) if isinstance(r.get("secretGroup"), int) else None,
        })
    return out


_SYSTEM_FILE = Path(__file__).with_name("dlp_rules") / "gitleaks.toml"
_system_cache: tuple[list[Rule], dict, int] | None = None


def system_rules() -> tuple[list[Rule], dict]:
    """系统预置（gitleaks）：启动后第一次用时读文件、编译；编译不了的跳过（只记日志）。返回（规则，全局白名单）。"""
    global _system_cache
    if _system_cache is None:
        rules: list[Rule] = []
        allow: dict = {}
        skipped = 0
        try:
            data = tomllib.loads(_SYSTEM_FILE.read_text(encoding="utf-8"))
            allow = data.get("allowlist") or {}
            for r in data.get("rules") or []:
                if not isinstance(r.get("regex"), str) or not r["regex"]:
                    continue
                try:
                    rules.append(compile_rule(
                        "gitleaks:" + str(r.get("id")), str(r.get("id")), "system", r["regex"], r.get("keywords") or [],
                        float(r["entropy"]) if isinstance(r.get("entropy"), (int, float)) else None,
                        r.get("secretGroup") if isinstance(r.get("secretGroup"), int) else None, "hide", "密钥"))
                except ValueError:
                    skipped += 1
        except (OSError, tomllib.TOMLDecodeError) as e:
            log.warning("读不了系统预置检测规则：%s", e)
        if skipped:
            log.info("系统预置检测规则：%d 条可用，%d 条正则转换不了已跳过", len(rules), skipped)
        _system_cache = (rules, allow, skipped)
    return _system_cache[0], _system_cache[1]


def system_descriptions() -> dict[str, str]:
    """规则 id → 英文说明（后台列表显示用）。"""
    try:
        data = tomllib.loads(_SYSTEM_FILE.read_text(encoding="utf-8"))
    except (OSError, tomllib.TOMLDecodeError):
        return {}
    return {"gitleaks:" + str(r.get("id")): str(r.get("description") or "") for r in data.get("rules") or []}


# ---------- 字典 ----------


@dataclass(frozen=True)
class Term:
    value: str
    label: str
    context: tuple[str, ...] = ()
    scopes: frozenset[str] = frozenset()
    #: 空 = 企业字典；否则是某位员工自己加的保护词（share_service.person_key）
    owner: str = ""

    def applies(self, department: str, person: str) -> bool:
        if self.owner and self.owner != person:
            return False
        return not self.scopes or department in self.scopes


def needs_context(category: str, value: str) -> bool:
    """容易误伤的：5 个字母以内的单个英文词（REACT、AIR）、两个字的中文名、太短的数字。"""
    v = value.strip()
    if _CJK.fullmatch(v):
        return len(v) <= 2
    tokens = norm_tokens(v)
    if len(tokens) == 1 and tokens[0].isalpha() and len(tokens[0]) <= 5:
        return True
    return bool(digits_of(v) == v and len(v) < 6)


@dataclass
class Index:
    version: str = ""
    hide_rules: list[Rule] = field(default_factory=list)
    replace_rules: list[Rule] = field(default_factory=list)
    stopwords: tuple[str, ...] = ()
    allow_patterns: tuple[re.Pattern[str], ...] = ()
    latin: dict[tuple[str, ...], list[Term]] = field(default_factory=dict)
    joined: dict[str, list[Term]] = field(default_factory=dict)
    numeric: dict[str, list[Term]] = field(default_factory=dict)
    cjk: dict[str, list[Term]] = field(default_factory=dict)
    mixed: dict[str, list[Term]] = field(default_factory=dict)
    cjk_lens: tuple[int, ...] = ()
    max_words: int = 1
    terms: int = 0
    _cache: OrderedDict = field(default_factory=OrderedDict)

    # ----- 建立 -----

    def add_term(self, category: str, value: str, label: str = "", context: bool | None = None,
                 scopes: Iterable[str] = (), owner: str = "") -> None:
        value = value.strip()
        if not value:
            return
        lab = (label or CATEGORIES.get(category, "敏感词"))[:12]
        ctx = (_CONTEXT.get(category, _CONTEXT_DEFAULT) if (needs_context(category, value) if context is None else context) else ())
        term = Term(value, lab, tuple(ctx), frozenset(scopes), owner)
        self.terms += 1
        digits = digits_of(value)
        if digits and digits == re.sub(r"[\s+\-.]", "", value):
            # 全是数字（工号、手机、身份证、银行卡）：按数字比，手机号加上国家码的写法
            for d in phone_variants(digits) if category == "phone" else {digits}:
                self.numeric.setdefault(d, []).append(term)
            return
        if _CJK.fullmatch(value):
            self.cjk.setdefault(value, []).append(term)
            return
        if _CJK.search(value):
            # 中英混写（「秘密配方A17」「新款 VAPOR 17 黑白」）：整串一起认（不区分大小写），不拆开
            self.mixed.setdefault(value.casefold(), []).append(term)
            return
        tokens = tuple(norm_tokens(value))
        if not tokens:
            return
        self.latin.setdefault(tokens, []).append(term)
        self.max_words = max(self.max_words, len(tokens))
        if len(tokens) > 1:
            self.joined.setdefault("".join(tokens), []).append(term)

    def finish(self) -> "Index":
        self.cjk_lens = tuple(sorted({len(k) for k in self.cjk}, reverse=True))
        return self

    # ----- 查找 -----

    @staticmethod
    def _protected(text: str) -> list[tuple[int, int]]:
        return [m.span() for m in PLACEHOLDER_ANY.finditer(text)]

    @staticmethod
    def _overlaps(span: tuple[int, int], taken: list[tuple[int, int]]) -> bool:
        return any(span[0] < e and s < span[1] for s, e in taken)

    @staticmethod
    def _has_context(text: str, start: int, end: int, words: tuple[str, ...]) -> bool:
        if not words:
            return True
        around = (text[max(0, start - _WINDOW):start] + " " + text[end:end + _WINDOW]).casefold()
        return any(w in around for w in words)

    def _pick(self, text: str, s: int, e: int, terms: list[Term], department: str, person: str) -> Term | None:
        for t in terms:
            if t.applies(department, person) and self._has_context(text, s, e, t.context):
                return t
        return None

    def _cached(self, kind: str, text: str, department: str, person: str, compute) -> list[tuple[int, int, str]]:
        """办事任务每一步都把前面的历史重发一遍：同样的内容只算一次（按内容 + 部门 + 人记，最多 4000 段）。"""
        key = (kind, hash(text), len(text), department, person)
        hit = self._cache.get(key)
        if hit is not None:
            self._cache.move_to_end(key)
            return hit
        found = compute(text, department, person)
        self._cache[key] = found
        if len(self._cache) > 4000:
            self._cache.popitem(last=False)
        return found

    def hide_spans(self, text: str, department: str = "", person: str = "") -> list[tuple[int, int, str]]:
        """要隐藏的（密钥、企业「隐藏」规则）：返回（起，止，规则名）。按内容缓存。"""
        if not self.hide_rules or not text:
            return []
        return self._cached("hide", text, department, person, self._hide)

    def _hide(self, text: str, department: str, person: str) -> list[tuple[int, int, str]]:
        low = text.casefold()
        taken = self._protected(text)
        out: list[tuple[int, int, str]] = []
        for rule in self.hide_rules:
            if rule.scopes and department not in rule.scopes:
                continue
            if rule.keywords and not any(k in low for k in rule.keywords):
                continue
            for m in rule.pattern.finditer(text):
                g = rule.group if rule.group is not None else (1 if m.re.groups >= 1 and m.group(1) else 0)
                try:
                    s, e = m.span(g)
                except IndexError:
                    s, e = m.span()
                if s < 0 or e <= s:
                    continue
                secret = text[s:e]
                if rule.entropy is not None and shannon(secret) < rule.entropy:
                    continue
                if rule.source == "system" and (any(w in secret.casefold() for w in self.stopwords)
                                                or any(p.search(secret) for p in self.allow_patterns)):
                    continue
                if self._overlaps((s, e), taken):
                    continue
                taken.append((s, e))
                out.append((s, e, rule.name))
        return sorted(out)

    def replace_spans(self, text: str, department: str = "", person: str = "") -> list[tuple[int, int, str]]:
        """要换成代号的（字典、企业「换成代号」规则）：返回（起，止，代号名），互不重叠、长的优先。按内容缓存。"""
        if not text or (self.terms == 0 and not self.replace_rules):
            return []
        return self._cached("replace", text, department, person, self._find)

    def _find(self, text: str, department: str, person: str) -> list[tuple[int, int, str]]:
        cands: list[tuple[int, int, str]] = []
        # 企业规则（合约号格式这类）
        for rule in self.replace_rules:
            if rule.scopes and department not in rule.scopes:
                continue
            low = None
            if rule.keywords:
                low = low or text.casefold()
                if not any(k in low for k in rule.keywords):
                    continue
            for m in rule.pattern.finditer(text):
                g = rule.group if rule.group is not None else (1 if m.re.groups >= 1 and m.group(1) else 0)
                s, e = m.span(g)
                if e > s:
                    cands.append((s, e, rule.label))
        # 英文 / 越南文 / 字母数字混合（款名、合约号、越南人名）
        if self.latin or self.joined:
            toks = [(m.start(), m.end(), m.group(0).casefold()) for m in _LATIN.finditer(text)]
            i = 0
            while i < len(toks):
                matched = False
                for w in range(min(self.max_words, len(toks) - i), 0, -1):
                    s, e = toks[i][0], toks[i + w - 1][1]
                    # 词之间只能隔空格、横线、下划线、点（VAPOR 17、Vapor_17、HyperVenom-Elite-Low）
                    if w > 1 and any(_GAP_BAD.search(text[toks[k][1]:toks[k + 1][0]]) for k in range(i, i + w - 1)):
                        continue
                    key = tuple(t[2] for t in toks[i:i + w])
                    terms = self.latin.get(key) or (self.joined.get(key[0]) if w == 1 else None)
                    if terms:
                        term = self._pick(text, s, e, terms, department, person)
                        if term:
                            cands.append((s, e, term.label))
                            i += w
                            matched = True
                            break
                if not matched:
                    i += 1
        # 数字（工号、手机、身份证、银行卡）：数字串里有空格、横线也能认；连着几个号码时逐段试
        if self.numeric:
            for m in _DIGITS.finditer(text):
                parts = [(p.start() + m.start(), p.end() + m.start()) for p in re.finditer(r"\d+", m.group(0))]
                i = 0
                while i < len(parts):
                    for j in range(len(parts), i, -1):
                        s, e = parts[i][0], parts[j - 1][1]
                        terms = self.numeric.get(digits_of(text[s:e]))
                        if terms:
                            term = self._pick(text, s, e, terms, department, person)
                            if term:
                                # 前面的 + 号（+84）一起换掉
                                cands.append((s - 1 if s > 0 and text[s - 1] == "+" else s, e, term.label))
                                i = j
                                break
                    else:
                        i += 1
        # 中英混写的条目：整串查（这类条目一般不多）
        if self.mixed:
            low = text.casefold()
            for value, terms in self.mixed.items():
                start = low.find(value)
                while start >= 0:
                    term = self._pick(text, start, start + len(value), terms, department, person)
                    if term:
                        cands.append((start, start + len(value), term.label))
                    start = low.find(value, start + len(value))
        # 中文（姓名、中文款名、客户名）
        if self.cjk:
            for run in _CJK.finditer(text):
                seg, base = run.group(0), run.start()
                j = 0
                while j < len(seg):
                    for length in self.cjk_lens:
                        terms = self.cjk.get(seg[j:j + length])
                        if terms:
                            term = self._pick(text, base + j, base + j + length, terms, department, person)
                            if term:
                                cands.append((base + j, base + j + length, term.label))
                                j += length
                                break
                    else:
                        j += 1
        # 去重叠：先按起点，同起点长的优先；已经是代号的地方不碰
        taken = self._protected(text)
        out: list[tuple[int, int, str]] = []
        for s, e, label in sorted(cands, key=lambda c: (c[0], -(c[1] - c[0]))):
            if self._overlaps((s, e), taken):
                continue
            taken.append((s, e))
            out.append((s, e, label))
        return sorted(out)


def build(version: str, system_off: set[str], enterprise_rules: list[dict], terms: list[dict]) -> Index:
    """从数据库的行建一个索引（只在字典或规则变了时建一次）。"""
    rules, allow = system_rules()
    idx = Index(version=version)
    idx.hide_rules = [r for r in rules if r.id not in system_off]
    idx.stopwords = tuple(str(w).casefold() for w in (allow.get("stopwords") or []) if isinstance(w, str))
    pats = []
    for p in allow.get("regexes") or []:
        try:
            pats.append(re.compile(go_regex_to_python(p)))
        except re.error:
            pass
    idx.allow_patterns = tuple(pats)
    for r in enterprise_rules:
        try:
            rule = compile_rule(r["id"], r["name"], "enterprise", r["regex"], r.get("keywords") or [], r.get("entropy"),
                                r.get("group"), r.get("action") or "hide", r.get("label") or "", r.get("scopes") or ())
        except ValueError:
            continue
        (idx.replace_rules if rule.action == "replace" else idx.hide_rules).append(rule)
    for t in terms:
        idx.add_term(t["category"], t["value"], t.get("label") or "", t.get("context"), t.get("scopes") or (), t.get("owner") or "")
    return idx.finish()
