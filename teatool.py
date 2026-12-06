#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""teatool —— 通用 Minecraft 模组 jar 汉化工具

流程：
  1. 打开 jar，扫描 assets/*/lang/*.json 语言文件（含 META-INF/jarjar 嵌套 jar）
  2. 跳过已有中文的条目，其余调用所选服务翻译
  3. 生成 zh-cn.json，并覆盖 en-us.json 的内容
  4. 重新打包输出 xxx-zhcn.jar（原 jar 不动）

仅使用 Python 标准库。API Key 由使用者在界面中自行填写。

命令行模式（供 Java 界面调用）：
  python teatool.py --cli
  stdin 每行 key=URL编码后的值，entry=... 可重复；stdout 为制表符协议行。
"""

import copy
import hashlib
import hmac
import io
import json
import os
import queue
import random
import re
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile
import zlib
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

APP_DIR = Path(__file__).resolve().parent
CONFIG_PATH = APP_DIR / "teatool_config.json"
VMCT_API = "https://dict.vmct.top/api/dict/search"
VMCT_MAX_QUERY = 50          # 超过该长度的文本不再查询词典
VMCT_SEARCH_CHARS = 280      # 词典查询只使用首段文字，避免超长请求
VMCT_WORKERS = 4             # 词典并发查询数
VMCT_RETRY = 2
CALL_WORKERS = 4             # 免费 / 官方接口并发数
MAX_FAIL_RATE = 0.5          # 单批失败率超过该值判定为服务不可用

USER_AGENT = "teatool/2.2"

PROVIDERS = {
    "DeepSeek": {
        "base": "https://api.deepseek.com",
        "models": ["deepseek-chat", "deepseek-reasoner"],
        "env": "DEEPSEEK_API_KEY",
    },
    "通义千问": {
        "base": "https://dashscope.aliyuncs.com/compatible-mode/v1",
        "models": ["qwen-plus", "qwen-max", "qwen-turbo", "qwen-long"],
        "env": "DASHSCOPE_API_KEY",
    },
    "Kimi": {
        "base": "https://api.moonshot.cn/v1",
        "models": ["kimi-k2-turbo-preview", "kimi-k2-0905-preview",
                   "moonshot-v1-128k", "moonshot-v1-32k", "moonshot-v1-8k"],
        "env": "MOONSHOT_API_KEY",
    },
    "腾讯元宝": {
        "base": "https://tokenhub.tencentmaas.com/v1",
        "models": ["hy4-flash", "hy4", "hy3"],
        "env": "HUNYUAN_API_KEY",
    },
    "免费接口": {
        "base": "",
        "models": ["自动（全部引擎）", "MyMemory", "Google", "Lingva",
                   "SimplyTranslate", "自定义接口"],
        "env": "",
        "free": True,
    },
    "百度翻译": {
        "base": "",
        "models": ["通用文本翻译"],
        "env": "BAIDU_TRANSLATE_KEY",
        "custom_api": "baidu",
        "key_hint": "Key 格式：APPID:密钥（百度翻译开放平台免费额度）",
    },
    "有道翻译": {
        "base": "",
        "models": ["general"],
        "env": "YOUDAO_KEY",
        "custom_api": "youdao",
        "key_hint": "Key 格式：应用ID:应用密钥（有道智云免费额度）",
    },
    "腾讯云翻译": {
        "base": "",
        "models": ["TextTranslate"],
        "env": "TENCENT_TMT_KEY",
        "custom_api": "tencent",
        "key_hint": "Key 格式：SecretId:SecretKey（腾讯云机器翻译免费额度）",
    },
}

# 配色（Python 界面）
BG = "#eef1f8"
CARD = "#ffffff"
BORDER = "#dbe1ee"
TEXT = "#1f2937"
MUTED = "#6b7280"
ACCENT = "#3b6cf6"
ACCENT_DARK = "#2f57cc"
HEADER = "#16213a"
LOG_BG = "#0f172a"
OK_COLOR = "#16a34a"
WARN_COLOR = "#b45309"

MAX_PREVIEW_ROWS = 20000

SYSTEM_PROMPT = (
    "你是专业的 Minecraft 模组简体中文本地化译者。"
    "用户会提供一个 JSON：{\"items\": {\"1\": {\"k\": \"键名\", \"t\": \"英文文本\"}}}，"
    "k 是语言文件的键名（仅用于理解上下文，不要翻译或输出），t 是待翻译文本。\n"
    "请只输出 JSON：{\"translations\": {\"1\": \"译文\", ...}}，编号与输入一一对应，一条都不能少。\n"
    "规则：\n"
    "1. 严格原样保留所有占位符与格式码：%s、%d、%1$s、%(name)s、{0}、§a、§l 等，"
    "不得新增、删除或改动；换行符数量也要保持一致。\n"
    "2. 使用简洁、自然的游戏界面用语，术语前后一致；有术语表时优先采用术语表译法。\n"
    "3. 不要输出 markdown 代码块、不要解释。\n"
    "4. 无需翻译的文本（纯符号、专有名词、代码片段）原样返回。"
)

TOKEN_RE = re.compile(
    r"%(?:\d+\$)?[-0-9.]*[A-Za-z%]"                       # %s %d %1$s %02d %%
    r"|%\([A-Za-z_][A-Za-z0-9_]*\)[-0-9.]*[A-Za-z]"       # %(name)s
    r"|\{\d+\}"                                           # {0}
    r"|§[0-9A-Fa-fK-ORk-or]"                              # § 颜色/格式码
)
# {name} 只识别非 JSON 字面量（避免把 {"text": ...} 这类示例误判为占位符）
BRACE_TOKEN_RE = re.compile(r"\{(?!\"|[^{}\s]*\"\s*:)[^{}\s]{1,20}\}")

CJK_RE = re.compile(r"[\u3400-\u9fff]")
LETTER_RE = re.compile(r"[A-Za-z]")
ENGLISH_BASES = ("en_us.json", "en-us.json", "en_gb.json", "en-gb.json")


class Canceled(Exception):
    pass


# ---------------------------------------------------------------- 文本工具

def sha1(text):
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


def needs_translation(text):
    if not text or not text.strip():
        return False
    if CJK_RE.search(text):
        return False
    return bool(LETTER_RE.search(text))


def protected_tokens(text):
    """原文中的占位符 / 格式码，按多重集比较。"""
    tokens = TOKEN_RE.findall(text) + BRACE_TOKEN_RE.findall(text)
    return Counter(tokens)


def placeholder_stats(text):
    return protected_tokens(text), text.count("\n")


def protected_ok(src, dst):
    """译文非空、包含中文，且占位符与换行数量与原文一致。"""
    if not dst or not dst.strip():
        return False
    if not CJK_RE.search(dst):
        return False
    return placeholder_stats(src) == placeholder_stats(dst)


def iter_strings(obj, path=()):
    if isinstance(obj, dict):
        for k, v in obj.items():
            yield from iter_strings(v, path + (k,))
    elif isinstance(obj, list):
        for i, v in enumerate(obj):
            yield from iter_strings(v, path + (i,))
    elif isinstance(obj, str):
        yield path, obj


def set_path(obj, path, value):
    for key in path[:-1]:
        obj = obj[key]
    obj[path[-1]] = value


def get_path(obj, path):
    for key in path:
        if isinstance(obj, dict) and key in obj:
            obj = obj[key]
        elif isinstance(obj, list) and isinstance(key, int) and 0 <= key < len(obj):
            obj = obj[key]
        else:
            return None
    return obj


def _all_paths(obj, path=()):
    """遍历所有键路径（含非字符串值），不产生中间列表。"""
    yield tuple(path)
    if isinstance(obj, dict):
        items = list(obj.items())
        for k, v in items:
            for sub in _all_paths(v, path + (k,)):
                yield sub
    elif isinstance(obj, list):
        for i in range(len(obj)):
            for sub in _all_paths(obj[i], path + (i,)):
                yield sub


def fill_missing(target, source, keys=None):
    """把 source 中有而 target 缺失的键补进 target（递归），返回补入条数。

    keys 为可选的顶层键过滤集：只把 keys 中的新条目补入，已存在的键仍会递归补齐。
    """
    added = 0
    if isinstance(target, dict) and isinstance(source, dict):
        for key, value in source.items():
            if key not in target:
                if keys is not None and not (isinstance(key, str) and key in keys):
                    continue
                target[key] = value
                added += 1
            else:
                added += fill_missing(target[key], value, keys)
    return added


def _count_cjk(obj):
    return sum(1 for _, text in iter_strings(obj) if CJK_RE.search(text))


def merge_translation(original, translated):
    """合并译文与原文：以原文的键顺序为准，值取译文中有中文的条目。

    这样既不会丢失原文里的非字符串值（数字、布尔、列表），也不会
    把未翻译的键连同官方 zh_cn 一起丢掉。
    """
    if not _is_plain_dict(original):
        return copy.deepcopy(translated)
    if not _is_plain_dict(translated):
        return copy.deepcopy(original)
    result = {}
    original_items = list(original.items())
    for key, src in original_items:
        here = (key,)
        if _is_plain_dict(src):
            result[key] = merge_translation(src, translated.get(key))
            continue
        if isinstance(src, list) and _is_list_of_dicts(src):
            picked = translated.get(key)
            items = []
            for index in range(len(src)):
                if isinstance(picked, list) and index < len(picked):
                    items.append(merge_translation(src[index], picked[index]))
                else:
                    items.append(copy.deepcopy(src[index]))
            result[key] = items
            continue
        value = translated.get(key)
        if _is_chinese(value):
            result[key] = value
        else:
            result[key] = copy.deepcopy(src)
    return result


def merge_by_source(source, translated):
    """以原文的键顺序为准，生成译文与原文合并后的对象（值取译文中的中文）。"""
    if not _is_plain_dict(source):
        return copy.deepcopy(translated)
    values = {}
    _gather_chinese(translated, values, ())
    result = {}
    _build_merged(result, source, values, ())
    return result


def _overlay(target, full, base):
    """按 full 的顺序生成 target；base 中已有的键使用 base 的值（保持嵌套结构）。"""
    base_items = base if _is_plain_dict(base) else {}
    for key, value in list(full.items()):
        if key in base_items:
            official = base_items[key]
            if _is_plain_dict(value) and _is_plain_dict(official):
                child = {}
                _overlay(child, value, official)
                target[key] = child
            else:
                target[key] = copy.deepcopy(official)
        else:
            target[key] = copy.deepcopy(value)
    return target


def _is_list_of_dicts(value):
    if not value:
        return False
    for item in value:
        if not _is_plain_dict(item):
            return False
    return True


def _gather_chinese(obj, out, path):
    """把 obj 中所有中文译文按路径收集到 out（后写入的覆盖先写入的）。"""
    if _is_plain_dict(obj):
        for key, value in list(obj.items()):
            _gather_chinese(value, out, path + (key,))
    elif isinstance(obj, list):
        for index in range(len(obj)):
            _gather_chinese(obj[index], out, path + (index,))
    elif _is_chinese(obj) and len(path) > 0:
        out[path] = obj


def _build_merged(target, base, values, path):
    """按 base 的键顺序构建 target；译文里多出来的中文键追加到末尾。"""
    base_keys = set(base.keys()) if _is_plain_dict(base) else set()
    for key, value in list(base.items()):
        here = path + (key,)
        if _is_plain_dict(value):
            child = {}
            _build_merged(child, value, values, here)
            target[key] = child
            continue
        if isinstance(value, list) and _is_list_of_dicts(value):
            items = []
            for index in range(len(value)):
                child = {}
                _build_merged(child, value[index], values, here + (index,))
                items.append(child)
            target[key] = items
            continue
        if here in values:
            target[key] = values[here]
        else:
            target[key] = copy.deepcopy(value)
    for key in list(values.keys()):
        if len(key) != len(path) + 1:
            continue
        if key[:len(path)] != path:
            continue
        rel = key[-1]
        if rel in base_keys:
            continue
        target[rel] = values[key]
    return target


def _lookup(obj, path):
    for key in path:
        if isinstance(obj, dict):
            if key not in obj:
                return None
            obj = obj[key]
        elif isinstance(obj, list):
            if not isinstance(key, int):
                return None
            if key < 0 or key >= len(obj):
                return None
            obj = obj[key]
        else:
            return None
    return obj


def _assign(obj, path, value):
    for key in path[:-1]:
        obj = obj[key]
    obj[path[-1]] = value


def _is_chinese(value):
    if not isinstance(value, str):
        return False
    return CJK_RE.search(value) is not None


def _is_plain_dict(value):
    return isinstance(value, dict)


def posix_base(name):
    return name.rsplit("/", 1)[-1]


def is_lang_entry(name):
    return (name.startswith("assets/") and "/lang/" in name
            and name.lower().endswith(".json")
            and not posix_base(name).lower().startswith("zh"))


def is_english_entry(name):
    return posix_base(name).lower() in ENGLISH_BASES


def nested_lang_entries(zf, prefix="", depth=0, max_depth=3):
    """扫描 META-INF/jarjar 等嵌套 jar 内的语言文件，返回 outer.jar!/inner 形式路径。"""
    found = []
    for name in zf.namelist():
        if not name.lower().endswith(".jar"):
            continue
        try:
            with zipfile.ZipFile(io.BytesIO(zf.read(name))) as inner:
                for item in inner.namelist():
                    if is_lang_entry(item):
                        found.append(prefix + name + "!/" + item)
                if depth + 1 < max_depth:
                    found.extend(nested_lang_entries(inner, prefix + name + "!/", depth + 1, max_depth))
        except Exception:
            continue
    return found


def scan_lang_entries(jar):
    with zipfile.ZipFile(jar) as zf:
        candidates = [n for n in zf.namelist() if is_lang_entry(n)]
        nested = nested_lang_entries(zf)
    candidates.extend(nested)
    # 去重并保持顺序
    seen = set()
    out = []
    for name in candidates:
        if name not in seen:
            seen.add(name)
            out.append(name)
    return out, nested


def read_entry(zf, entry):
    """读取语言文件内容，支持 jar!/inner 形式（可多层嵌套）。"""
    if "!/" in entry:
        outer, rest = entry.split("!/", 1)
        with zipfile.ZipFile(io.BytesIO(zf.read(outer))) as inner:
            return read_entry(inner, rest)
    return zf.read(entry)


def _decompress_raw(info, data):
    """按原始 zip 数据解压条目内容（独立于 zipfile 的状态）。"""
    method = info.compress_type
    if method == zipfile.ZIP_STORED:
        return data
    if method == zipfile.ZIP_DEFLATED:
        return zlib.decompress(data, -15)
    if method == zipfile.ZIP_BZIP2:
        import bz2
        return bz2.decompress(data)
    if method == zipfile.ZIP_LZMA:
        import lzma
        return lzma.LZMADecompressor().decompress(data)
    raise ValueError("不支持的压缩方式：%s" % method)


class JarSource(object):
    """以只读方式持有 jar 的所有条目（含嵌套 jar 的虚拟路径）及其 ZipInfo。

    直接解析 zip 结构并按需解压，读取/重写过程中不反复开关原始 zip。
    这样既避免部分 Python 版本在同一调用内多次打开同一路径时的读取异常，
    也避免 zipfile 内部状态在多次读写之间被复用而互相干扰。
    """

    def __init__(self, path):
        with open(path, "rb") as fh:
            self._init(fh.read())

    @classmethod
    def from_bytes(cls, data):
        obj = cls.__new__(cls)
        obj._init(data)
        return obj

    def _init(self, data):
        with zipfile.ZipFile(io.BytesIO(data)) as zf:
            self.comment = zf.comment
            infos = zf.infolist()
            length = len(data)
            entries = []
            for info in infos:
                if info.header_offset >= length:
                    continue
                name_len = int.from_bytes(data[info.header_offset + 26:info.header_offset + 28], "little")
                extra_len = int.from_bytes(data[info.header_offset + 28:info.header_offset + 30], "little")
                start = info.header_offset + 30 + name_len + extra_len
                end = start + info.compress_size
                if end > length:
                    continue
                entries.append((info, data[start:end]))
        self.order = [info.filename for info, _ in entries if not info.is_dir()]
        self.infos = {info.filename: info for info, _ in entries}
        self.files = {}
        for info, raw in entries:
            if info.is_dir():
                continue
            try:
                self.files[info.filename] = _decompress_raw(info, raw)
            except Exception:
                continue
        self._expand()

    def _expand(self):
        for _ in range(2):
            nested, nested_infos = {}, {}
            for name in list(self.files):
                if not name.lower().endswith(".jar"):
                    continue
                prefix = name + "!/"
                if any(k.startswith(prefix) for k in self.files):
                    continue
                try:
                    inner = JarSource.from_bytes(self.files[name])
                except Exception:
                    continue
                for item in inner.order:
                    nested[prefix + item] = inner.files[item]
                    nested_infos[prefix + item] = inner.infos[item]
            if not nested:
                break
            self.files.update(nested)
            self.infos.update(nested_infos)

    def exists(self, entry):
        return entry in self.files

    def read(self, entry):
        try:
            return self.files[entry]
        except KeyError:
            raise KeyError("jar 中不存在条目：%s" % entry)

    def lang_entries(self):
        """外层与嵌套 jar 中的语言文件（outer.jar!/path 形式）。"""
        out = [n for n in self.order if is_lang_entry(n)]
        for n in self.files:
            if n not in out and "!/" in n and is_lang_entry(n.split("!/")[-1]):
                out.append(n)
        return out


def read_entry(zf, entry):
    """读取语言文件内容，支持 jar!/inner 形式（可多层嵌套）。"""
    if isinstance(zf, JarSource):
        return zf.read(entry)
    if "!/" in entry:
        outer, rest = entry.split("!/", 1)
        with zipfile.ZipFile(io.BytesIO(zf.read(outer))) as inner:
            return read_entry(inner, rest)
    return zf.read(entry)


def entry_exists(zf, entry):
    if isinstance(zf, JarSource):
        return zf.exists(entry)
    if "!/" in entry:
        outer, rest = entry.split("!/", 1)
        try:
            with zipfile.ZipFile(io.BytesIO(zf.read(outer))) as inner:
                return entry_exists(inner, rest)
        except Exception:
            return False
    return entry in zf.namelist()


def signature_entries(jar):
    """返回 jar 中 META-INF 下的签名文件。"""
    try:
        with zipfile.ZipFile(jar) as zf:
            return [n for n in zf.namelist()
                    if n.startswith("META-INF/")
                    and n.upper().endswith((".SF", ".RSA", ".DSA", ".EC"))]
    except Exception:
        return []


def modid_of(entry):
    path = entry.split("!/")[-1]
    parts = path.split("/")
    if len(parts) >= 3 and parts[0] == "assets":
        return parts[1]
    return posix_base(path)


def zh_name(entry):
    """按源文件命名规则生成中文文件名：en_us/en_us 段 -> zh_cn，其余 -> zh-cn。"""
    folder, _, base = entry.rpartition("/")
    low = base.lower()
    if "en_us" in low:
        new = base.lower().replace("en_us", "zh_cn")
    elif "en-us" in low:
        new = base.lower().replace("en-us", "zh-cn")
    else:
        new = "zh_cn.json"
    return (folder + "/" + new) if folder else new


def unique_path(folder, name):
    target = Path(folder) / name
    if not target.exists():
        return target
    stem, ext = os.path.splitext(name)
    i = 1
    while True:
        cand = Path(folder) / ("%s(%d)%s" % (stem, i, ext))
        if not cand.exists():
            return cand
        i += 1


def norm_text(value):
    return re.sub(r"\s+", " ", str(value).strip()).casefold()


def make_batches(todo, max_items, max_chars=8000):
    """按条数与字符数分批；单条超长时单独成批。"""
    current, chars = [], 0
    for item in todo:
        size = len(item[2])
        if current and (len(current) >= max_items or chars + size > max_chars):
            yield current
            current, chars = [], 0
        current.append(item)
        chars += size
    if current:
        yield current


def split_terms(glossary, text, hits=None):
    """拆出出现在原文中的术语，避免重复随批次发送。"""
    hits = hits if hits is not None else set()
    matched = {}
    low = norm_text(text)
    for term, trans in glossary.items():
        key = norm_text(term)
        if key and key in low and key not in hits:
            hits.add(key)
            matched[term] = trans
    return matched


# ---------------------------------------------------------------- VMCT 词典

def vmct_search(text, timeout=15):
    """查询 dict.vmct.top 词典，返回结果列表。"""
    query = text if len(text) <= VMCT_SEARCH_CHARS else text[:VMCT_SEARCH_CHARS]
    params = urllib.parse.urlencode({
        "q": query, "page": "1", "mode": "en2zh", "source": "extended", "v": "0",
    })
    req = urllib.request.Request(
        VMCT_API + "?" + params,
        headers={"Accept": "application/json", "User-Agent": USER_AGENT},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    results = data.get("results", []) if isinstance(data, dict) else []
    return results if isinstance(results, list) else []


def _frequency(item):
    try:
        return int(item.get("frequency", 0) or 0)
    except Exception:
        return 0


def pick_exact(text, results, mod_hint=""):
    """从词典结果中挑选与原文完全一致的译文，同 mod 优先。"""
    target = norm_text(text)
    candidates = []
    for item in results:
        if not isinstance(item, dict):
            continue
        if norm_text(item.get("origin_name", "")) != target:
            continue
        trans = item.get("trans_name")
        if isinstance(trans, str) and trans.strip():
            candidates.append(item)
    if not candidates:
        return None

    def rank(item):
        mods = str(item.get("all_mods", "")).lower()
        mod_hit = 100 if mod_hint and mod_hint in mods else 0
        return (mod_hit, _frequency(item))

    candidates.sort(key=rank, reverse=True)
    return candidates[0]["trans_name"].strip()


def collect_hints(text, results, limit=6):
    """收集包含在原文中的术语对照，用于提示大模型。"""
    target = norm_text(text)
    pairs = []
    for item in results:
        if not isinstance(item, dict):
            continue
        origin = str(item.get("origin_name", "")).strip()
        trans = str(item.get("trans_name", "")).strip()
        if not origin or not trans:
            continue
        o_norm = norm_text(origin)
        if len(o_norm) < 2 or o_norm not in target:
            continue
        if len(origin) > 40 or len(trans) > 60:
            continue
        pairs.append((origin, trans, _frequency(item)))
    pairs.sort(key=lambda p: (-len(norm_text(p[0])), -p[2]))
    seen = set()
    out = []
    for origin, trans, _ in pairs:
        key = norm_text(origin)
        if key in seen:
            continue
        seen.add(key)
        out.append((origin, trans))
        if len(out) >= limit:
            break
    return out


def merge_glossary(base, hints, limit=120):
    merged = dict(base or {})
    if len(merged) >= limit:
        return merged
    seen = {norm_text(k) for k in merged}
    for origin, trans in hints:
        if len(merged) >= limit:
            break
        key = norm_text(origin)
        if key in seen:
            continue
        merged[origin] = trans
        seen.add(key)
    return merged


# ---------------------------------------------------------------- 翻译引擎

class QuotaError(Exception):
    """免费额度耗尽 / 引擎不可继续使用。"""


class ApiError(RuntimeError):
    pass


def _get_json(url, data=None, headers=None, timeout=20):
    req = urllib.request.Request(url, data=data,
                                 headers=headers or {"Accept": "application/json",
                                                     "User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def mymemory_translate(text, timeout=20):
    """MyMemory 免费翻译接口（无需 Key，匿名每日额度有限）。"""
    params = {"q": text, "langpair": "en|zh-CN"}
    email = os.environ.get("MYMEMORY_EMAIL", "").strip()
    if email:
        params["de"] = email
    data = _get_json("https://api.mymemory.translated.net/get?"
                     + urllib.parse.urlencode(params),
                     headers={"Accept": "application/json", "User-Agent": USER_AGENT},
                     timeout=timeout)
    translated = str((data.get("responseData") or {}).get("translatedText", "")).strip()
    try:
        status = int(data.get("responseStatus") or 200)
    except Exception:
        status = 200
    return translated, status


def google_translate(text, timeout=8):
    """Google 免费 gtx 接口（无需 Key；部分地区不可访问）。"""
    params = {"client": "gtx", "sl": "en", "tl": "zh-CN", "dt": "t", "q": text}
    data = _get_json("https://translate.googleapis.com/translate_a/single?"
                     + urllib.parse.urlencode(params),
                     headers={"User-Agent": "Mozilla/5.0"}, timeout=timeout)
    parts = []
    for seg in data[0] if isinstance(data, list) and data else []:
        if isinstance(seg, list) and seg and seg[0]:
            parts.append(seg[0])
    trans = "".join(parts).strip()
    if not trans:
        raise RuntimeError("Google 返回为空")
    return trans


def lingva_translate(text, timeout=8):
    last = None
    for host in ("lingva.ml", "lingva.garudalinux.org"):
        try:
            url = "https://%s/api/v1/en/zh/%s" % (host, urllib.parse.quote(text))
            data = _get_json(url, headers={"User-Agent": "Mozilla/5.0"}, timeout=timeout)
            trans = str(data.get("translation") or "").strip()
            if trans:
                return trans
        except Exception as exc:
            last = exc
    raise RuntimeError("Lingva 不可用：%s" % last)


def simplytranslate(text, timeout=10):
    params = urllib.parse.urlencode({
        "engine": "google", "from": "en", "to": "zh-CN", "text": text,
    })
    data = _get_json("https://simplytranslate.org/api/translate/?" + params,
                     headers={"User-Agent": "Mozilla/5.0", "Accept": "application/json"},
                     timeout=timeout)
    trans = str(data.get("translated-text") or data.get("translated_text") or "").strip()
    if not trans:
        raise RuntimeError("SimplyTranslate 返回为空")
    return trans


def custom_translate(text, url_template, field="translation", timeout=15):
    url = url_template.replace("{text}", urllib.parse.quote(text, safe=""))
    data = _get_json(url, headers={"User-Agent": "Mozilla/5.0",
                                   "Accept": "application/json"}, timeout=timeout)
    value = data
    for part in (field or "translation").split("."):
        if part == "":
            continue
        if isinstance(value, list):
            value = value[int(part)]
        elif isinstance(value, dict):
            value = value[part]
        else:
            raise RuntimeError("响应字段路径不正确：%s" % field)
    return str(value).strip()


def strip_source_suffix(src, dst):
    """MyMemory 无匹配时会在译文后追加 [原文]，这里去掉。"""
    match = re.match(r"^(.*?)\s*\[([^\]]*)\]\s*$", dst or "")
    if match:
        inner = norm_text(match.group(2))
        if inner and inner in norm_text(src):
            return match.group(1).strip()
    return dst


def mymemory_engine(text):
    trans, status = mymemory_translate(text)
    if trans:
        trans = strip_source_suffix(text, trans)
    if status >= 400 or "MYMEMORY WARNING" in (trans or "").upper():
        raise QuotaError("MyMemory 每日免费额度已用尽")
    return trans


def split_credentials(key):
    for sep in (":", "：", ","):
        if sep in key:
            first, second = key.split(sep, 1)
            if first.strip() and second.strip():
                return first.strip(), second.strip()
    return None


def baidu_translate(text, appid, secret, timeout=20):
    salt = str(random.randint(32768, 65536))
    sign = hashlib.md5((appid + text + salt + secret).encode("utf-8")).hexdigest()
    body = urllib.parse.urlencode({
        "q": text, "from": "en", "to": "zh", "appid": appid, "salt": salt, "sign": sign,
    }).encode()
    data = _get_json("https://fanyi-api.baidu.com/api/trans/vip/translate", data=body,
                     headers={"User-Agent": USER_AGENT,
                              "Content-Type": "application/x-www-form-urlencoded"},
                     timeout=timeout)
    if data.get("error_code"):
        raise ApiError("百度翻译错误 %s：%s" % (data.get("error_code"), data.get("error_msg")))
    return "".join(item.get("dst", "") for item in data.get("trans_result") or [])


def youdao_translate(text, app_key, app_secret, timeout=20):
    salt = str(uuid.uuid4())
    curtime = str(int(time.time()))
    sign_input = text if len(text) <= 20 else text[:10] + str(len(text)) + text[-10:]
    sign = hashlib.sha256(
        (app_key + sign_input + salt + curtime + app_secret).encode("utf-8")).hexdigest()
    body = urllib.parse.urlencode({
        "q": text, "from": "en", "to": "zh-CHS", "appKey": app_key,
        "salt": salt, "sign": sign, "signType": "v3", "curtime": curtime,
    }).encode()
    data = _get_json("https://openapi.youdao.com/api", data=body,
                     headers={"User-Agent": USER_AGENT,
                              "Content-Type": "application/x-www-form-urlencoded"},
                     timeout=timeout)
    if str(data.get("errorCode", "0")) != "0":
        raise ApiError("有道翻译错误 %s" % data.get("errorCode"))
    return "".join(data.get("translation") or [])


def tencent_translate(text, secret_id, secret_key, region="ap-guangzhou", timeout=20):
    host = "tmt.tencentcloudapi.com"
    service = "tmt"
    action = "TextTranslate"
    version = "2018-03-21"
    payload = json.dumps({
        "SourceText": text, "Source": "en", "Target": "zh", "ProjectId": 0,
    })
    timestamp = int(time.time())
    date = time.strftime("%Y-%m-%d", time.gmtime(timestamp))
    content_type = "application/json; charset=utf-8"
    canonical_headers = "content-type:%s\nhost:%s\n" % (content_type, host)
    signed_headers = "content-type;host"
    hashed_payload = hashlib.sha256(payload.encode("utf-8")).hexdigest()
    canonical_request = "POST\n/\n\n%s\n%s\n%s" % (
        canonical_headers, signed_headers, hashed_payload)
    scope = "%s/%s/tc3_request" % (date, service)
    string_to_sign = "TC3-HMAC-SHA256\n%d\n%s\n%s" % (
        timestamp, scope, hashlib.sha256(canonical_request.encode("utf-8")).hexdigest())

    def sign(key, msg):
        return hmac.new(key, msg.encode("utf-8"), hashlib.sha256).digest()

    k_date = sign(("TC3" + secret_key).encode("utf-8"), date)
    k_service = sign(k_date, service)
    k_signing = sign(k_service, "tc3_request")
    signature = hmac.new(k_signing, string_to_sign.encode("utf-8"), hashlib.sha256).hexdigest()
    authorization = ("TC3-HMAC-SHA256 Credential=%s/%s, SignedHeaders=%s, Signature=%s"
                     % (secret_id, scope, signed_headers, signature))
    data = _get_json("https://%s/" % host, data=payload.encode("utf-8"), headers={
        "Authorization": authorization, "Content-Type": content_type,
        "X-TC-Action": action, "X-TC-Version": version,
        "X-TC-Timestamp": str(timestamp), "X-TC-Region": region,
        "User-Agent": USER_AGENT,
    }, timeout=timeout)
    result = data.get("Response") or {}
    if result.get("Error"):
        raise ApiError("腾讯云翻译错误：%s" % result["Error"].get("Message"))
    return str(result.get("TargetText") or "").strip()


# ---------------------------------------------------------------- 配置 / 缓存

def read_json_file(path, default):
    try:
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return default


def write_json_file(path, data):
    tmp = str(path) + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False)
    os.replace(tmp, path)


def save_cache(path, cache):
    try:
        write_json_file(path, cache)
    except Exception:
        pass


def app_cache_dir():
    """工作缓存放在用户缓存目录，避免在 mods/输出目录留下 json 文件。"""
    if os.name == "nt":
        base = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
        target = base / "TeaTool" / "cache"
    elif sys.platform == "darwin":
        target = Path.home() / "Library" / "Caches" / "TeaTool"
    else:
        base = Path(os.environ.get("XDG_CACHE_HOME") or (Path.home() / ".cache"))
        target = base / "teatool"
    try:
        target.mkdir(parents=True, exist_ok=True)
        return target
    except OSError:
        fallback = APP_DIR / ".cache"
        fallback.mkdir(parents=True, exist_ok=True)
        return fallback


def migrate_cache(legacy, target):
    """把旧版写在输出目录的缓存并入新位置，成功后清理旧文件。"""
    if not legacy.exists():
        return
    old = read_json_file(legacy, {})
    if isinstance(old, dict) and old:
        new = read_json_file(target, {})
        if not isinstance(new, dict):
            new = {}
        for key_name, value in old.items():
            new.setdefault(key_name, value)
        save_cache(target, new)
    try:
        legacy.unlink()
    except OSError:
        pass


def load_glossary(path):
    """读取术语表（每行 英文=中文），返回 {英文: 中文}。"""
    glossary = {}
    text = Path(path).read_text(encoding="utf-8-sig")
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        src, dst = line.split("=", 1)
        if src.strip() and dst.strip():
            glossary[src.strip()] = dst.strip()
    return glossary


def parse_translations(content, expected):
    text = (content or "").strip()
    if text.startswith("```"):
        text = re.sub(r"^```[A-Za-z]*\s*", "", text)
        text = re.sub(r"\s*```$", "", text)
    obj = json.loads(text)
    if isinstance(obj, dict) and isinstance(obj.get("translations"), dict):
        obj = obj["translations"]
    result = {}
    if isinstance(obj, dict):
        for k, v in obj.items():
            try:
                idx = int(str(k).strip())
            except Exception:
                continue
            if idx in expected and isinstance(v, str):
                result[idx] = v
    return result


# ---------------------------------------------------------------- 翻译核心

class Translator:
    """与界面无关的翻译 / 打包流程。

    子类或实例可覆盖：log(msg, level)、status(msg)、stats(**fields)、
    progress(done, total)、row(entry, path, src, dst, level)、outpath(path)、
    canceled() -> bool。
    """

    def __init__(self, jar, entries, key="", base="", model="", batch=100,
                 glossary=None, outdir=".", remove_sig=None, use_dict=False,
                 provider="DeepSeek", custom=None, resume=False, workers=1):
        self.jar = str(jar)
        self.entries = list(entries)
        self.key = key or ""
        self.base = base or ""
        self.model = model or ""
        self.batch = max(1, int(batch or 100))
        self.glossary = dict(glossary or {})
        self.outdir = Path(outdir)
        self.remove_sig = set(remove_sig or ())
        self.use_dict = bool(use_dict)
        self.provider = provider
        self.custom = custom or {}
        self.resume = bool(resume)
        self.workers = max(1, int(workers or 1))
        self._stop = threading.Event()
        self.dict_hits = 0
        self.dict_miss = 0
        self.src = None
        self.dict_cache = {}
        self.dict_cache_path = None

    # ---- 钩子（默认空实现） ----
    def log(self, msg, level="info"):
        pass

    def status(self, msg):
        pass

    def stats(self, **fields):
        pass

    def progress(self, done, total):
        pass

    def row(self, entry, path, src, dst, level):
        pass

    def outpath(self, path):
        pass

    def canceled(self):
        return self._stop.is_set()

    def check_cancel(self):
        if self._stop.is_set():
            raise Canceled()

    def stop(self):
        self._stop.set()

    # ---- 主流程 ----
    def run(self):
        self.status("解析语言文件…")
        parsed, existing_zh = self._load_files()

        reused = self._reuse_existing(parsed, existing_zh)

        jobs = []
        for entry, data in parsed.items():
            for path, text in iter_strings(data):
                if needs_translation(text):
                    jobs.append((entry, path, text))
        self.log("待翻译条目：%d 条" % len(jobs))
        self.stats(todo=len(jobs), cached=0, done=0, fail=0)
        if reused:
            self.stats(done=reused)

        cache_dir = app_cache_dir()
        cache_path = cache_dir / "translation_cache.json"
        migrate_cache(self.outdir / "teatool_cache.json", cache_path)
        cache = read_json_file(cache_path, {})
        if not isinstance(cache, dict):
            cache = {}

        todo, hit = [], 0
        for entry, path, text in jobs:
            h = sha1(text)
            cached = cache.get(h)
            if isinstance(cached, str) and cached and protected_ok(text, cached):
                set_path(parsed[entry], path, cached)
                hit += 1
                self.row(entry, path, text, cached, "ok")
            else:
                todo.append((entry, path, text, h))
        self.log("缓存命中：%d 条；需调用接口：%d 条" % (hit, len(todo)))
        self.stats(cached=hit)
        if not todo:
            self.log("所有条目均已有译文，直接打包。", "ok")

        accepted = failed = 0
        try:
            if todo:
                accepted, failed = self._translate(todo, cache, cache_path, parsed)
        finally:
            save_cache(cache_path, cache)
            if self.dict_cache_path and self.dict_cache:
                save_cache(self.dict_cache_path, self.dict_cache)

        if self.use_dict:
            self.log("VMCT 词典精确采用 %d 条，查询失败 %d 条。"
                     % (self.dict_hits, self.dict_miss),
                     "ok" if self.dict_miss == 0 else "warn")

        self.check_cancel()
        self.log("翻译完成（成功 %d 条，失败/保留原文 %d 条），开始打包……"
                 % (accepted, failed), "ok" if failed == 0 else "warn")
        self.status("重新打包…")
        out_path = write_jar(self.jar, parsed, self.outdir, self.remove_sig,
                             source=self.src)
        self.outpath(str(out_path))
        self.log("已输出：%s" % out_path, "ok")
        self.log("缓存目录：%s" % cache_dir)
        self.log("完成。", "ok")
        self.status("完成 · 输出 %s" % out_path.name)
        return out_path

    # ---- 步骤 ----
    def _load_files(self):
        parsed, existing_zh = {}, {}
        self.src = JarSource(self.jar)
        src = self.src
        for entry in self.entries:
            try:
                parsed[entry] = json.loads(src.read(entry).decode("utf-8-sig"))
            except Exception as exc:
                self.log("跳过 %s：JSON 解析失败（%s）" % (entry, exc), "warn")
        for entry in parsed:
            target = zh_name(entry)
            if not src.exists(target):
                continue
            try:
                existing_zh[entry] = json.loads(src.read(target).decode("utf-8-sig"))
            except Exception:
                existing_zh[entry] = None
        if not parsed:
            raise RuntimeError("没有可处理的语言文件")
        return parsed, existing_zh

    def _reuse_existing(self, parsed, existing_zh):
        """沿用 jar 内已有中文（zh_cn 等），避免覆盖官方翻译。"""
        reused = 0
        for entry, data in parsed.items():
            old = existing_zh.get(entry)
            if not isinstance(old, (dict, list)):
                continue
            for path, text in iter_strings(data):
                if not needs_translation(text):
                    continue
                value = get_path(old, path)
                if isinstance(value, str) and value.strip() and CJK_RE.search(value):
                    set_path(data, path, value)
                    reused += 1
                    self.row(entry, path, text, value, "ok")
        if reused:
            self.log("沿用 jar 内已有中文：%d 条（保留官方翻译，仅补缺失项）" % reused, "ok")
        return reused

    def _translate(self, todo, cache, cache_path, parsed):
        provider_cfg = PROVIDERS.get(self.provider, {})
        if provider_cfg.get("free"):
            mode = "free"
        elif provider_cfg.get("custom_api"):
            mode = "official"
        else:
            mode = "llm"

        if self.use_dict:
            self.dict_cache_path = app_cache_dir() / "vmct_cache.json"
            migrate_cache(self.outdir / "teatool_vmct_cache.json", self.dict_cache_path)
            dict_cache = read_json_file(self.dict_cache_path, {}) if self.resume else {}
            self.dict_cache = dict_cache if isinstance(dict_cache, dict) else {}
        else:
            self.dict_cache_path = None
            self.dict_cache = {}

        if mode == "llm":
            self.log("调用 %s 翻译……" % self.provider)
        elif mode == "free":
            self.log("使用免费接口：%s" % (self.model or "自动"))
        else:
            self.log("使用 %s 官方接口……" % self.provider)

        total = len(todo)
        done = accepted = failed = 0
        term_hits = set()
        for chunk in make_batches(todo, self.batch):
            self.check_cancel()

            direct = {}
            vocab = {}
            if self.use_dict:
                vocab, miss = self._dict_lookup(chunk)
                self.dict_miss += miss
                if self.dict_cache_path:
                    save_cache(self.dict_cache_path, self.dict_cache)

            llm_jobs = []
            hint_pairs = []
            for job in chunk:
                item = vocab.get(job[3]) or {}
                exact = item.get("exact") or ""
                for pair in item.get("hints") or []:
                    if isinstance(pair, list) and len(pair) == 2:
                        hint_pairs.append((pair[0], pair[1]))
                if exact and protected_ok(job[2], exact):
                    direct[job[3]] = exact
                else:
                    llm_jobs.append(job)

            mapping = {}
            if llm_jobs:
                if mode == "free":
                    mapping = self._free_translate(llm_jobs)
                elif mode == "official":
                    mapping = self._official_translate(llm_jobs)
                else:
                    mapping = self._llm_translate(llm_jobs, hint_pairs, term_hits)

            for entry, path, text, h in chunk:
                trans = direct.get(h)
                from_dict = trans is not None
                if trans is None:
                    trans = mapping.get(h)
                if trans is not None and protected_ok(text, trans):
                    trans = trans.strip()
                    set_path(parsed[entry], path, trans)
                    cache[h] = trans
                    accepted += 1
                    if from_dict:
                        self.dict_hits += 1
                    self.row(entry, path, text, trans, "ok")
                else:
                    failed += 1
                    self.log("保留原文（未获译文或占位符不一致）：%s" % text[:60], "warn")
                    self.row(entry, path, text, text, "warn")
            done += len(chunk)
            self.progress(done, total)
            self.stats(done=accepted, fail=failed)
            save_cache(cache_path, cache)
        return accepted, failed

    # ---- 大模型接口 ----
    def _llm_translate(self, jobs, hint_pairs, term_hits):
        """大模型批量翻译；返回 {文本哈希: 译文}。缺失条目单独补译一轮。"""
        glossary = merge_glossary(self.glossary, hint_pairs)
        pending = list(jobs)
        result = {}
        for _ in range(2):
            if not pending:
                break
            terms = split_terms(glossary, " ".join(j[2] for j in pending), term_hits)
            items = {}
            for i, job in enumerate(pending, start=1):
                items[str(i)] = {"k": ".".join(str(p) for p in job[1]), "t": job[2]}
            partial = self._translate_chunk(terms, items)
            next_pending = []
            for i, job in enumerate(pending, start=1):
                if i in partial:
                    result[job[3]] = partial[i]
                else:
                    next_pending.append(job)
            pending = next_pending
        if pending:
            self.log("大模型未返回 %d 条译文，已保留原文。" % len(pending), "warn")
        return result

    def _translate_chunk(self, glossary, items):
        try:
            return self._api_request(glossary, items)
        except Canceled:
            raise
        except Exception as exc:
            self.log("整批失败：%s；改为逐条重试。" % exc, "warn")
            merged = {}
            for item_id, item in items.items():
                self.check_cancel()
                try:
                    merged.update(self._api_request(glossary, {item_id: item}))
                except Canceled:
                    raise
                except Exception as exc2:
                    self.log("条目 %s 翻译失败：%s" % (item_id, exc2), "err")
            return merged

    def _api_request(self, glossary, items):
        key = self.key
        if not key:
            env = PROVIDERS.get(self.provider, {}).get("env", "")
            key = os.environ.get(env, "").strip() if env else ""
        if not key:
            raise ApiError("未提供 API Key")
        url = self.base.rstrip("/") + "/chat/completions"
        payload_obj = {"items": items}
        if glossary:
            payload_obj = {"glossary": glossary, "items": items}
        payload = {
            "model": self.model,
            "messages": [
                {"role": "system", "content": SYSTEM_PROMPT},
                {"role": "user", "content": json.dumps(payload_obj, ensure_ascii=False)},
            ],
            "temperature": 0.2,
            "response_format": {"type": "json_object"},
            "stream": False,
        }
        headers = {"Content-Type": "application/json", "Authorization": "Bearer " + key,
                   "User-Agent": USER_AGENT}
        expected = set(range(1, len(items) + 1))
        last_err = None
        dropped_params = False
        for attempt in range(4):
            self.check_cancel()
            body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            try:
                req = urllib.request.Request(url, data=body, headers=headers, method="POST")
                with urllib.request.urlopen(req, timeout=180) as resp:
                    data = json.loads(resp.read().decode("utf-8"))
                content = data["choices"][0]["message"]["content"]
                return parse_translations(content, expected)
            except urllib.error.HTTPError as exc:
                detail = exc.read().decode("utf-8", "ignore")[:300]
                last_err = "HTTP %s %s" % (exc.code, detail)
                if exc.code in (401, 403):
                    raise ApiError("鉴权失败（Key 无效或未开通）：" + last_err)
                if exc.code == 402:
                    raise ApiError("账号余额不足：" + last_err)
                low = detail.lower()
                if exc.code == 400 and not dropped_params and any(
                        mark in low for mark in ("response_format", "json_object",
                                                 "json mode", "temperature")):
                    # 部分模型不支持 JSON 模式或自定义温度，去掉后重试
                    payload.pop("response_format", None)
                    payload.pop("temperature", None)
                    dropped_params = True
                    self.log("服务商不支持 response_format/temperature，已自动降级重试。", "warn")
                    continue
                if exc.code in (429, 500, 502, 503, 504):
                    time.sleep(min(2 * (attempt + 1), 8))
                    continue
                raise ApiError(last_err)
            except json.JSONDecodeError:
                last_err = "响应不是合法 JSON"
            except Exception as exc:
                last_err = str(exc)
            time.sleep(min(1.5 * (attempt + 1), 6))
        raise ApiError("请求失败：" + str(last_err))

    # ---- 免费接口 ----
    def _free_engines(self):
        engines = [
            ("MyMemory", mymemory_engine),
            ("Google", google_translate),
            ("Lingva", lingva_translate),
            ("SimplyTranslate", simplytranslate),
        ]
        custom_engine = None
        url = (self.custom or {}).get("url", "")
        if url and "{text}" in url:
            field = (self.custom or {}).get("field") or "translation"
            custom_engine = ("自定义接口",
                             lambda text, u=url, f=field: custom_translate(text, u, f))
        model = self.model or ""
        if model.startswith("自定义"):
            return [custom_engine] if custom_engine else []
        if model.startswith("自动"):
            return (engines + ([custom_engine] if custom_engine else []))
        picked = [e for e in engines + ([custom_engine] if custom_engine else [])
                  if e and e[0] == model]
        return picked or engines

    def _free_translate(self, jobs):
        engines = self._free_engines()
        if not engines:
            self.log("未配置可用的免费引擎，已跳过翻译。", "warn")
            return {}
        dead = set()
        dead_lock = threading.Lock()
        current = [self.workers]

        def work(job):
            text = job[2]
            for name, func in engines:
                with dead_lock:
                    usable = name not in dead
                if not usable:
                    continue
                try:
                    cand = func(text)
                except QuotaError as exc:
                    with dead_lock:
                        first = name not in dead
                        dead.add(name)
                    if first:
                        self.log("%s：%s，已停用该引擎。" % (name, exc), "warn")
                    continue
                except Exception:
                    continue
                if cand and protected_ok(text, cand):
                    return cand
            return None

        def sequential():
            out = {}
            for i, job in enumerate(jobs, start=1):
                self.check_cancel()
                self.status("免费接口翻译：%d / %d" % (i, len(jobs)))
                result = work(job)
                if result:
                    out[job[3]] = result
                if not any(name not in dead for name, _ in engines):
                    raise RuntimeError("所有免费引擎均不可用")
                time.sleep(0.15)
            return out

        def parallel():
            out = {}
            state = {"done": 0}
            lock = threading.Lock()

            def guarded(job):
                result = work(job)
                with lock:
                    state["done"] += 1
                    self.progress(state["done"], len(jobs))
                    self.status("免费接口翻译：%d / %d" % (state["done"], len(jobs)))
                return result

            with ThreadPoolExecutor(max_workers=current[0]) as pool:
                futures = [pool.submit(guarded, job) for job in jobs]
                for job, future in zip(jobs, futures):
                    self.check_cancel()
                    result = future.result()
                    if result:
                        out[job[3]] = result
            if not any(name not in dead for name, _ in engines):
                raise RuntimeError("所有免费引擎均不可用")
            return out

        return parallel() if self.workers > 1 and len(jobs) > 1 else sequential()

    def _official_translate(self, jobs):
        kind = PROVIDERS[self.provider]["custom_api"]
        creds = split_credentials(self.key)
        if not creds:
            self.log("%s 的 Key 格式不正确（需要 ID:密钥）。" % self.provider, "err")
            return {}
        if kind == "baidu":
            func = lambda text: baidu_translate(text, creds[0], creds[1])   # noqa: E731
        elif kind == "youdao":
            func = lambda text: youdao_translate(text, creds[0], creds[1])  # noqa: E731
        else:
            func = lambda text: tencent_translate(text, creds[0], creds[1])  # noqa: E731
        failures = [0]
        flock = threading.Lock()

        def work(job):
            text = job[2]
            try:
                return func(text)
            except Exception as exc:
                with flock:
                    failures[0] += 1
                    idx = failures[0]
                if idx <= 5:
                    self.log("%s 翻译失败：%s" % (self.provider, exc), "err")
                if idx > 20 and idx * 2 > len(jobs):
                    raise RuntimeError("%s 连续失败次数过多，已停止：%s" % (self.provider, exc))
                return None

        def sequential():
            out = {}
            for i, job in enumerate(jobs, start=1):
                self.check_cancel()
                self.status("%s 翻译：%d / %d" % (self.provider, i, len(jobs)))
                result = work(job)
                if result:
                    out[job[3]] = result
                time.sleep(0.12)
            return out

        def parallel():
            out = {}
            state = {"done": 0}
            lock = threading.Lock()

            def guarded(job):
                result = work(job)
                with lock:
                    state["done"] += 1
                    self.progress(state["done"], len(jobs))
                    self.status("%s 翻译：%d / %d"
                                % (self.provider, state["done"], len(jobs)))
                return result

            with ThreadPoolExecutor(max_workers=current_workers) as pool:
                futures = [pool.submit(guarded, job) for job in jobs]
                for job, future in zip(jobs, futures):
                    self.check_cancel()
                    result = future.result()
                    time.sleep(0.02)
                    if result:
                        out[job[3]] = result
            return out

        current_workers = self.workers
        return parallel() if current_workers > 1 and len(jobs) > 1 else sequential()

    # ---- VMCT 词典 ----
    def _dict_lookup(self, chunk):
        """并发查询词典；返回 {文本哈希: {"exact": 译文, "hints": [[原词, 译词], ...]}}。"""
        info = {}
        missed = 0
        eligible = [
            job for job in chunk
            if len(job[2].strip()) <= VMCT_MAX_QUERY
        ]
        pending = []
        for job in eligible:
            cached = self.dict_cache.get(job[3])
            if isinstance(cached, dict):
                info[job[3]] = cached
            else:
                pending.append(job)
        if not pending:
            return info, 0

        mod_hint = os.path.basename(self.jar).split("-")[0].lower()
        done = {"n": 0}
        lock = threading.Lock()

        def query(job):
            if self.canceled():
                raise Canceled()
            text, h = job[2], job[3]
            results = None
            for attempt in range(VMCT_RETRY):
                try:
                    results = vmct_search(text)
                    break
                except Exception:
                    if attempt + 1 < VMCT_RETRY:
                        time.sleep(0.6 * (attempt + 1))
            with lock:
                done["n"] += 1
                self.status("查询 VMCT 词典：%d / %d" % (done["n"], len(pending)))
            if results is None:
                return h, None, True
            exact = pick_exact(text, results, mod_hint) or ""
            hints = [[o, t] for o, t in collect_hints(text, results)]
            return h, {"exact": exact, "hints": hints}, False

        with ThreadPoolExecutor(max_workers=min(VMCT_WORKERS, max(1, len(pending)))) as pool:
            for h, value, miss in pool.map(query, pending):
                if miss:
                    missed += 1
                    continue
                info[h] = value
                self.dict_cache[h] = value
        self.check_cancel()
        return info, missed


def _inner_zip_bytes(zf, name, cache):
    if name not in cache:
        cache[name] = zf.read(name)
    return io.BytesIO(cache[name])


def _dump_json_bytes(data):
    """序列化为缩进 2 的 UTF-8 JSON；严格使用 utf-8 编码，避免中文被错误编码。"""
    return json.dumps(data, ensure_ascii=False, indent=2).encode("utf-8", "strict")


def _zip_info(info, name, compress_type):
    """复制条目元数据（保留时间戳 / 权限位），可替换文件名与压缩方式。"""
    if info is None:
        new_info = zipfile.ZipInfo(name, date_time=time.localtime()[:6])
        new_info.external_attr = 0o644 << 16
    else:
        new_info = zipfile.ZipInfo(name, date_time=info.date_time)
        new_info.external_attr = info.external_attr
        new_info.create_system = info.create_system
        new_info.comment = info.comment
    new_info.compress_type = compress_type
    return new_info


def _nested_changes(changes, prefix):
    """取出属于某个嵌套 jar 的变更，并去掉前缀。"""
    cut = len(prefix)
    return {k[cut:]: v for k, v in changes.items() if k.startswith(prefix)}


def _put(zout, info, data):
    """统一写出条目：先转成 bytes，再一次性写入（避免跨归档复用元数据导致的错位）。"""
    zout.writestr(info, bytes(data), compress_type=info.compress_type)


def rewrite_zip(src, prefix, changes, log=None, order=None, extra=None):
    """递归重写 zip（含嵌套 jar）；changes 为需替换的条目，extra 为需写入的中文文件。

    路径均为 outer!/inner 虚拟路径。条目顺序、时间戳与压缩方式保持不变。
    """
    if order is None:
        order = [n[len(prefix):] for n in src.order if n.startswith(prefix)]
        if not order:
            order = sorted(n[len(prefix):] for n in src.files
                           if n.startswith(prefix) and "!/" not in n[len(prefix):])
    extra = dict(extra or {})
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as zout:
        for name in order:
            full = prefix + name
            if full not in src.files:
                continue
            if name.lower().endswith(".jar") and (
                    any(k.startswith(full + "!/") for k in changes)
                    or any(k.startswith(full + "!/") for k in extra)):
                inner = rewrite_zip(src, full + "!/", changes, log, extra=extra)
                _put(zout, _zip_info(src.infos.get(full), name, zipfile.ZIP_DEFLATED),
                     inner.getvalue())
                continue
            if full in changes:
                _put(zout, _zip_info(src.infos.get(full), name, zipfile.ZIP_DEFLATED),
                     changes[full])
                continue
            if full in extra:
                _put(zout, _zip_info(src.infos.get(full), name, zipfile.ZIP_DEFLATED),
                     extra.pop(full))
                continue
            _put(zout, _zip_info(src.infos.get(full), name, zipfile.ZIP_DEFLATED),
                 src.read(full))
        for leftover in list(extra.keys()):
            if not leftover.startswith(prefix):
                continue
            rel = leftover[(len(prefix)):] if prefix else leftover
            if "!/" in rel:
                continue
            payload = extra.pop(leftover)
            info = zipfile.ZipInfo(rel, date_time=time.localtime()[:6])
            info.compress_type = zipfile.ZIP_DEFLATED
            _put(zout, info, payload)
            if log:
                log("新增：%s%s" % (prefix, rel), "ok")
    return buf


def _entry_names(src, prefix=""):
    """按原始顺序列出某个层级的条目名（不含该层级前缀）。"""
    out = []
    seen = set()
    last = ""
    for full in src.order:
        if prefix == "":
            rel = full
        elif full.startswith(prefix):
            rel = full[len(prefix):]
        elif full.startswith(last + "!/") and last:
            rel = full[(full.index("!/") + 2):]
        else:
            last = full if full.lower().endswith(".jar") else last
            continue
        if full.lower().endswith(".jar") and ".jar!/" not in full:
            last = full
        if rel and "!/" not in rel and rel not in seen:
            seen.add(rel)
            out.append(rel)
    return out


def write_jar(jar, parsed, outdir, remove_sig=None, log=None, source=None):
    """按原 jar 条目重建输出 jar（保留顺序、时间戳）。

    parsed: {entry: 翻译后的 JSON 对象}；已有官方 zh_cn 时尊重其内容并合并译文。
    先写临时文件并做完整性校验，全部通过后才改名，失败不会留下半成品。
    source: 可选的已解析 JarSource（避免重复读取同一个 jar）。
    """
    stem, ext = os.path.splitext(os.path.basename(jar))
    outdir = Path(outdir)
    outdir.mkdir(parents=True, exist_ok=True)
    remove_sig = set(remove_sig or ())

    # 原 jar 只解析一次，后续全部基于内存条目
    src = source if isinstance(source, JarSource) else JarSource(jar)
    infos = [src.infos[name] for name in src.order]
    original = {name: src.read(name) for name in src.order}
    comment = src.comment
    names = set(original) | set(src.files)

    existing_zh = {}
    for entry in parsed:
        target = zh_name(entry)
        if src.exists(target):
            try:
                obj = json.loads(src.read(target).decode("utf-8-sig"))
            except Exception:
                obj = None
            if isinstance(obj, (dict, list)):
                existing_zh[entry] = obj
            elif log:
                log("无法解析已有的 %s，将写入新译文。" % target, "warn")
        elif log:
            log("将新增 %s（内容与 %s 一致）。" % (target, entry), "info")

    # 语言文件按原文键顺序写入；若已有官方 zh_cn，则用官方文件为底、补上中文译文。
    # extra 存放需要同步写入（覆盖或新增）的 zh_cn 内容，键为虚拟路径。
    changes = {}
    extra = {}
    for entry in parsed:
        translated_obj = parsed[entry]
        originals = original.get(entry)
        source_obj = None
        if originals:
            try:
                source_obj = json.loads(originals.decode("utf-8-sig"))
            except Exception:
                source_obj = None
        if entry in existing_zh and isinstance(source_obj, dict):
            base = existing_zh[entry]
            # 1) 按原文顺序合并出完整对象（含未翻译的原文键）
            full = merge_by_source(source_obj, translated_obj)
            # 2) 官方 zh_cn 已有的键保持官方译法，缺失的键按原文顺序补入
            result = {}
            _overlay(result, full, base)
            if log:
                log("已用官方 %s 作为基底，合并 %d 条中文译文。"
                    % (zh_name(entry), _count_cjk(translated_obj)), "ok")
        elif isinstance(source_obj, dict):
            result = merge_by_source(source_obj, translated_obj)
        else:
            result = translated_obj
            if log:
                log("没有可读取的原文，直接写入译文：%s" % entry, "warn")
        entry_data = _dump_json_bytes(result)
        # 与磁盘上的同名中文文件保持一致，避免出现“英文中文不同步”的模组
        sub = entry.split("!/")
        if sub[-1].lower().startswith("zh"):
            # 选中的本身就是中文文件：只写自身，不再派生新的中文文件
            changes[entry] = entry_data
            continue
        target = "!/".join(sub[:-1] + [zh_name(sub[-1])]) if len(sub) > 1 else zh_name(entry)
        if target != entry and target not in parsed:
            if target not in names:
                if log:
                    log("新增：%s（内容与 %s 一致）" % (target, entry), "ok")
                names.add(target)
            extra[target] = entry_data
        changes[entry] = entry_data

    # 签名文件：用户确认删除的，以及 MANIFEST 中登记的可选签名
    bounces = set()
    for name in remove_sig:
        if name in names:
            if log:
                log("删除签名文件：%s" % name, "warn")
            bounces.add(name)
    manifest = original.get("META-INF/MANIFEST.MF", b"")
    for name in re.findall(rb"META-INF/[^:\r\n]+?\.(?:SF|RSA|DSA|EC)", manifest, re.I):
        try:
            text = name.decode("ascii")
        except Exception:
            continue
        if text in names:
            bounces.add(text)
    bounces.discard("META-INF/MANIFEST.MF")

    out_path = unique_path(outdir, "%s-zhcn%s" % (stem, ext))
    fd, tmp = tempfile.mkstemp(prefix="teatool-", suffix=".jar.tmp", dir=str(outdir))
    os.close(fd)
    try:
        with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED) as zout:
            for info in infos:
                name = info.filename
                if name in bounces:
                    continue
                in_scope = any(k.startswith(name + "!/") for k in changes) or \
                    any(k.startswith(name + "!/") for k in extra)
                if name.lower().endswith(".jar") and in_scope:
                    inner = rewrite_zip(src, name + "!/", changes, log, extra=extra)
                    _put(zout, _zip_info(info, name, zipfile.ZIP_DEFLATED), inner.getvalue())
                    continue
                if name in changes:
                    if name in extra:
                        # 已有官方 zh_cn 且未显式选中：写入原文件，并同步更新中文文件
                        _put(zout, _zip_info(info, name, info.compress_type),
                             original[name])
                        zh_payload = extra.pop(name)
                        _put(zout, _zip_info(info, name, zipfile.ZIP_DEFLATED), zh_payload)
                        if log:
                            log("已更新 %s 的中文内容，并保留其英文字符串文件。" % name, "ok")
                        continue
                    _put(zout, _zip_info(info, name, info.compress_type), changes[name])
                    continue
                if name in extra:
                    payload = extra.pop(name)
                    _put(zout, _zip_info(info, name, zipfile.ZIP_DEFLATED), payload)
                    if log:
                        log("已更新中文文件：%s" % name, "ok")
                    continue
                _put(zout, info, original[name])
            for leftover, payload in extra.items():
                if "!/" in leftover:
                    continue
                info = zipfile.ZipInfo(leftover, date_time=time.localtime()[:6])
                info.compress_type = zipfile.ZIP_DEFLATED
                info.external_attr = 0o644 << 16
                _put(zout, info, payload)
            if comment:
                zout.comment = comment
        # 完整性校验：能打开、条目齐全、语言文件可解析
        with zipfile.ZipFile(tmp) as check:
            bad = check.testzip()
            if bad:
                raise RuntimeError("输出 jar 校验失败：%s" % bad)
            outer_names = set(check.namelist())
            for entry in parsed:
                if "!/" not in entry and entry not in outer_names:
                    raise RuntimeError("输出 jar 缺少条目：%s" % entry)
        # 嵌套条目（含嵌套 jar 内文件）再校验一次
        if any("!/" in e for e in parsed):
            with open(tmp, "rb") as fh:
                out_src = JarSource.from_bytes(fh.read())
            for entry in parsed:
                if not out_src.exists(entry):
                    raise RuntimeError("输出 jar 缺少条目：%s" % entry)
        os.replace(tmp, out_path)
    finally:
        if os.path.exists(tmp):
            try:
                os.unlink(tmp)
            except OSError:
                pass
    return out_path


# ---------------------------------------------------------------- Python 界面

def _boot_tk():
    global tk, ttk, filedialog, messagebox
    import tkinter as tk
    from tkinter import filedialog, messagebox, ttk


class App(object):
    def __init__(self):
        _boot_tk()
        self.root = tk.Tk()
        self.root.title("teatool · MC 模组 jar 汉化器（DeepSeek / 千问 / Kimi / 元宝 / 免费）")
        self.root.geometry("1100x870")
        self.root.minsize(960, 740)
        self.root.configure(bg=BG)
        self.root.columnconfigure(0, weight=1)
        self.root.rowconfigure(1, weight=1)

        self.q = queue.Queue()
        self.lang_entries = []
        self.cancel_event = threading.Event()
        self.running = False
        self.translator = None

        self.var_jar = tk.StringVar()
        self.var_key = tk.StringVar()
        self.var_remember = tk.BooleanVar(value=True)
        self.var_model = tk.StringVar(value="deepseek-chat")
        self.var_base = tk.StringVar(value="https://api.deepseek.com")
        self.var_batch = tk.IntVar(value=100)
        self.var_workers = tk.IntVar(value=1)
        self.var_resume = tk.BooleanVar(value=True)
        self.var_glossary = tk.StringVar()
        self.var_outdir = tk.StringVar()
        self.var_use_dict = tk.BooleanVar(value=True)
        self.var_provider = tk.StringVar(value="DeepSeek")
        self.var_free_url = tk.StringVar()
        self.var_free_field = tk.StringVar(value="translation")
        self.var_api_hint = tk.StringVar(
            value="Key 仅在本机使用；接口均为 OpenAI 兼容格式，模型名可手动输入。")
        self.current_provider = "DeepSeek"
        self.provider_data = {
            name: {"api_key": "", "base_url": item["base"], "model": item["models"][0]}
            for name, item in PROVIDERS.items()
        }

        self.var_stat_todo = tk.StringVar(value="0")
        self.var_stat_cached = tk.StringVar(value="0")
        self.var_stat_done = tk.StringVar(value="0")
        self.var_stat_fail = tk.StringVar(value="0")
        self.var_status = tk.StringVar(value="就绪")
        self.var_percent = tk.StringVar(value="0%")
        self.var_langsel = tk.StringVar(value="未选择语言文件")

        self._setup_style()
        self._build_ui()
        self._load_config()
        self.root.after(100, self._poll)
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

        env_name = PROVIDERS.get(self.var_provider.get(), {}).get("env", "")
        if not self.var_key.get().strip() and env_name and os.environ.get(env_name):
            self.log("检测到环境变量 %s：API Key 留空时将直接使用它。" % env_name)
        self.log("API Key 不会被内置，请在此窗口填写；勾选“记住”可保存到本机配置。")

    def mainloop(self):
        self.root.mainloop()

    # ---------------- 样式 ----------------
    def _setup_style(self):
        style = ttk.Style(self.root)
        try:
            style.theme_use("clam")
        except tk.TclError:
            pass
        style.configure(".", font=("Microsoft YaHei UI", 9), background=BG, foreground=TEXT)
        style.configure("TFrame", background=BG)
        style.configure("Card.TFrame", background=CARD)
        style.configure("TLabelframe", background=CARD, bordercolor=BORDER, relief="solid", borderwidth=1)
        style.configure("TLabelframe.Label", background=CARD, foreground=MUTED,
                        font=("Microsoft YaHei UI", 9, "bold"))
        style.configure("TLabel", background=CARD, foreground=TEXT)
        style.configure("Bar.TLabel", background=BG, foreground=MUTED)
        style.configure("Card.TCheckbutton", background=CARD, foreground=TEXT)
        style.map("Card.TCheckbutton", background=[("active", CARD)])
        style.configure("TEntry", fieldbackground="#ffffff", bordercolor=BORDER, padding=4)
        style.configure("TCombobox", fieldbackground="#ffffff", padding=3)
        style.configure("TSpinbox", fieldbackground="#ffffff", padding=3)
        style.configure("TButton", padding=(10, 5))
        style.configure("Accent.TButton", background=ACCENT, foreground="#ffffff",
                        padding=(16, 6), borderwidth=0)
        style.map("Accent.TButton",
                  background=[("active", ACCENT_DARK), ("disabled", "#a5b4fc")],
                  foreground=[("disabled", "#f1f5ff")])
        style.configure("Ghost.TButton", background=CARD, foreground=TEXT, bordercolor=BORDER, padding=(10, 5))
        style.map("Ghost.TButton", background=[("active", "#eef2ff")])
        style.configure("Accent.Horizontal.TProgressbar", troughcolor="#e4e9f4",
                        background=ACCENT, thickness=10)
        style.configure("TNotebook", background=BG, borderwidth=0)
        style.configure("TNotebook.Tab", background="#e3e8f5", foreground=MUTED, padding=(16, 7))
        style.map("TNotebook.Tab",
                  background=[("selected", CARD)],
                  foreground=[("selected", ACCENT)])
        style.configure("Treeview", background="#ffffff", fieldbackground="#ffffff",
                        foreground=TEXT, rowheight=24, borderwidth=0)
        style.configure("Treeview.Heading", background="#eef1f9", foreground=MUTED,
                        font=("Microsoft YaHei UI", 9, "bold"), padding=5)
        style.map("Treeview", background=[("selected", "#dbe4ff")], foreground=[("selected", TEXT)])
        self.root.option_add("*TCombobox*Listbox.font", ("Microsoft YaHei UI", 9))

    # ---------------- 界面 ----------------
    def _card(self, parent, title):
        return ttk.LabelFrame(parent, text="  " + title, padding=10)

    def _stat_box(self, parent, col, title, var, color):
        frame = tk.Frame(parent, bg=CARD, highlightbackground=BORDER, highlightthickness=1)
        frame.grid(row=0, column=col, sticky="ew", padx=(0 if col == 0 else 8, 0))
        tk.Frame(frame, bg=color, height=3).pack(fill="x")
        tk.Label(frame, text=title, bg=CARD, fg=MUTED,
                 font=("Microsoft YaHei UI", 8)).pack(anchor="w", padx=10, pady=(6, 0))
        tk.Label(frame, textvariable=var, bg=CARD, fg=TEXT,
                 font=("Segoe UI", 17, "bold")).pack(anchor="w", padx=10, pady=(0, 6))

    def _build_ui(self):
        header = tk.Frame(self.root, bg=HEADER)
        header.grid(row=0, column=0, sticky="ew")
        header.columnconfigure(0, weight=1)
        tk.Label(header, text="teatool", bg=HEADER, fg="#ffffff",
                 font=("Segoe UI", 20, "bold")).grid(row=0, column=0, sticky="w", padx=16, pady=(12, 0))
        tk.Label(header, text="Minecraft 模组 jar 汉化器 · DeepSeek / 千问 / Kimi / 元宝 / 免费接口",
                 bg=HEADER, fg="#9fb3d9", font=("Microsoft YaHei UI", 9)).grid(
            row=1, column=0, sticky="w", padx=16, pady=(0, 12))
        tk.Label(header, text="  本地运行 · API Key 不内置  ", bg="#24365c", fg="#c7d4ee",
                 font=("Microsoft YaHei UI", 8)).grid(row=0, column=1, rowspan=2, sticky="e", padx=16)

        body = ttk.Frame(self.root)
        body.grid(row=1, column=0, sticky="nsew", padx=12, pady=(10, 6))
        body.columnconfigure(0, weight=5, uniform="cols")
        body.columnconfigure(1, weight=6, uniform="cols")
        body.rowconfigure(0, weight=1)

        left = ttk.Frame(body)
        left.grid(row=0, column=0, sticky="nsew", padx=(0, 10))
        left.columnconfigure(0, weight=1)

        c1 = self._card(left, "① 选择 jar 与语言文件")
        c1.grid(row=0, column=0, sticky="ew")
        c1.columnconfigure(1, weight=1)
        ttk.Label(c1, text="Jar 文件").grid(row=0, column=0, sticky="w")
        ttk.Entry(c1, textvariable=self.var_jar).grid(row=0, column=1, sticky="ew", padx=6)
        ttk.Button(c1, text="浏览", style="Ghost.TButton",
                   command=self._browse_jar).grid(row=0, column=2)
        ttk.Button(c1, text="扫描", style="Ghost.TButton",
                   command=self._scan).grid(row=0, column=3, padx=(6, 0))

        list_frame = ttk.Frame(c1, style="Card.TFrame")
        list_frame.grid(row=1, column=0, columnspan=4, sticky="nsew", pady=(8, 0))
        list_frame.columnconfigure(0, weight=1)
        self.lang_list = tk.Listbox(
            list_frame, height=5, selectmode="extended", exportselection=False,
            bg="#ffffff", fg=TEXT, selectbackground=ACCENT, selectforeground="#ffffff",
            highlightthickness=1, highlightbackground=BORDER, relief="flat",
            font=("Consolas", 9), activestyle="none",
        )
        self.lang_list.grid(row=0, column=0, sticky="ew")
        sb1 = ttk.Scrollbar(list_frame, command=self.lang_list.yview)
        sb1.grid(row=0, column=1, sticky="ns")
        self.lang_list.configure(yscrollcommand=sb1.set)
        sbx = ttk.Scrollbar(list_frame, orient="horizontal", command=self.lang_list.xview)
        sbx.grid(row=1, column=0, sticky="ew")
        self.lang_list.configure(xscrollcommand=sbx.set)
        self.lang_list.bind("<<ListboxSelect>>", self._on_lang_select)
        ttk.Label(c1, textvariable=self.var_langsel, foreground=MUTED).grid(
            row=2, column=0, columnspan=4, sticky="w", pady=(6, 0))

        c2 = self._card(left, "② 输出与术语")
        c2.grid(row=1, column=0, sticky="ew", pady=(10, 0))
        c2.columnconfigure(1, weight=1)
        ttk.Label(c2, text="输出目录").grid(row=0, column=0, sticky="w")
        ttk.Entry(c2, textvariable=self.var_outdir).grid(row=0, column=1, sticky="ew", padx=6)
        ttk.Button(c2, text="浏览", style="Ghost.TButton",
                   command=self._browse_out).grid(row=0, column=2)
        ttk.Label(c2, text="术语表(可选)").grid(row=1, column=0, sticky="w", pady=(8, 0))
        ttk.Entry(c2, textvariable=self.var_glossary).grid(
            row=1, column=1, sticky="ew", padx=6, pady=(8, 0))
        ttk.Button(c2, text="浏览", style="Ghost.TButton",
                   command=self._browse_glossary).grid(row=1, column=2, pady=(8, 0))
        ttk.Label(c2, text="术语表格式：每行 英文=中文，例如 Waypoint=路径点",
                  foreground=MUTED).grid(row=2, column=0, columnspan=3, sticky="w", pady=(6, 0))

        c3 = self._card(left, "③ 模型接口")
        c3.grid(row=2, column=0, sticky="ew", pady=(10, 0))
        c3.columnconfigure(1, weight=1)
        ttk.Label(c3, text="服务商").grid(row=0, column=0, sticky="w")
        self.provider_combo = ttk.Combobox(
            c3, textvariable=self.var_provider, width=14, state="readonly",
            values=list(PROVIDERS.keys()),
        )
        self.provider_combo.grid(row=0, column=1, sticky="w", padx=6)
        self.provider_combo.bind("<<ComboboxSelected>>", self._on_provider_change)
        ttk.Label(c3, text="API Key").grid(row=1, column=0, sticky="w", pady=(8, 0))
        self.ent_key = ttk.Entry(c3, textvariable=self.var_key, show="*")
        self.ent_key.grid(row=1, column=1, sticky="ew", padx=6, pady=(8, 0))
        ttk.Checkbutton(c3, text="显示", style="Card.TCheckbutton",
                        command=self._toggle_key).grid(row=1, column=2, pady=(8, 0))
        ttk.Checkbutton(c3, text="记住", style="Card.TCheckbutton",
                        variable=self.var_remember).grid(row=1, column=3, padx=(8, 0), pady=(8, 0))
        ttk.Label(c3, text="模型").grid(row=2, column=0, sticky="w", pady=(8, 0))
        self.model_combo = ttk.Combobox(
            c3, textvariable=self.var_model, width=22, state="normal",
            values=PROVIDERS["DeepSeek"]["models"],
        )
        self.model_combo.grid(row=2, column=1, sticky="w", padx=6, pady=(8, 0))
        ttk.Label(c3, text="批大小").grid(row=2, column=2, sticky="e", pady=(8, 0))
        ttk.Spinbox(c3, from_=10, to=300, increment=10, width=6,
                    textvariable=self.var_batch).grid(row=2, column=3, sticky="w", pady=(8, 0))
        ttk.Label(c3, text="Base URL").grid(row=3, column=0, sticky="w", pady=(8, 0))
        self.ent_base = ttk.Entry(c3, textvariable=self.var_base)
        self.ent_base.grid(row=3, column=1, columnspan=3, sticky="ew", padx=6, pady=(8, 0))
        ttk.Label(c3, text="并发").grid(row=4, column=0, sticky="w", pady=(8, 0))
        ttk.Spinbox(c3, from_=1, to=8, increment=1, width=6,
                    textvariable=self.var_workers).grid(row=4, column=1, sticky="w",
                                                        padx=6, pady=(8, 0))
        ttk.Label(c3, text="（免费 / 官方接口的并发线程数，大模型固定顺序请求）",
                  foreground=MUTED).grid(row=4, column=2, columnspan=2, sticky="w", pady=(8, 0))
        ttk.Checkbutton(c3, text="使用 VMCT 词典（dict.vmct.top）作术语参考",
                        style="Card.TCheckbutton",
                        variable=self.var_use_dict).grid(
            row=5, column=0, columnspan=2, sticky="w", pady=(8, 0))
        ttk.Checkbutton(c3, text="断点续跑（复用词典缓存）", style="Card.TCheckbutton",
                        variable=self.var_resume).grid(row=5, column=2, columnspan=2,
                                                       sticky="w", pady=(8, 0))
        ttk.Label(c3, text="精确命中直接采用，其余作为术语提示；结果会缓存，首次查询较慢。",
                  foreground=MUTED).grid(row=6, column=0, columnspan=4, sticky="w", pady=(4, 0))
        self.api_hint = ttk.Label(c3, textvariable=self.var_api_hint, foreground=MUTED)
        self.api_hint.grid(row=7, column=0, columnspan=4, sticky="w", pady=(8, 0))

        self.custom_frame = ttk.Frame(c3, style="Card.TFrame")
        self.custom_frame.grid(row=8, column=0, columnspan=4, sticky="ew", pady=(6, 0))
        self.custom_frame.columnconfigure(1, weight=1)
        ttk.Label(self.custom_frame, text="URL 模板").grid(row=0, column=0, sticky="w")
        ttk.Entry(self.custom_frame, textvariable=self.var_free_url).grid(
            row=0, column=1, sticky="ew", padx=6)
        ttk.Label(self.custom_frame, text="响应字段").grid(row=1, column=0, sticky="w", pady=(4, 0))
        ttk.Entry(self.custom_frame, textvariable=self.var_free_field).grid(
            row=1, column=1, sticky="ew", padx=6, pady=(4, 0))
        ttk.Label(self.custom_frame, text="URL 中用 {text} 表示原文；字段支持 a.b.0.c 形式",
                  foreground=MUTED).grid(row=2, column=0, columnspan=2, sticky="w", pady=(4, 0))
        self.custom_frame.grid_remove()

        right = ttk.Frame(body)
        right.grid(row=0, column=1, sticky="nsew")
        right.columnconfigure(0, weight=1)
        right.rowconfigure(1, weight=1)

        stats = ttk.Frame(right)
        stats.grid(row=0, column=0, sticky="ew", pady=(0, 8))
        for col in range(4):
            stats.columnconfigure(col, weight=1, uniform="stats")
        self._stat_box(stats, 0, "待翻译", self.var_stat_todo, "#3b6cf6")
        self._stat_box(stats, 1, "缓存命中", self.var_stat_cached, "#8b5cf6")
        self._stat_box(stats, 2, "已翻译", self.var_stat_done, OK_COLOR)
        self._stat_box(stats, 3, "失败/保留", self.var_stat_fail, "#ef4444")

        notebook = ttk.Notebook(right)
        notebook.grid(row=1, column=0, sticky="nsew")

        tab_log = tk.Frame(notebook, bg=LOG_BG)
        notebook.add(tab_log, text="  运行日志  ")
        tab_log.columnconfigure(0, weight=1)
        tab_log.rowconfigure(0, weight=1)
        self.log_text = tk.Text(tab_log, wrap="word", state="disabled",
                                bg=LOG_BG, fg="#cbd5e1", insertbackground="#cbd5e1",
                                relief="flat", borderwidth=0, padx=10, pady=8,
                                font=("Consolas", 9))
        self.log_text.grid(row=0, column=0, sticky="nsew")
        sb2 = ttk.Scrollbar(tab_log, command=self.log_text.yview)
        sb2.grid(row=0, column=1, sticky="ns")
        self.log_text.configure(yscrollcommand=sb2.set)
        for name, color in (("info", "#cbd5e1"), ("ok", "#4ade80"),
                            ("warn", "#fbbf24"), ("err", "#f87171"), ("time", "#64748b")):
            self.log_text.tag_configure(name, foreground=color)

        tab_prev = tk.Frame(notebook, bg=CARD)
        notebook.add(tab_prev, text="  译文预览  ")
        tab_prev.columnconfigure(0, weight=1)
        tab_prev.rowconfigure(0, weight=1)
        columns = ("file", "key", "src", "dst")
        self.tree = ttk.Treeview(tab_prev, columns=columns, show="headings")
        heads = {"file": ("文件", 110), "key": ("键名", 190), "src": ("原文", 230), "dst": ("译文", 230)}
        for col, (title, width) in heads.items():
            self.tree.heading(col, text=title)
            self.tree.column(col, width=width, minwidth=70, stretch=True)
        self.tree.grid(row=0, column=0, sticky="nsew")
        sb3 = ttk.Scrollbar(tab_prev, command=self.tree.yview)
        sb3.grid(row=0, column=1, sticky="ns")
        sbx2 = ttk.Scrollbar(tab_prev, orient="horizontal", command=self.tree.xview)
        sbx2.grid(row=1, column=0, sticky="ew")
        self.tree.configure(yscrollcommand=sb3.set, xscrollcommand=sbx2.set)
        self.tree.tag_configure("warn", foreground=WARN_COLOR)

        bar = tk.Frame(self.root, bg=BG)
        bar.grid(row=2, column=0, sticky="ew", padx=12, pady=(0, 6))
        bar.columnconfigure(3, weight=1)
        self.btn_start = ttk.Button(bar, text="开始汉化", style="Accent.TButton", command=self._start)
        self.btn_start.grid(row=0, column=0)
        self.btn_cancel = ttk.Button(bar, text="取消", style="Ghost.TButton",
                                     command=self._cancel, state="disabled")
        self.btn_cancel.grid(row=0, column=1, padx=6)
        self.btn_open = ttk.Button(bar, text="打开输出目录", style="Ghost.TButton",
                                   command=self._open_outdir, state="disabled")
        self.btn_open.grid(row=0, column=2)
        self.progress = ttk.Progressbar(bar, mode="determinate",
                                        style="Accent.Horizontal.TProgressbar")
        self.progress.grid(row=0, column=3, sticky="ew", padx=(12, 8))
        ttk.Label(bar, textvariable=self.var_percent, style="Bar.TLabel").grid(row=0, column=4)

        status_bar = tk.Frame(self.root, bg="#e4e9f5")
        status_bar.grid(row=3, column=0, sticky="ew")
        status_bar.columnconfigure(0, weight=1)
        tk.Label(status_bar, textvariable=self.var_status, bg="#e4e9f5", fg=MUTED,
                 anchor="w", padx=12, pady=4).grid(row=0, column=0, sticky="ew")
        tk.Label(status_bar, text="Python · tkinter", bg="#e4e9f5", fg="#9aa4b8",
                 anchor="e", padx=12, pady=4).grid(row=0, column=1, sticky="e")

    def _on_lang_select(self, event=None):
        count = len(self.lang_list.curselection())
        self.var_langsel.set("已选 %d 个语言文件" % count if count else "未选择语言文件")

    def _stash_provider_fields(self):
        name = self.current_provider
        if name in self.provider_data:
            self.provider_data[name] = {
                "api_key": self.var_key.get().strip(),
                "base_url": self.var_base.get().strip(),
                "model": self.var_model.get().strip(),
            }

    def _on_provider_change(self, event=None):
        self._stash_provider_fields()
        name = self.var_provider.get()
        if name not in PROVIDERS:
            return
        self.current_provider = name
        data = self.provider_data[name]
        self.var_key.set(data.get("api_key", ""))
        self.var_base.set(data.get("base_url") or PROVIDERS[name]["base"])
        self.var_model.set(data.get("model") or PROVIDERS[name]["models"][0])
        self._apply_provider_ui(name)
        self.log("已切换到 %s。" % name)

    def _apply_provider_ui(self, name):
        cfg = PROVIDERS.get(name, {})
        free = bool(cfg.get("free"))
        locked = free or bool(cfg.get("custom_api"))
        self.ent_key.configure(state="disabled" if free else "normal")
        self.ent_base.configure(state="disabled" if locked else "normal")
        self.model_combo.configure(
            values=cfg.get("models", []),
            state="readonly" if locked else "normal",
        )
        if free:
            self.var_base.set("")
            if self.var_model.get().strip() not in cfg["models"]:
                self.var_model.set(cfg["models"][0])
            self.var_api_hint.set("无需 API Key；可配自定义接口（URL 模板 + 响应字段）。")
            self.custom_frame.grid()
        else:
            self.custom_frame.grid_remove()
            if cfg.get("custom_api"):
                self.var_base.set("")
                self.var_model.set(cfg["models"][0])
                self.var_api_hint.set(cfg.get("key_hint", "需要该平台的 API Key。"))
            else:
                self.var_api_hint.set(
                    "Key 仅在本机使用；接口均为 OpenAI 兼容格式，模型名可手动输入。")

    def _toggle_key(self):
        self.ent_key.configure(show="" if self.ent_key.cget("show") else "*")

    def _browse_jar(self):
        path = filedialog.askopenfilename(
            title="选择要汉化的 jar",
            filetypes=[("Jar / Zip", "*.jar *.zip"), ("所有文件", "*.*")],
        )
        if path:
            self.var_jar.set(path)
            self.var_outdir.set(os.path.dirname(path))
            self._scan()

    def _browse_out(self):
        path = filedialog.askdirectory(title="选择输出目录")
        if path:
            self.var_outdir.set(path)

    def _browse_glossary(self):
        path = filedialog.askopenfilename(
            title="选择术语表（每行 英文=中文）",
            filetypes=[("文本文件", "*.txt *.csv"), ("所有文件", "*.*")],
        )
        if path:
            self.var_glossary.set(path)

    def _open_outdir(self):
        folder = self.var_outdir.get().strip() or os.path.dirname(self.var_jar.get().strip())
        if not folder or not os.path.isdir(folder):
            messagebox.showinfo("提示", "输出目录尚不存在。")
            return
        try:
            if hasattr(os, "startfile"):
                os.startfile(folder)
            else:
                import subprocess
                subprocess.Popen(["open" if sys.platform == "darwin" else "xdg-open", folder])
        except Exception as exc:
            messagebox.showerror("错误", str(exc))

    def _scan(self):
        jar = self.var_jar.get().strip()
        self.lang_list.delete(0, "end")
        self.lang_entries = []
        self.var_langsel.set("未选择语言文件")
        if not jar:
            return
        if not os.path.isfile(jar):
            messagebox.showerror("错误", "jar 文件不存在：\n" + jar)
            return
        try:
            candidates, nested = scan_lang_entries(jar)
        except Exception as exc:
            messagebox.showerror("错误", "无法打开 jar：\n%s" % exc)
            return
        self.lang_entries = candidates
        for n in candidates:
            self.lang_list.insert("end", n)
        for i, n in enumerate(candidates):
            if is_english_entry(n):
                self.lang_list.selection_set(i)
        if not candidates:
            self.log("未在 jar 中找到语言文件（assets/*/lang/*.json）。", "warn")
            self.var_status.set("未找到语言文件")
        else:
            self._on_lang_select()
            extra = "（含 %d 个嵌套 jar 文件）" % len(nested) if nested else ""
            self.log("扫描到 %d 个语言文件%s，已默认选中英文文件。" % (len(candidates), extra))
            self.var_status.set("已扫描：%d 个语言文件" % len(candidates))

    # ---------------- 配置 ----------------
    def _load_config(self):
        cfg = read_json_file(CONFIG_PATH, {})
        if not isinstance(cfg, dict):
            return
        self.var_remember.set(bool(cfg.get("remember", True)))
        try:
            self.var_batch.set(int(cfg.get("batch_size", 100)))
        except Exception:
            self.var_batch.set(100)
        try:
            self.var_workers.set(int(cfg.get("workers", 1)))
        except Exception:
            self.var_workers.set(1)
        self.var_resume.set(bool(cfg.get("resume", True)))
        self.var_glossary.set(cfg.get("glossary_file", ""))
        self.var_use_dict.set(bool(cfg.get("use_dict", True)))
        self.var_free_url.set(cfg.get("free_url", ""))
        self.var_free_field.set(cfg.get("free_field", "translation") or "translation")

        saved_providers = cfg.get("providers")
        if isinstance(saved_providers, dict):
            for name, item in PROVIDERS.items():
                saved = saved_providers.get(name) or {}
                self.provider_data[name] = {
                    "api_key": saved.get("api_key", ""),
                    "base_url": saved.get("base_url") or item["base"],
                    "model": saved.get("model") or item["models"][0],
                }
        else:
            self.provider_data["DeepSeek"] = {
                "api_key": cfg.get("api_key", ""),
                "base_url": cfg.get("base_url") or PROVIDERS["DeepSeek"]["base"],
                "model": cfg.get("model") or PROVIDERS["DeepSeek"]["models"][0],
            }

        name = cfg.get("provider", "DeepSeek")
        if name not in PROVIDERS:
            name = "DeepSeek"
        self.current_provider = name
        self.var_provider.set(name)
        data = self.provider_data[name]
        self.var_key.set(data["api_key"])
        self.var_base.set(data["base_url"])
        self.var_model.set(data["model"])
        self._apply_provider_ui(name)

    def _save_config(self):
        self._stash_provider_fields()
        remember = bool(self.var_remember.get())
        cfg = {
            "provider": self.var_provider.get(),
            "providers": {
                name: {
                    "api_key": data["api_key"] if remember else "",
                    "base_url": data["base_url"],
                    "model": data["model"],
                }
                for name, data in self.provider_data.items()
            },
            "remember": remember,
            "batch_size": int(self.var_batch.get() or 100),
            "workers": int(self.var_workers.get() or 1),
            "resume": bool(self.var_resume.get()),
            "glossary_file": self.var_glossary.get().strip(),
            "use_dict": bool(self.var_use_dict.get()),
            "free_url": self.var_free_url.get().strip(),
            "free_field": self.var_free_field.get().strip() or "translation",
        }
        try:
            write_json_file(CONFIG_PATH, cfg)
        except Exception as exc:
            self.log("配置保存失败（不影响本次运行）：%s" % exc, "warn")

    # ---------------- 日志/进度 ----------------
    def log(self, msg, level="info"):
        self.q.put(("log", level, msg))

    def _append_log(self, level, msg):
        tag = level if level in ("info", "ok", "warn", "err") else "info"
        self.log_text.configure(state="normal")
        self.log_text.insert("end", "[%s] " % time.strftime("%H:%M:%S"), "time")
        self.log_text.insert("end", msg + "\n", tag)
        self.log_text.see("end")
        self.log_text.configure(state="disabled")

    def _poll(self):
        try:
            rows = 0
            while True:
                msg = self.q.get_nowait()
                kind = msg[0]
                if kind == "log":
                    self._append_log(msg[1], msg[2])
                elif kind == "progress":
                    _, done, total = msg
                    self.progress.configure(maximum=max(total, 1), value=done)
                    pct = int(done * 100 / total) if total else 0
                    self.var_percent.set("%d%%  (%d/%d)" % (pct, done, total))
                    self.var_status.set("正在翻译：%d / %d" % (done, total))
                elif kind == "stats":
                    stats = msg[1]
                    if "todo" in stats:
                        self.var_stat_todo.set(str(stats["todo"]))
                    if "cached" in stats:
                        self.var_stat_cached.set(str(stats["cached"]))
                    if "done" in stats:
                        self.var_stat_done.set(str(stats["done"]))
                    if "fail" in stats:
                        self.var_stat_fail.set(str(stats["fail"]))
                elif kind == "row":
                    _, file_name, key, src, dst, level = msg
                    if rows < 500:
                        self.tree.insert("", "end", values=(file_name, key, src, dst),
                                         tags=("warn",) if level == "warn" else ())
                        rows += 1
                elif kind == "status":
                    self.var_status.set(msg[1])
                elif kind == "outpath":
                    self.btn_open.configure(state="normal")
                elif kind == "done":
                    self._set_running(False)
        except queue.Empty:
            pass
        self.root.after(120, self._poll)

    def _set_running(self, running):
        self.running = running
        self.btn_start.configure(state="disabled" if running else "normal")
        self.btn_cancel.configure(state="normal" if running else "disabled")

    # ---------------- 启动 ----------------
    def _start(self):
        if self.running:
            return
        jar = self.var_jar.get().strip()
        if not jar or not os.path.isfile(jar):
            messagebox.showwarning("提示", "请先选择存在的 jar 文件。")
            return
        selected = [self.lang_entries[i] for i in self.lang_list.curselection()]
        if not selected:
            messagebox.showwarning("提示", "请至少选择一个语言文件（默认应选中英文文件）。")
            return
        provider = self.var_provider.get()
        pcfg = PROVIDERS.get(provider, {})
        is_free = bool(pcfg.get("free"))
        env_name = pcfg.get("env", "")
        model = self.var_model.get().strip() or pcfg["models"][0]
        if is_free:
            key = ""
            base = ""
        else:
            key = self.var_key.get().strip() or (os.environ.get(env_name, "").strip() if env_name else "")
            if not key:
                hint = "（或设置环境变量 %s）" % env_name if env_name else ""
                messagebox.showwarning("提示", "请填写 %s 的 API Key%s。" % (provider, hint))
                return
            base = self.var_base.get().strip() or pcfg.get("base", "")
        custom = {
            "url": self.var_free_url.get().strip(),
            "field": self.var_free_field.get().strip() or "translation",
        }
        if is_free and model == "自定义接口" and (
                not custom["url"] or "{text}" not in custom["url"]):
            messagebox.showwarning("提示", "自定义接口需要在 URL 模板中包含 {text} 占位符。")
            return
        try:
            batch = max(1, int(self.var_batch.get()))
        except Exception:
            batch = 100
        try:
            workers = max(1, min(8, int(self.var_workers.get())))
        except Exception:
            workers = 1
        outdir = Path(self.var_outdir.get().strip() or os.path.dirname(jar))
        try:
            outdir.mkdir(parents=True, exist_ok=True)
        except Exception as exc:
            messagebox.showerror("错误", "无法创建输出目录：%s" % exc)
            return

        glossary = {}
        gpath = self.var_glossary.get().strip()
        if gpath:
            try:
                glossary = load_glossary(gpath)
            except Exception as exc:
                messagebox.showerror("错误", "术语表读取失败：%s" % exc)
                return

        sig = signature_entries(jar)
        remove_sig = set()
        if sig:
            ok = messagebox.askyesno(
                "发现签名文件",
                "该 jar 带有签名文件，修改后签名会失效：\n\n%s\n\n是否删除这些签名文件并继续？"
                % "\n".join(sig),
            )
            if not ok:
                return
            remove_sig = set(sig)

        self._save_config()

        for item in self.tree.get_children():
            self.tree.delete(item)
        self.var_stat_todo.set("0")
        self.var_stat_cached.set("0")
        self.var_stat_done.set("0")
        self.var_stat_fail.set("0")
        self.var_percent.set("0%")
        self.progress.configure(value=0, maximum=100)
        self.var_status.set("准备中…")
        self.btn_open.configure(state="disabled")

        self.cancel_event.clear()
        self._set_running(True)
        self.log("=" * 64)
        self.log("开始处理：%s" % jar)
        if is_free:
            self.log("服务商：免费接口（无需 API Key），引擎：%s" % model)
            self.log("自动模式依次尝试 MyMemory / Google / Lingva / SimplyTranslate；"
                     "每日额度有限，可设置 MYMEMORY_EMAIL 提升额度。", "warn")
        elif pcfg.get("custom_api"):
            self.log("服务商：%s（官方免费额度，Key 需 ID:密钥 格式）" % provider)
        else:
            self.log("服务商：%s  模型：%s  接口：%s" % (provider, model, base))
        self.log("选中语言文件：%s" % ", ".join(selected))
        use_dict = bool(self.var_use_dict.get())
        if use_dict:
            self.log("已启用 VMCT 词典术语参考（dict.vmct.top）。")

        args = (jar, selected, key, base, model, batch, glossary, outdir, remove_sig,
                use_dict, provider, custom, workers)
        threading.Thread(target=self._worker, args=args, daemon=True).start()

    def _cancel(self):
        if self.running:
            self.cancel_event.set()
            if self.translator is not None:
                self.translator.stop()
            self.log("已请求取消，将在当前批次结束后停止……", "warn")

    def _on_close(self):
        if self.running:
            if not messagebox.askyesno("退出", "任务仍在运行，确定要退出吗？"):
                return
            self.cancel_event.set()
            if self.translator is not None:
                self.translator.stop()
        self.root.destroy()

    # ---------------- 后台任务 ----------------
    def _worker(self, jar, entries, key, base, model, batch, glossary, outdir, remove_sig,
                use_dict, provider="DeepSeek", custom=None, workers=1, resume=True):
        tr = self.translator = Translator(
            jar, entries, key=key, base=base, model=model,
            batch=batch if not PROVIDERS.get(provider, {}).get("free") else 1,
            glossary=glossary, outdir=outdir, remove_sig=remove_sig,
            use_dict=use_dict, provider=provider, custom=custom,
            resume=resume, workers=workers)
        tr.log = self.log
        tr.status = lambda msg: self.q.put(("status", msg))
        tr.stats = lambda **fields: self.q.put(("stats", fields))
        tr.progress = lambda done, total: self.q.put(("progress", done, total))
        tr.row = self._emit_row
        tr.outpath = lambda path: self.q.put(("outpath", path))
        tr.cancels = self.cancel_event
        tr.canceled = self.cancel_event.is_set
        try:
            tr.run()
        except Canceled:
            self.log("任务已取消（已翻译的结果已写入缓存，下次可继续）。", "warn")
            self.q.put(("status", "已取消"))
        except Exception as exc:
            self.log("错误：%s" % exc, "err")
            self.q.put(("status", "出错：%s" % exc))
        finally:
            self.translator = None
            self.q.put(("done",))

    def _emit_row(self, entry, path, src, dst, level):
        key = ".".join(str(p) for p in path)
        self.q.put(("row", modid_of(entry), key, src, dst, level))


def gui_main():
    App().mainloop()


# ---------------------------------------------------------------- 命令行模式

def _cli_emit(kind, **fields):
    parts = [kind]
    for key, value in fields.items():
        parts.append("%s=%s" % (key, urllib.parse.quote(str(value), safe="")))
    sys.stdout.write("\t".join(parts) + "\n")
    sys.stdout.flush()


class CliRunner(Translator):
    """无界面运行器：把进度转换为制表符分隔的 stdout 协议行。"""

    def log(self, msg, level="info"):
        _cli_emit("LOG", level=level, msg=msg)

    def status(self, msg):
        _cli_emit("STATUS", msg=msg)

    def stats(self, **fields):
        _cli_emit("STATS", **fields)

    def progress(self, done, total):
        _cli_emit("PROGRESS", done=done, total=total)

    def row(self, entry, path, src, dst, level):
        key = ".".join(str(p) for p in path)
        _cli_emit("ROW", file=modid_of(entry), key=key, src=src, dst=dst, flag=level)

    def outpath(self, path):
        _cli_emit("OUTPATH", path=path)


def _read_cli_config(stream):
    """读取 Java 端传入的配置；遇到 end=1 或 EOF 结束。"""
    config = {"entry": []}
    for raw in stream:
        line = raw.strip("\r\n")
        if not line:
            continue
        key, _, value = line.partition("=")
        if key == "end":
            break
        if key == "entry":
            config["entry"].append(urllib.parse.unquote_plus(value))
        elif key:
            config[key] = urllib.parse.unquote_plus(value)
    return config


def run_cli():
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    config = _read_cli_config(sys.stdin)
    jar = config.get("jar", "")
    if not jar or not os.path.isfile(jar):
        _cli_emit("LOG", level="err", msg="jar 文件不存在：%s" % jar)
        _cli_emit("FAIL", msg="jar 文件不存在")
        return 1

    glossary = {}
    glossary_path = config.get("glossary", "").strip()
    if glossary_path:
        try:
            glossary = load_glossary(glossary_path)
        except Exception as exc:
            _cli_emit("LOG", level="err", msg="术语表读取失败：%s" % exc)
            _cli_emit("FAIL", msg="术语表读取失败")
            return 1

    entries = config.get("entry") or []
    if not entries:
        try:
            entries, _ = scan_lang_entries(jar)
            entries = [e for e in entries if is_english_entry(e)]
        except Exception as exc:
            _cli_emit("LOG", level="err", msg="扫描失败：%s" % exc)
            _cli_emit("FAIL", msg="扫描失败")
            return 1

    remove_sig = set()
    if config.get("remove_sig") == "1":
        remove_sig = set(signature_entries(jar))

    try:
        busy = int(config.get("batch") or 100)
    except Exception:
        busy = 100
    try:
        workers = int(config.get("workers") or 1)
    except Exception:
        workers = 1

    runner = CliRunner(
        jar, entries,
        key=config.get("key", ""),
        base=config.get("base", ""),
        model=config.get("model", ""),
        batch=busy,
        glossary=glossary,
        outdir=Path(config.get("outdir") or os.path.dirname(jar)),
        remove_sig=remove_sig,
        use_dict=config.get("use_dict", "1") == "1",
        provider=config.get("provider", "DeepSeek"),
        custom={"url": config.get("custom_url", ""),
                "field": config.get("custom_field", "") or "translation"},
        resume=config.get("resume", "1") == "1",
        workers=workers,
    )
    try:
        runner.run()
    except Canceled:
        _cli_emit("LOG", level="warn", msg="任务已取消")
        _cli_emit("STATUS", msg="已取消")
        _cli_emit("DONE")
        return 130
    except Exception as exc:
        _cli_emit("LOG", level="err", msg="错误：%s" % exc)
        _cli_emit("FAIL", msg=str(exc))
        return 1
    _cli_emit("DONE")
    return 0


if __name__ == "__main__":
    if "--cli" in sys.argv:
        sys.exit(run_cli())
    gui_main()
