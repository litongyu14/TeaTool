#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""teatool —— 通用 Minecraft 模组 jar 汉化工具

流程：
  1. 打开 jar，扫描 assets/*/lang/*.json 语言文件
  2. 调用 DeepSeek API 翻译选中的英文语言文件
  3. 生成 zh-cn.json（按源文件命名规则），并覆盖 en-us.json 的内容
  4. 重新打包输出 xxx-zhcn.jar（原 jar 不动）

仅使用 Python 标准库。API Key 由使用者在界面中自行填写。
"""

import hashlib
import hmac
import io
import json
import os
import queue
import random
import re
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile
from collections import Counter
from pathlib import Path

import tkinter as tk
from tkinter import filedialog, messagebox, ttk

APP_DIR = Path(__file__).resolve().parent
CONFIG_PATH = APP_DIR / "teatool_config.json"
VMCT_API = "https://dict.vmct.top/api/dict/search"
VMCT_MAX_QUERY = 50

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

# 配色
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

SYSTEM_PROMPT = (
    "你是专业的 Minecraft 模组简体中文本地化译者。"
    "用户会提供一个 JSON，格式为 {\"items\": {\"1\": {\"k\": \"键名\", \"t\": \"英文文本\"}}}，"
    "其中 k 是语言文件的键名（仅用于理解上下文），t 是待翻译文本。\n"
    "请输出 JSON：{\"translations\": {\"1\": \"译文\", ...}}，编号与输入一一对应。\n"
    "规则：\n"
    "1. 严格原样保留所有占位符与格式码：%s、%d、%1$s、%(name)s、{0}、§a、§l 等，"
    "不得新增、删除或改动；换行符数量也要保持一致。\n"
    "2. 键名不要翻译，也不要输出。\n"
    "3. 使用简洁、自然的游戏界面用语，术语前后一致；有术语表时优先采用术语表译法。\n"
    "4. 只输出 JSON，不要 markdown 代码块、不要解释。\n"
    "5. 无需翻译的文本（纯符号、专有名词、代码片段）原样返回。"
)

TOKEN_RE = re.compile(
    r"%(?:\d+\$)?[-0-9.]*[A-Za-z%]"                       # %s %d %1$s %02d %%
    r"|%\([A-Za-z_][A-Za-z0-9_]*\)[-0-9.]*[A-Za-z]"       # %(name)s
    r"|\{[^{}]{0,20}\}"                                   # {0} {name}
    r"|§[0-9A-Fa-fK-ORk-or]"                              # § 颜色/格式码
)

CJK_RE = re.compile(r"[\u3400-\u9fff]")


class Canceled(Exception):
    pass


def sha1(text):
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


def needs_translation(text):
    if not text or not text.strip():
        return False
    if CJK_RE.search(text):
        return False
    return bool(re.search(r"[A-Za-z]", text))


def placeholder_stats(text):
    return Counter(TOKEN_RE.findall(text)), text.count("\n")


def protected_ok(src, dst):
    if not dst or not dst.strip():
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


def posix_base(name):
    return name.rsplit("/", 1)[-1]


def is_lang_entry(name):
    return (name.startswith("assets/") and "/lang/" in name
            and name.lower().endswith(".json")
            and not posix_base(name).lower().startswith("zh"))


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


def read_entry(zf, entry):
    """读取语言文件内容，支持 jar!/inner 形式（可多层嵌套）。"""
    if "!/" in entry:
        outer, rest = entry.split("!/", 1)
        with zipfile.ZipFile(io.BytesIO(zf.read(outer))) as inner:
            return read_entry(inner, rest)
    return zf.read(entry)


def entry_exists(zf, entry):
    if "!/" in entry:
        outer, rest = entry.split("!/", 1)
        try:
            with zipfile.ZipFile(io.BytesIO(zf.read(outer))) as inner:
                return entry_exists(inner, rest)
        except Exception:
            return False
    return entry in zf.namelist()


def modid_of(entry):
    path = entry.split("!/")[-1]
    parts = path.split("/")
    if len(parts) >= 3 and parts[0] == "assets":
        return parts[1]
    return posix_base(path)


def zh_name(entry):
    """按源文件命名规则生成中文文件名：en-us->zh-cn, en_us->zh_cn。"""
    folder, _, base = entry.rpartition("/")
    low = base.lower()
    if low == "en_us.json":
        new = "zh_cn.json"
    else:
        new = "zh-cn.json"
    return (folder + "/" + new) if folder else new


def unique_path(folder, name):
    target = folder / name
    if not target.exists():
        return target
    stem, ext = os.path.splitext(name)
    i = 1
    while True:
        cand = folder / ("%s(%d)%s" % (stem, i, ext))
        if not cand.exists():
            return cand
        i += 1


def norm_text(value):
    return re.sub(r"\s+", " ", str(value).strip()).casefold()


def vmct_search(text, timeout=20):
    """查询 dict.vmct.top 词典，返回结果列表。"""
    params = urllib.parse.urlencode({
        "q": text, "page": "1", "mode": "en2zh", "source": "extended", "v": "0",
    })
    req = urllib.request.Request(
        VMCT_API + "?" + params,
        headers={"Accept": "application/json", "User-Agent": "teatool/1.0"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    results = data.get("results", [])
    return results if isinstance(results, list) else []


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
        try:
            freq = int(item.get("frequency", 0) or 0)
        except Exception:
            freq = 0
        return (mod_hit, freq)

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
        try:
            freq = int(item.get("frequency", 0) or 0)
        except Exception:
            freq = 0
        pairs.append((origin, trans, freq))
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


def mymemory_translate(text, timeout=20):
    """MyMemory 免费翻译接口（无需 Key，匿名每日额度有限）。"""
    params = {"q": text, "langpair": "en|zh-CN"}
    email = os.environ.get("MYMEMORY_EMAIL", "").strip()
    if email:
        params["de"] = email
    req = urllib.request.Request(
        "https://api.mymemory.translated.net/get?" + urllib.parse.urlencode(params),
        headers={"Accept": "application/json", "User-Agent": "teatool/1.0"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    translated = str((data.get("responseData") or {}).get("translatedText", "")).strip()
    try:
        status = int(data.get("responseStatus") or 200)
    except Exception:
        status = 200
    return translated, status


def google_translate(text, timeout=6):
    """Google 免费 gtx 接口（无需 Key；部分地区不可访问）。"""
    params = {
        "client": "gtx", "sl": "en", "tl": "zh-CN", "dt": "t", "q": text,
    }
    req = urllib.request.Request(
        "https://translate.googleapis.com/translate_a/single?" + urllib.parse.urlencode(params),
        headers={"User-Agent": "Mozilla/5.0"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    parts = []
    for seg in data[0] if isinstance(data, list) and data else []:
        if isinstance(seg, list) and seg and seg[0]:
            parts.append(seg[0])
    return "".join(parts).strip()


def strip_source_suffix(src, dst):
    """MyMemory 无匹配时会在译文后追加 [原文]，这里去掉。"""
    match = re.match(r"^(.*?)\s*\[([^\]]*)\]\s*$", dst or "")
    if match:
        inner = norm_text(match.group(2))
        if inner and inner in norm_text(src):
            return match.group(1).strip()
    return dst


class QuotaError(Exception):
    pass


def mymemory_engine(text):
    trans, status = mymemory_translate(text)
    if trans:
        trans = strip_source_suffix(text, trans)
    if status >= 400 or "MYMEMORY WARNING" in (trans or "").upper():
        raise QuotaError("MyMemory 每日免费额度已用尽")
    return trans


def lingva_translate(text, timeout=6):
    last = None
    for host in ("lingva.ml", "lingva.garudalinux.org"):
        try:
            url = "https://%s/api/v1/en/zh/%s" % (host, urllib.parse.quote(text))
            req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                data = json.loads(resp.read().decode("utf-8"))
            trans = str(data.get("translation") or "").strip()
            if trans:
                return trans
        except Exception as exc:
            last = exc
    raise RuntimeError("Lingva 不可用：%s" % last)


def simplytranslate(text, timeout=8):
    params = urllib.parse.urlencode({
        "engine": "google", "from": "en", "to": "zh-CN", "text": text,
    })
    req = urllib.request.Request(
        "https://simplytranslate.org/api/translate/?" + params,
        headers={"User-Agent": "Mozilla/5.0", "Accept": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    trans = str(data.get("translated-text") or data.get("translated_text") or "").strip()
    if not trans:
        raise RuntimeError("SimplyTranslate 返回为空")
    return trans


def custom_translate(text, url_template, field="translation", timeout=15):
    url = url_template.replace("{text}", urllib.parse.quote(text))
    req = urllib.request.Request(url, headers={
        "User-Agent": "Mozilla/5.0", "Accept": "application/json",
    })
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    value = data
    for part in (field or "translation").split("."):
        if part == "":
            continue
        if isinstance(value, list):
            value = value[int(part)]
        elif isinstance(value, dict):
            value = value[part]
        else:
            raise RuntimeError("响应字段路径不正确")
    return str(value).strip()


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
    req = urllib.request.Request("https://fanyi-api.baidu.com/api/trans/vip/translate",
                                 data=body, headers={"Content-Type": "application/x-www-form-urlencoded"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    if data.get("error_code"):
        raise RuntimeError("百度翻译错误 %s：%s" % (data.get("error_code"), data.get("error_msg")))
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
    req = urllib.request.Request("https://openapi.youdao.com/api", data=body,
                                 headers={"Content-Type": "application/x-www-form-urlencoded"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    if str(data.get("errorCode", "0")) != "0":
        raise RuntimeError("有道翻译错误 %s" % data.get("errorCode"))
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
    req = urllib.request.Request("https://%s/" % host, data=payload.encode("utf-8"), headers={
        "Authorization": authorization, "Content-Type": content_type,
        "X-TC-Action": action, "X-TC-Version": version,
        "X-TC-Timestamp": str(timestamp), "X-TC-Region": region,
    })
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    result = data.get("Response") or {}
    if result.get("Error"):
        raise RuntimeError("腾讯云翻译错误：%s" % result["Error"].get("Message"))
    return str(result.get("TargetText") or "").strip()


def make_batches(todo, max_items, max_chars=6000):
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


class App(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("teatool · MC 模组 jar 汉化器（DeepSeek / 千问 / Kimi / 元宝 / 免费）")
        self.geometry("1100x870")
        self.minsize(960, 740)
        self.configure(bg=BG)
        self.columnconfigure(0, weight=1)
        self.rowconfigure(1, weight=1)

        self.q = queue.Queue()
        self.lang_entries = []
        self.cancel_event = threading.Event()
        self.running = False

        self.var_jar = tk.StringVar()
        self.var_key = tk.StringVar()
        self.var_remember = tk.BooleanVar(value=True)
        self.var_model = tk.StringVar(value="deepseek-chat")
        self.var_base = tk.StringVar(value="https://api.deepseek.com")
        self.var_batch = tk.IntVar(value=100)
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
        self.after(100, self._poll)
        self.protocol("WM_DELETE_WINDOW", self._on_close)

        env_name = PROVIDERS.get(self.var_provider.get(), {}).get("env", "")
        if not self.var_key.get().strip() and env_name and os.environ.get(env_name):
            self.log("检测到环境变量 %s：API Key 留空时将直接使用它。" % env_name)
        self.log("API Key 不会被内置，请在此窗口填写；勾选“记住”可保存到本机配置。")

    # ---------------- 样式 ----------------
    def _setup_style(self):
        style = ttk.Style(self)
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
        self.option_add("*TCombobox*Listbox.font", ("Microsoft YaHei UI", 9))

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
        # 顶部标题栏
        header = tk.Frame(self, bg=HEADER)
        header.grid(row=0, column=0, sticky="ew")
        header.columnconfigure(0, weight=1)
        tk.Label(header, text="teatool", bg=HEADER, fg="#ffffff",
                 font=("Segoe UI", 20, "bold")).grid(row=0, column=0, sticky="w", padx=16, pady=(12, 0))
        tk.Label(header, text="Minecraft 模组 jar 汉化器 · DeepSeek / 千问 / Kimi / 元宝 / 免费接口",
                 bg=HEADER, fg="#9fb3d9", font=("Microsoft YaHei UI", 9)).grid(
            row=1, column=0, sticky="w", padx=16, pady=(0, 12))
        tk.Label(header, text="  本地运行 · API Key 不内置  ", bg="#24365c", fg="#c7d4ee",
                 font=("Microsoft YaHei UI", 8)).grid(row=0, column=1, rowspan=2, sticky="e", padx=16)

        body = ttk.Frame(self)
        body.grid(row=1, column=0, sticky="nsew", padx=12, pady=(10, 6))
        body.columnconfigure(0, weight=5, uniform="cols")
        body.columnconfigure(1, weight=6, uniform="cols")
        body.rowconfigure(0, weight=1)

        left = ttk.Frame(body)
        left.grid(row=0, column=0, sticky="nsew", padx=(0, 10))
        left.columnconfigure(0, weight=1)

        # 卡片 1：文件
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

        # 卡片 2：输出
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

        # 卡片 3：接口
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
        ttk.Checkbutton(c3, text="使用 VMCT 词典（dict.vmct.top）作术语参考",
                        style="Card.TCheckbutton",
                        variable=self.var_use_dict).grid(
            row=4, column=0, columnspan=4, sticky="w", pady=(8, 0))
        ttk.Label(c3, text="精确命中直接采用，其余作为术语提示；结果会缓存，首次查询较慢。",
                  foreground=MUTED).grid(row=5, column=0, columnspan=4, sticky="w", pady=(4, 0))
        self.api_hint = ttk.Label(c3, textvariable=self.var_api_hint, foreground=MUTED)
        self.api_hint.grid(row=6, column=0, columnspan=4, sticky="w", pady=(8, 0))

        self.custom_frame = ttk.Frame(c3, style="Card.TFrame")
        self.custom_frame.grid(row=7, column=0, columnspan=4, sticky="ew", pady=(6, 0))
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

        # 右侧：统计 + 标签页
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

        # 操作栏
        bar = tk.Frame(self, bg=BG)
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

        # 状态栏
        status_bar = tk.Frame(self, bg="#e4e9f5")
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
            os.startfile(folder)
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
            with zipfile.ZipFile(jar) as zf:
                candidates = [n for n in zf.namelist() if is_lang_entry(n)]
                nested = nested_lang_entries(zf)
                candidates.extend(nested)
        except Exception as exc:
            messagebox.showerror("错误", "无法打开 jar：\n%s" % exc)
            return
        self.lang_entries = candidates
        for n in candidates:
            self.lang_list.insert("end", n)
        for i, n in enumerate(candidates):
            if posix_base(n).lower() in ("en-us.json", "en_us.json"):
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
        self.var_batch.set(int(cfg.get("batch_size", 100)))
        self.var_glossary.set(cfg.get("glossary_file", ""))
        self.var_use_dict.set(bool(cfg.get("use_dict", True)))
        self.var_free_url.set(cfg.get("free_url", ""))
        self.var_free_field.set(cfg.get("free_field", "translation"))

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
            # 旧版单接口配置迁移到 DeepSeek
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
                    self.tree.insert("", "end", values=(file_name, key, src, dst),
                                     tags=("warn",) if level == "warn" else ())
                elif kind == "status":
                    self.var_status.set(msg[1])
                elif kind == "outpath":
                    self.btn_open.configure(state="normal")
                elif kind == "done":
                    self._set_running(False)
        except queue.Empty:
            pass
        self.after(100, self._poll)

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
        if is_free:
            key = ""
            model = self.var_model.get().strip() or pcfg["models"][0]
            base = ""
        else:
            key = self.var_key.get().strip() or (os.environ.get(env_name, "").strip() if env_name else "")
            if not key:
                hint = "（或设置环境变量 %s）" % env_name if env_name else ""
                messagebox.showwarning("提示", "请填写 %s 的 API Key%s。" % (provider, hint))
                return
            model = self.var_model.get().strip() or pcfg["models"][0]
            base = self.var_base.get().strip() or pcfg.get("base", "")
        custom = {
            "url": self.var_free_url.get().strip(),
            "field": self.var_free_field.get().strip() or "translation",
        }
        if is_free and model == "自定义接口":
            if not custom["url"] or "{text}" not in custom["url"]:
                messagebox.showwarning("提示", "自定义接口需要在 URL 模板中包含 {text} 占位符。")
                return
        try:
            batch = max(1, int(self.var_batch.get()))
        except Exception:
            batch = 100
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
                for line in Path(gpath).read_text(encoding="utf-8-sig").splitlines():
                    line = line.strip()
                    if not line or line.startswith("#") or "=" not in line:
                        continue
                    a, b = line.split("=", 1)
                    if a.strip() and b.strip():
                        glossary[a.strip()] = b.strip()
            except Exception as exc:
                messagebox.showerror("错误", "术语表读取失败：%s" % exc)
                return

        remove_sig = set()
        try:
            with zipfile.ZipFile(jar) as zf:
                sig = [
                    n for n in zf.namelist()
                    if n.startswith("META-INF/") and n.upper().endswith((".SF", ".RSA", ".DSA", ".EC"))
                ]
        except Exception:
            sig = []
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
                use_dict, provider, custom)
        threading.Thread(target=self._worker, args=args, daemon=True).start()

    def _cancel(self):
        if self.running:
            self.cancel_event.set()
            self.log("已请求取消，将在当前批次结束后停止……", "warn")

    def _on_close(self):
        if self.running:
            if not messagebox.askyesno("退出", "任务仍在运行，确定要退出吗？"):
                return
            self.cancel_event.set()
        self.destroy()

    # ---------------- 后台任务 ----------------
    def _worker(self, jar, entries, key, base, model, batch, glossary, outdir, remove_sig,
                use_dict, provider="DeepSeek", custom=None):
        try:
            self._run(jar, entries, key, base, model, batch, glossary, outdir, remove_sig,
                      use_dict, provider, custom)
        except Canceled:
            self.log("任务已取消。", "warn")
            self.q.put(("status", "已取消"))
        except Exception as exc:
            self.log("错误：%s" % exc, "err")
            self.q.put(("status", "出错：%s" % exc))
        finally:
            self.q.put(("done",))

    def _emit_row(self, entry, path, src, dst, level):
        key = ".".join(str(p) for p in path)
        self.q.put(("row", modid_of(entry), key, src, dst, level))

    def _run(self, jar, entries, key, base, model, batch, glossary, outdir, remove_sig,
             use_dict=True, provider="DeepSeek", custom=None):
        self.q.put(("status", "解析语言文件…"))
        # 1. 解析语言文件（同时读取 jar 内已有的中文翻译）
        parsed = {}
        existing_zh = {}
        with zipfile.ZipFile(jar) as zf:
            for entry in entries:
                try:
                    raw = read_entry(zf, entry).decode("utf-8-sig")
                    parsed[entry] = json.loads(raw)
                except Exception as exc:
                    self.log("跳过 %s：JSON 解析失败（%s）" % (entry, exc), "warn")
            for entry in parsed:
                target = zh_name(entry)
                if entry_exists(zf, target):
                    try:
                        existing_zh[entry] = json.loads(read_entry(zf, target).decode("utf-8-sig"))
                    except Exception:
                        existing_zh[entry] = None

        if not parsed:
            self.log("没有可处理的语言文件。", "err")
            self.q.put(("status", "没有可处理的语言文件"))
            return

        # 沿用 jar 内已有中文，避免覆盖官方翻译
        reused = 0
        for entry, data in parsed.items():
            old = existing_zh.get(entry)
            if not isinstance(old, dict):
                continue
            for path, text in iter_strings(data):
                if not needs_translation(text):
                    continue
                value = get_path(old, path)
                if isinstance(value, str) and value.strip():
                    set_path(data, path, value)
                    reused += 1
                    self._emit_row(entry, path, text, value, "ok")
        if reused:
            self.log("沿用 jar 内已有中文：%d 条（保留官方翻译，仅补缺失项）" % reused, "ok")

        jobs = []
        for entry, data in parsed.items():
            for path, text in iter_strings(data):
                if needs_translation(text):
                    jobs.append((entry, path, text))
        self.log("待翻译条目：%d 条" % len(jobs))
        self.q.put(("stats", {"todo": len(jobs), "cached": 0, "done": 0, "fail": 0}))
        if not jobs:
            self.log("所有条目均已有中文，直接打包。", "warn")

        cache_path = outdir / "teatool_cache.json"
        cache = read_json_file(cache_path, {})
        if not isinstance(cache, dict):
            cache = {}

        todo = []
        hit = 0
        filled = {}
        for entry, path, text in jobs:
            h = sha1(text)
            if h in cache:
                set_path(parsed[entry], path, cache[h])
                hit += 1
                filled.setdefault(entry, []).append((path, cache[h]))
                self._emit_row(entry, path, text, cache[h], "ok")
            else:
                todo.append((entry, path, text, h))
        self.log("缓存命中：%d 条；需调用 API：%d 条" % (hit, len(todo)))
        self.q.put(("stats", {"cached": hit}))

        # 2. 分批翻译（可选 VMCT 词典术语参考）
        self.q.put(("status", "调用 %s 翻译…" % provider))
        dict_cache_path = outdir / "teatool_vmct_cache.json"
        dict_cache = read_json_file(dict_cache_path, {}) if use_dict else {}
        if not isinstance(dict_cache, dict):
            dict_cache = {}
        mod_hint = os.path.basename(jar).split("-")[0].lower()
        dict_hit = 0
        dict_miss = 0
        total = len(todo)
        done = 0
        accepted = 0
        failed = 0
        for chunk in make_batches(todo, batch):
            if self.cancel_event.is_set():
                save_cache(cache_path, cache)
                raise Canceled()

            vocab = {}
            if use_dict:
                vocab, miss = self._dict_lookup(chunk, dict_cache, mod_hint)
                dict_miss += miss
                save_cache(dict_cache_path, dict_cache)

            direct = {}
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

            llm_trans = {}
            if llm_jobs:
                if PROVIDERS.get(provider, {}).get("free"):
                    mapping = self._free_translate(llm_jobs, model, custom)
                elif PROVIDERS.get(provider, {}).get("custom_api"):
                    mapping = self._official_translate(provider, key, llm_jobs)
                else:
                    batch_glossary = merge_glossary(glossary, hint_pairs)
                    items = {}
                    for i, (_, path, text, _) in enumerate(llm_jobs, start=1):
                        items[str(i)] = {"k": ".".join(str(p) for p in path), "t": text}
                    mapping = self._translate_chunk(key, base, model, batch_glossary, items)
                for i, job in enumerate(llm_jobs, start=1):
                    if i in mapping:
                        llm_trans[job[3]] = mapping[i]

            for entry, path, text, h in chunk:
                trans = direct.get(h)
                if trans is None:
                    trans = llm_trans.get(h)
                if trans is not None and protected_ok(text, trans):
                    set_path(parsed[entry], path, trans)
                    cache[h] = trans
                    filled.setdefault(entry, []).append((path, trans))
                    accepted += 1
                    if h in direct:
                        dict_hit += 1
                    self._emit_row(entry, path, text, trans, "ok")
                else:
                    failed += 1
                    self.log("保留原文（未获译文或占位符不一致）：%s" % text[:60], "warn")
                    self._emit_row(entry, path, text, text, "warn")
            done += len(chunk)
            self.q.put(("progress", done, total))
            self.q.put(("stats", {"done": accepted, "fail": failed}))
            save_cache(cache_path, cache)

        if use_dict:
            self.log("VMCT 词典精确采用 %d 条，查询失败 %d 条。" % (dict_hit, dict_miss),
                     "ok" if dict_miss == 0 else "warn")

        # 3. 重新打包
        self.log("翻译完成（失败/保留原文 %d 条），开始打包……" % failed,
                 "ok" if failed == 0 else "warn")
        self.q.put(("status", "重新打包…"))
        out_path = self._write_jar(jar, parsed, outdir, remove_sig, filled)
        self.q.put(("outpath", str(out_path)))
        self.log("已输出：%s" % out_path, "ok")
        self.log("缓存文件：%s" % cache_path)
        self.log("完成。", "ok")
        self.q.put(("status", "完成 · 输出 %s" % out_path.name))

    # ---------------- 免费 / 官方免费额度接口 ----------------
    def _free_engines(self, model, custom):
        engines = [
            ("MyMemory", mymemory_engine),
            ("Google", google_translate),
            ("Lingva", lingva_translate),
            ("SimplyTranslate", simplytranslate),
        ]
        custom_engine = None
        url = (custom or {}).get("url", "")
        if url and "{text}" in url:
            field = (custom or {}).get("field") or "translation"
            custom_engine = ("自定义接口",
                             lambda text, u=url, f=field: custom_translate(text, u, f))
        if model.startswith("自定义"):
            return [custom_engine] if custom_engine else []
        if model.startswith("自动"):
            return ([custom_engine] if custom_engine else []) + engines
        for engine in engines + ([custom_engine] if custom_engine else []):
            if engine and engine[0] == model:
                return [engine]
        return engines

    def _free_translate(self, jobs, model="", custom=None):
        engines = self._free_engines(model, custom or {})
        if not engines:
            self.log("未配置可用的免费引擎，已跳过翻译。", "warn")
            return {}
        out = {}
        dead = set()
        total = len(jobs)
        for i, (_, _, text, _) in enumerate(jobs, start=1):
            if self.cancel_event.is_set():
                raise Canceled()
            self.q.put(("status", "免费接口翻译：%d / %d" % (i, total)))
            trans = None
            for name, func in engines:
                if name in dead:
                    continue
                try:
                    cand = func(text)
                except QuotaError as exc:
                    dead.add(name)
                    self.log("%s：%s，已停用该引擎。" % (name, exc), "warn")
                    continue
                except Exception:
                    continue
                if cand and protected_ok(text, cand) and CJK_RE.search(cand):
                    trans = cand
                    break
            if trans:
                out[i] = trans
            time.sleep(0.15)
        return out

    def _official_translate(self, provider, key, jobs):
        kind = PROVIDERS[provider]["custom_api"]
        creds = split_credentials(key)
        if not creds:
            self.log("%s 的 Key 格式不正确（需要 ID:密钥）。" % provider, "err")
            return {}
        if kind == "baidu":
            func = lambda text: baidu_translate(text, creds[0], creds[1])
        elif kind == "youdao":
            func = lambda text: youdao_translate(text, creds[0], creds[1])
        else:
            func = lambda text: tencent_translate(text, creds[0], creds[1])
        out = {}
        failures = 0
        total = len(jobs)
        for i, (_, _, text, _) in enumerate(jobs, start=1):
            if self.cancel_event.is_set():
                raise Canceled()
            self.q.put(("status", "%s 翻译：%d / %d" % (provider, i, total)))
            try:
                trans = func(text)
                if trans and protected_ok(text, trans) and CJK_RE.search(trans):
                    out[i] = trans
                else:
                    failures += 1
            except Exception as exc:
                failures += 1
                if failures <= 5:
                    self.log("%s 翻译失败：%s" % (provider, exc), "err")
            time.sleep(0.12)
        return out

    # ---------------- VMCT 词典 ----------------
    def _dict_lookup(self, chunk, dict_cache, mod_hint):
        """逐条查询词典；返回 {文本哈希: {"exact": 译文, "hints": [[原词, 译词], ...]}}。"""
        info = {}
        missed = 0
        eligible = [
            (i, job) for i, job in enumerate(chunk, start=1)
            if len(job[2].strip()) <= VMCT_MAX_QUERY
        ]
        for n, (_, job) in enumerate(eligible, start=1):
            if self.cancel_event.is_set():
                raise Canceled()
            text = job[2]
            h = job[3]
            cached = dict_cache.get(h)
            if cached is None:
                self.q.put(("status", "查询 VMCT 词典：%d / %d" % (n, len(eligible))))
                results = None
                for attempt in range(2):
                    try:
                        results = vmct_search(text)
                        break
                    except Exception:
                        if attempt == 0:
                            time.sleep(0.5)
                if results is None:
                    missed += 1
                    cached = None
                else:
                    exact = pick_exact(text, results, mod_hint) or ""
                    hints = [[o, t] for o, t in collect_hints(text, results)]
                    cached = {"exact": exact, "hints": hints}
                    dict_cache[h] = cached
                time.sleep(0.15)
            if cached:
                info[h] = cached
        return info, missed

    # ---------------- API ----------------
    def _translate_chunk(self, key, base, model, glossary, items):
        try:
            return self._api_request(key, base, model, glossary, items)
        except Canceled:
            raise
        except Exception as exc:
            self.log("整批失败：%s；改为逐条重试。" % exc, "warn")
            merged = {}
            for item_id, item in items.items():
                if self.cancel_event.is_set():
                    raise Canceled()
                try:
                    merged.update(self._api_request(key, base, model, glossary, {item_id: item}))
                except Canceled:
                    raise
                except Exception as exc2:
                    self.log("条目 %s 翻译失败：%s" % (item_id, exc2), "err")
            return merged

    def _api_request(self, key, base, model, glossary, items):
        url = base.rstrip("/") + "/chat/completions"
        payload_obj = {"items": items}
        if glossary:
            payload_obj = {"glossary": glossary, "items": items}
        payload = {
            "model": model,
            "messages": [
                {"role": "system", "content": SYSTEM_PROMPT},
                {"role": "user", "content": json.dumps(payload_obj, ensure_ascii=False)},
            ],
            "temperature": 0.2,
            "response_format": {"type": "json_object"},
            "stream": False,
        }
        headers = {
            "Content-Type": "application/json",
            "Authorization": "Bearer " + key,
        }
        expected = set(range(1, len(items) + 1))
        last_err = None
        dropped_params = False
        for attempt in range(4):
            if self.cancel_event.is_set():
                raise Canceled()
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
                if exc.code in (401, 402, 403):
                    raise RuntimeError("鉴权或余额问题：" + last_err)
                low = detail.lower()
                if exc.code == 400 and not dropped_params and any(
                        mark in low for mark in ("response_format", "json_object", "json mode", "temperature")):
                    # 部分模型不支持 JSON 模式或自定义温度，去掉后重试
                    payload.pop("response_format", None)
                    payload.pop("temperature", None)
                    dropped_params = True
                    self.log("服务商不支持 response_format/temperature，已自动降级重试。", "warn")
                    continue
            except Exception as exc:
                last_err = str(exc)
            time.sleep(1.5 * (attempt + 1))
        raise RuntimeError("请求失败：" + str(last_err))

    # ---------------- 打包 ----------------
    def _write_jar(self, jar, parsed, outdir, remove_sig, filled=None):
        stem, ext = os.path.splitext(os.path.basename(jar))
        out_path = unique_path(outdir, "%s-zhcn%s" % (stem, ext))
        tmp_path = Path(str(out_path) + ".tmp")
        filled = filled or {}

        changes = {
            entry: json.dumps(data, ensure_ascii=False, indent=2).encode("utf-8")
            for entry, data in parsed.items()
        }
        counts = {entry: len(items) for entry, items in filled.items()}
        merged_zh = {}
        with zipfile.ZipFile(jar) as zf:
            for entry, items in filled.items():
                target = zh_name(entry)
                if not items or not entry_exists(zf, target):
                    continue
                try:
                    base_obj = json.loads(read_entry(zf, target).decode("utf-8-sig"))
                except Exception:
                    continue
                for path, trans in items:
                    try:
                        set_path(base_obj, path, trans)
                    except Exception:
                        pass
                merged_zh[target] = json.dumps(base_obj, ensure_ascii=False, indent=2).encode("utf-8")

        try:
            with zipfile.ZipFile(jar) as zin:
                buf = self._rewrite_zip(zin, "", changes, merged_zh, counts, remove_sig)
            tmp_path.write_bytes(buf.getvalue())
            os.replace(tmp_path, out_path)
        finally:
            if tmp_path.exists():
                try:
                    tmp_path.unlink()
                except OSError:
                    pass
        return out_path

    def _rewrite_zip(self, zin, prefix, changes, merged_zh, counts, remove_sig):
        """递归重写 zip（含嵌套 jar），changes/merged_zh 均使用 outer!/inner 虚拟路径。"""
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as zout:
            existing = set(zin.namelist())
            for info in zin.infolist():
                name = info.filename
                full = prefix + name
                if prefix == "" and name in remove_sig:
                    self.log("删除签名文件：%s" % name, "warn")
                    continue
                if name.lower().endswith(".jar"):
                    has_changes = any(k.startswith(full + "!/") for k in changes)
                    has_zh = any(k.startswith(full + "!/") for k in merged_zh)
                    if has_changes or has_zh:
                        with zipfile.ZipFile(io.BytesIO(zin.read(name))) as zinner:
                            inner_buf = self._rewrite_zip(
                                zinner, full + "!/", changes, merged_zh, counts, set())
                        zout.writestr(info, inner_buf.getvalue())
                        continue
                if full in changes:
                    zout.writestr(info, changes[full])
                    target = zh_name(name)
                    if target not in existing:
                        new_info = zipfile.ZipInfo(target, date_time=time.localtime()[:6])
                        new_info.compress_type = info.compress_type
                        zout.writestr(new_info, changes[full])
                        existing.add(target)
                        self.log("新增：%s%s（已覆盖 %s 的内容）" % (prefix, target, full), "ok")
                    else:
                        self.log("保留已有 %s%s，并补入 %d 条新译文。"
                                 % (prefix, target, counts.get(full, 0)), "ok")
                elif full in merged_zh:
                    zout.writestr(info, merged_zh[full])
                else:
                    zout.writestr(info, zin.read(name))
        return buf


def save_cache(path, cache):
    try:
        write_json_file(path, cache)
    except Exception:
        pass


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


# ---------------- 命令行模式（供 Java 界面调用） ----------------
def _cli_emit(kind, **fields):
    parts = [kind]
    for key, value in fields.items():
        parts.append("%s=%s" % (key, urllib.parse.quote(str(value), safe="")))
    sys.stdout.write("\t".join(parts) + "\n")
    sys.stdout.flush()


class _StdoutQueue:
    """把界面队列消息转成制表符分隔的 stdout 协议行。"""

    def put(self, msg):
        kind = msg[0]
        if kind == "log":
            _cli_emit("LOG", level=msg[1], msg=msg[2])
        elif kind == "status":
            _cli_emit("STATUS", msg=msg[1])
        elif kind == "stats":
            _cli_emit("STATS", **msg[1])
        elif kind == "progress":
            _cli_emit("PROGRESS", done=msg[1], total=msg[2])
        elif kind == "row":
            _cli_emit("ROW", file=msg[1], key=msg[2], src=msg[3], dst=msg[4], flag=msg[5])
        elif kind == "outpath":
            _cli_emit("OUTPATH", path=msg[1])
        elif kind == "done":
            _cli_emit("DONE")

    def empty(self):
        return True


class CliRunner:
    """无界面运行器：复用 App 的翻译/打包逻辑，仅替换日志输出。"""

    def __init__(self):
        self.q = _StdoutQueue()
        self.cancel_event = threading.Event()

    def log(self, msg, level="info"):
        self.q.put(("log", level, msg))

    def _worker(self, *args):
        return App._worker(self, *args)

    def _run(self, *args):
        return App._run(self, *args)

    def _write_jar(self, *args):
        return App._write_jar(self, *args)

    def _rewrite_zip(self, *args):
        return App._rewrite_zip(self, *args)

    def _emit_row(self, *args):
        return App._emit_row(self, *args)

    def _free_engines(self, *args):
        return App._free_engines(self, *args)

    def _free_translate(self, *args):
        return App._free_translate(self, *args)

    def _official_translate(self, *args):
        return App._official_translate(self, *args)

    def _dict_lookup(self, *args):
        return App._dict_lookup(self, *args)

    def _translate_chunk(self, *args):
        return App._translate_chunk(self, *args)

    def _api_request(self, *args):
        return App._api_request(self, *args)


def cli_main():
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    config = {"entry": []}
    for raw in sys.stdin:
        line = raw.strip("\r\n")
        if not line:
            continue
        key, _, value = line.partition("=")
        value = urllib.parse.unquote_plus(value)
        if key == "entry":
            config["entry"].append(value)
        elif key:
            config[key] = value

    glossary = {}
    glossary_path = config.get("glossary", "").strip()
    if glossary_path:
        try:
            text = Path(glossary_path).read_text(encoding="utf-8-sig")
            for line in text.splitlines():
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                src, dst = line.split("=", 1)
                if src.strip() and dst.strip():
                    glossary[src.strip()] = dst.strip()
        except Exception as exc:
            _cli_emit("LOG", level="err", msg="术语表读取失败：%s" % exc)
            _cli_emit("FAIL", msg="术语表读取失败")
            return 1

    runner = CliRunner()
    remove_sig = set()
    if config.get("remove_sig") == "1":
        try:
            with zipfile.ZipFile(config.get("jar", "")) as zf:
                for name in zf.namelist():
                    if name.startswith("META-INF/") and name.upper().endswith((".SF", ".RSA", ".DSA")):
                        remove_sig.add(name)
        except Exception:
            remove_sig = set()
    try:
        runner._worker(
            config.get("jar", ""),
            config.get("entry", []),
            config.get("key", ""),
            config.get("base", ""),
            config.get("model", ""),
            int(config.get("batch") or 100),
            glossary,
            Path(config.get("outdir") or "."),
            remove_sig,
            config.get("use_dict", "1") == "1",
            config.get("provider", "DeepSeek"),
            {
                "url": config.get("custom_url", ""),
                "field": config.get("custom_field", "") or "translation",
            },
        )
    except Exception as exc:
        _cli_emit("FAIL", msg=str(exc))
        return 1
    return 0


if __name__ == "__main__":
    if "--cli" in sys.argv:
        sys.exit(cli_main())
    App().mainloop()
