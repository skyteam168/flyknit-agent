"""
业务数据库连接器的 SQL 检查（docs/data-sources.md）：只放行「一条只读的 SELECT」，并且只能查 IT 列出来的表 / 视图。

这是服务端的第一道闸；第二道是只读事务（PostgreSQL / MySQL），第三道是 IT 给的只读数据库账号。
检查宁严勿宽：认不准的写法一律拒绝，把原因告诉模型让它换个写法。

做法：自己切词（字符串、带引号的名字、注释都单独认出来），再按词判断——
- 只能是一条语句（最后可以有一个分号），开头是 SELECT 或 WITH；
- 不能出现写数据、改结构、执行动态 SQL、加锁、读写文件、延时这类关键字和函数（字符串里的不算）；
- FROM / JOIN 后面的每个表名都要在允许名单里（WITH 里自己起的名字除外）；FROM 后面不能直接调用函数。
"""

from __future__ import annotations

import re
from dataclasses import dataclass

MAX_SQL_CHARS = 20_000

#: 出现就拒绝的词（不分大小写；在字符串、带引号的名字里的不算）
BANNED_WORDS = {
    # 写数据 / 改结构 / 权限（PostgreSQL 的 WITH 里能写 INSERT / UPDATE / DELETE）
    "insert", "update", "delete", "merge", "upsert", "truncate", "drop", "alter", "create", "grant", "revoke",
    # 执行动态 SQL、存储过程
    "exec", "execute", "call",
    # SELECT … INTO 新表 / 文件，读写服务器上的文件
    "into", "outfile", "dumpfile", "load_file", "copy",
    "openrowset", "openquery", "opendatasource", "openxml",
    # 延时、加锁，拖垮数据库
    "waitfor", "sleep", "benchmark", "get_lock", "release_lock", "release_all_locks",
    # PostgreSQL 里能把字符串当 SQL 执行、改序列、改配置的函数
    "query_to_xml", "query_to_xml_and_xmlschema", "query_to_xmlschema", "cursor_to_xml", "cursor_to_xmlschema",
    "table_to_xml", "database_to_xml", "schema_to_xml", "nextval", "setval", "set_config",
}

#: 以这些开头的名字一律拒绝：PostgreSQL 的系统函数（读文件、杀连接）、大对象、跨库；SQL Server 的扩展 / 系统存储过程
BANNED_PREFIXES = ("pg_", "lo_", "dblink", "xp_", "sp_", "fn_", "sys.", "mysql.", "performance_schema.", "information_schema.")

#: 子句关键字：FROM 列表到这里结束
CLAUSE_END = {
    "where", "group", "having", "order", "limit", "offset", "fetch", "union", "except", "intersect",
    "window", "for", "qualify", "option", "returning",
}

JOIN_WORDS = {"join"}
#: 出现在「(」前面时，这个括号是子查询或表达式，不是函数调用
NOT_FUNCTION = {
    "in", "exists", "as", "from", "join", "any", "all", "some", "lateral", "apply", "on", "and", "or", "not",
    "where", "select", "union", "except", "intersect", "with", "having", "by", "then", "else", "when",
    "case", "between", "like", "is", "distinct", "recursive", "using", "values", "over", "filter", "within",
}


class QueryRejected(ValueError):
    """查询不让执行。消息给模型看（中文，说清楚怎么改）。"""


@dataclass
class Token:
    kind: str  # word / ident（带引号的名字）/ string / number / punct
    value: str  # word 是小写；ident 是去掉引号后的原文

    @property
    def name(self) -> str:
        return self.value


_WORD = re.compile(r"[A-Za-z_\u0080-￿][A-Za-z0-9_$#@\u0080-￿]*")
_NUMBER = re.compile(r"[0-9]+(?:\.[0-9]*)?(?:[eE][+-]?[0-9]+)?|\.[0-9]+")


def tokenize(sql: str, dialect: str) -> list[Token]:
    """切词。注释当空白；dollar 引号（$$…$$）、MySQL 的 /*! 可执行注释直接拒绝。"""
    tokens: list[Token] = []
    i, n = 0, len(sql)
    while i < n:
        c = sql[i]
        if c.isspace():
            i += 1
            continue
        if sql.startswith("--", i) or (dialect == "mysql" and c == "#"):
            j = sql.find("\n", i)
            i = n if j < 0 else j + 1
            continue
        if sql.startswith("/*", i):
            if dialect == "mysql" and sql.startswith("/*!", i) or sql.startswith("/*+", i):
                raise QueryRejected("不支持 /*! */、/*+ */ 这类特殊注释，请去掉")
            j = sql.find("*/", i + 2)
            if j < 0:
                raise QueryRejected("注释没有结束（少了 */）")
            i = j + 2
            continue
        if c == "'" or (c in "nNeE" and i + 1 < n and sql[i + 1] == "'" and _not_word_before(sql, i)):
            start = i + (1 if c != "'" else 0)
            backslash = dialect == "mysql" or c in "eE"
            value, i = _quoted(sql, start, "'", backslash)
            tokens.append(Token("string", value))
            continue
        if c == '"':
            value, i = _quoted(sql, i, '"', dialect == "mysql")
            # MySQL 里双引号默认是字符串；别的数据库是名字
            tokens.append(Token("string" if dialect == "mysql" else "ident", value))
            continue
        if c == "`" and dialect == "mysql":
            value, i = _quoted(sql, i, "`", False)
            tokens.append(Token("ident", value))
            continue
        if c == "[" and dialect == "sqlserver":
            j = sql.find("]", i + 1)
            if j < 0:
                raise QueryRejected("[ 没有对应的 ]")
            tokens.append(Token("ident", sql[i + 1:j]))
            i = j + 1
            continue
        if c == "$":
            raise QueryRejected("不支持 $ 开头的写法（参数、$$ 引号）。查询里直接写值")
        m = _NUMBER.match(sql, i)
        if m and (c.isdigit() or c == "."):
            if c == "." and not m.group(0)[1:2].isdigit():
                tokens.append(Token("punct", "."))
                i += 1
                continue
            tokens.append(Token("number", m.group(0)))
            i = m.end()
            continue
        m = _WORD.match(sql, i)
        if m:
            tokens.append(Token("word", m.group(0).lower()))
            i = m.end()
            continue
        if (c == "@" and dialect != "postgres") or (c == "?" and dialect != "postgres") or sql.startswith(":=", i):
            raise QueryRejected("不支持变量、参数占位符和赋值（@、?、:=）。查询里直接写值")
        if c == "\\":
            raise QueryRejected("不支持 \\ 开头的命令")
        tokens.append(Token("punct", c))
        i += 1
    return tokens


def _not_word_before(sql: str, i: int) -> bool:
    return i == 0 or not (sql[i - 1].isalnum() or sql[i - 1] == "_")


def _quoted(sql: str, i: int, quote: str, backslash: bool) -> tuple[str, int]:
    """从 sql[i]（开头的引号）读到结束引号；两个引号连写算一个。"""
    out = []
    j = i + 1
    n = len(sql)
    while j < n:
        ch = sql[j]
        if backslash and ch == "\\" and j + 1 < n:
            out.append(sql[j + 1])
            j += 2
            continue
        if ch == quote:
            if j + 1 < n and sql[j + 1] == quote:
                out.append(quote)
                j += 2
                continue
            return "".join(out), j + 1
        out.append(ch)
        j += 1
    raise QueryRejected(f"引号 {quote} 没有结束")


def _norm(name: str) -> str:
    return name.strip().lower()


@dataclass
class Allowlist:
    """IT 允许查的对象：「视图名」「schema.视图名」「schema.*」。不写 schema 的按默认 schema 认。"""

    entries: list[str]
    default_schema: str = ""

    def allows(self, parts: list[str]) -> bool:
        parts = [_norm(p) for p in parts]
        if len(parts) > 2 or not parts or not all(parts):
            return False
        items = {_norm(e) for e in self.entries if e.strip()}
        default = _norm(self.default_schema)
        if len(parts) == 2:
            schema, table = parts
            return f"{schema}.{table}" in items or f"{schema}.*" in items or (schema == default and table in items)
        table = parts[0]
        return table in items or (default != "" and (f"{default}.{table}" in items or f"{default}.*" in items))


def check(sql: str, allow: Allowlist, dialect: str) -> str:
    """检查通过返回去掉结尾分号的 SQL；不通过抛 QueryRejected。dialect：postgres / mysql / sqlserver。"""
    sql = (sql or "").strip()
    if not sql:
        raise QueryRejected("SQL 是空的")
    if len(sql) > MAX_SQL_CHARS:
        raise QueryRejected(f"SQL 太长（超过 {MAX_SQL_CHARS} 个字符）")
    tokens = tokenize(sql, dialect)
    # 只能有一条语句：分号只能在最后
    while tokens and tokens[-1].kind == "punct" and tokens[-1].value == ";":
        tokens.pop()
    if any(t.kind == "punct" and t.value == ";" for t in tokens):
        raise QueryRejected("一次只能执行一条查询（中间不能有分号）")
    if not tokens:
        raise QueryRejected("SQL 是空的")
    first = next((t for t in tokens if not (t.kind == "punct" and t.value == "(")), None)
    if first is None or first.kind != "word" or first.value not in ("select", "with"):
        raise QueryRejected("只能执行查询：以 SELECT 或 WITH 开头")

    for t in tokens:
        if t.kind != "word":
            continue
        if t.value in BANNED_WORDS:
            raise QueryRejected(f"不允许使用 {t.value.upper()}：这个连接器只能查数据，不能改数据、执行过程或读写文件")
        if t.value.startswith(BANNED_PREFIXES):
            raise QueryRejected(f"不允许使用 {t.value}（系统函数 / 系统过程）")
    for t in tokens:
        if t.kind == "ident" and _norm(t.value).startswith(BANNED_PREFIXES):
            raise QueryRejected(f"不允许使用 {t.value}（系统函数 / 系统过程）")
    # FOR UPDATE / FOR SHARE 会加锁（UPDATE 已经在上面拒了，SHARE / KEY 在这里）
    for a, b in zip(tokens, tokens[1:]):
        if a.kind == "word" and a.value == "for" and b.kind == "word" and b.value in ("share", "no", "key", "xml", "json", "browse", "system_time"):
            if b.value in ("share", "no", "key"):
                raise QueryRejected("不允许 FOR SHARE 之类的加锁查询")

    # 带 schema 的函数调用（dbo.fn_x()、public.f()）多半是自定义函数，能读名单外的表：不让调
    for a, b, c, d in zip(tokens, tokens[1:], tokens[2:], tokens[3:]):
        if a.kind in ("word", "ident") and b.value == "." and c.kind in ("word", "ident") and d.kind == "punct" and d.value == "(":
            raise QueryRejected(f"不允许调用 {a.value}.{c.value}(…)：只能用数据库自带的函数")

    ctes = _cte_names(tokens)
    for parts, at in _table_refs(tokens):
        if len(parts) == 1 and _norm(parts[0]) in ctes and at > ctes[_norm(parts[0])]:
            continue
        if len(parts) == 1 and _norm(parts[0]) == "dual" and dialect == "mysql":
            continue
        if not allow.allows(parts):
            name = ".".join(parts)
            raise QueryRejected(f"不能查「{name}」：不在 IT 允许的表 / 视图里。先用 list_tables 看能查哪些")
    return sql.rstrip().rstrip(";").rstrip()


def _cte_names(tokens: list[Token]) -> dict[str, int]:
    """
    WITH a AS (…), b(x, y) AS (…)：自己起的名字 → 从第几个词起这个名字指的是它。
    不带 RECURSIVE 时，名字只在它自己的定义结束之后才有效（定义里、前面的定义里同名的指的是真表）；
    带 RECURSIVE 时整条语句里都指它。WITH 只能在语句开头（嵌在子查询里的 WITH 作用范围不好判断，直接拒绝）。
    """
    names: dict[str, int] = {}
    if not tokens or tokens[0].value != "with":
        if any(t.kind == "word" and t.value == "with" for t in tokens):
            raise QueryRejected("WITH 只能写在查询最前面（不要嵌在子查询里）")
        return names
    if any(t.kind == "word" and t.value == "with" for t in tokens[1:]):
        raise QueryRejected("WITH 只能写一次，写在查询最前面")
    recursive = len(tokens) > 1 and tokens[1].value == "recursive"
    i = 2 if recursive else 1
    n = len(tokens)
    while i < n:
        if tokens[i].kind not in ("word", "ident"):
            raise QueryRejected("WITH 后面要写 名字 AS (查询)")
        name = _norm(tokens[i].value)
        j = i + 1
        if j < n and tokens[j].value == "(":  # 列名表
            j = _close(tokens, j) + 1
        if j + 1 >= n or tokens[j].value != "as":
            raise QueryRejected("WITH 后面要写 名字 AS (查询)")
        j += 1
        if j < n and tokens[j].kind == "word" and tokens[j].value in ("materialized", "not"):
            j += 2 if tokens[j].value == "not" else 1
        if j >= n or tokens[j].value != "(":
            raise QueryRejected("WITH 后面要写 名字 AS (查询)")
        end = _close(tokens, j)
        names[name] = 0 if recursive else end
        i = end + 1
        if i < n and tokens[i].value == ",":
            i += 1
            continue
        break
    return names


def _close(tokens: list[Token], i: int) -> int:
    """tokens[i] 是「(」，返回对应「)」的位置。"""
    depth = 0
    for j in range(i, len(tokens)):
        if tokens[j].value == "(" and tokens[j].kind == "punct":
            depth += 1
        elif tokens[j].value == ")" and tokens[j].kind == "punct":
            depth -= 1
            if depth == 0:
                return j
    raise QueryRejected("括号没有配对")


def _table_refs(tokens: list[Token]) -> list[tuple[list[str], int]]:
    """FROM / JOIN / APPLY 后面的每个对象名（可能带 schema），以及它在第几个词。"""
    refs: list[tuple[list[str], int]] = []
    # 每层括号是不是函数调用（EXTRACT(YEAR FROM d)、SUBSTRING(x FROM 2) 里的 FROM 不是表）
    function_paren: list[bool] = []
    in_from: dict[int, bool] = {}
    expect_item = False
    i = 0
    n = len(tokens)
    while i < n:
        t = tokens[i]
        depth = len(function_paren)
        if t.kind == "punct" and t.value == "(":
            prev = tokens[i - 1] if i > 0 else None
            is_func = prev is not None and prev.kind in ("word", "ident") and prev.value not in NOT_FUNCTION
            function_paren.append(is_func)
            expect_item = False  # FROM (子查询)：里面的 FROM 会再查
            i += 1
            continue
        if t.kind == "punct" and t.value == ")":
            in_from.pop(depth, None)
            if function_paren:
                function_paren.pop()
            i += 1
            continue
        inside_function = bool(function_paren) and function_paren[-1]
        if t.kind == "word" and t.value in ("from", "join", "apply") and not inside_function:
            in_from[depth] = True
            expect_item = True
            i += 1
            continue
        if expect_item:
            expect_item = False
            if t.kind == "word" and t.value in ("lateral", "only"):
                expect_item = True
                i += 1
                continue
            if t.kind in ("word", "ident"):
                parts, j = _qualified(tokens, i)
                if j < n and tokens[j].kind == "punct" and tokens[j].value == "(":
                    raise QueryRejected(f"FROM 后面不能调用函数（{'.'.join(parts)}(…)）。只能查表 / 视图")
                refs.append((parts, i))
                i = j
                continue
            raise QueryRejected("FROM / JOIN 后面要跟表名或子查询")
        if in_from.get(depth):
            if t.kind == "punct" and t.value == ",":
                expect_item = True
            elif t.kind == "word" and t.value in CLAUSE_END:
                in_from.pop(depth, None)
        i += 1
    return refs


def _qualified(tokens: list[Token], i: int) -> tuple[list[str], int]:
    """a.b.c → [a, b, c]。"""
    parts = [tokens[i].value]
    j = i + 1
    while j + 1 < len(tokens) and tokens[j].kind == "punct" and tokens[j].value == "." and tokens[j + 1].kind in ("word", "ident"):
        parts.append(tokens[j + 1].value)
        j += 2
    return parts, j
