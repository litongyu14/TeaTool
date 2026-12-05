#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""teatool 核心逻辑离线自测（不访问网络）。

运行： python tests/test_core.py
"""

import io
import json
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

APP_DIR = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(APP_DIR))

import teatool as T  # noqa: E402

_TMP_ROOT = APP_DIR / ".test-tmp"
_TMP_ROOT.mkdir(exist_ok=True)
_TMP_SEQ = [0]
FAILS = []


def _mkdtemp(prefix):
    _TMP_SEQ[0] += 1
    path = _TMP_ROOT / ("%s%d" % (prefix, _TMP_SEQ[0]))
    path.mkdir(parents=True, exist_ok=True)
    return path


def check(name, cond, detail=""):
    if cond:
        print("  ok   %s" % name)
    else:
        print("  FAIL %s %s" % (name, detail))
        FAILS.append(name)


# ------------------------------------------------------------------ 文本工具
def test_text_helpers():
    print("[helpers]")
    check("needs_translation 英文", T.needs_translation("Hello world"))
    check("needs_translation 中文", not T.needs_translation("你好"))
    check("needs_translation 纯符号", not T.needs_translation("---"))
    check("needs_translation 空", not T.needs_translation("   "))

    src = "Deal %s damage to %1$s and {0} [{name}] §a%02d%%"
    good = "对 {0} 和 %1$s 和 {name} §a%02d%% 造成 %s 伤害"
    check("占位符一致通过", T.protected_ok(src, good),
          str((T.placeholder_stats(src), T.placeholder_stats(good))))
    check("占位符缺失拒绝", not T.protected_ok(src, "造成伤害"))
    check("换行数量不一致拒绝", not T.protected_ok("a\nb", "甲 乙"))
    check("换行一致通过", T.protected_ok("a\nb", "甲\n乙"))
    check("JSON 示例不算占位符", T.protected_ok('Click {"text":"OK"} now',
                                          '点击 {"text":"OK"} 开始'))
    check("非中文译文拒绝", not T.protected_ok("Hello", "Hello"))
    check("终末颜色码 §r 受保护", T.protected_ok("§rDone", "§r完成"))

    check("zh_name en_us", T.zh_name("assets/a/lang/en_us.json") == "assets/a/lang/zh_cn.json")
    check("zh_name en-us", T.zh_name("assets/a/lang/en-us.json") == "assets/a/lang/zh-cn.json")

    check("分批按条数", len(list(T.make_batches(
        [("e", ("k",), "x" * 50, "h"), ("e", ("k2",), "y" * 50, "h2")], 1))) == 2)

    out = {}
    T.fill_missing(out, {"a": 1, "b": {"c": 2}})
    T.fill_missing(out, {"a": 9, "b": {"c": 9, "d": 3}})
    check("fill_missing 只补缺失键", out == {"a": 1, "b": {"c": 2, "d": 3}}, str(out))
    out2 = {"keep": "旧"}
    T.fill_missing(out2, {"keep": "新", "add": "新"}, {"add"})
    check("fill_missing 键过滤", out2 == {"keep": "旧", "add": "新"}, str(out2))

    merged = T.merge_translation({"a": "Apple", "n": 42}, {"a": "苹果", "n": 42})
    check("merge_translation 以原文为准", list(merged) == ["a", "n"], str(merged))
    check("merge_translation 替换为中文", merged.get("a") == "苹果", str(merged))
    merged2 = T.merge_translation({"a": "Apple", "n": 42},
                                  {"a": "苹果", "n": 42, "extra": "额外"})
    check("merge_translation 不新增原文没有的键", list(merged2) == ["a", "n"], str(merged2))
    nested = T.merge_translation({"k": {"s": "Hello", "n": 1}}, {"k": {"s": "你好"}})
    check("merge_translation 嵌套保留", nested == {"k": {"s": "你好", "n": 1}}, str(nested))

    check("解析 ```json``` 包裹",
          T.parse_translations('```json\n{"translations":{"1":"甲"}}\n```', {1}) == {1: "甲"})
    check("MyMemory [原文] 后缀清理", T.strip_source_suffix("Hello", "你好 [Hello]") == "你好")
    check("占位符 {name} 与 %(name)s 区分",
          T.protected_ok("Give %(player)s {count} items", "给 %(player)s {count} 个物品"))


# ------------------------------------------------------------------ 打包
EN_PAYLOAD = {
    "item.minecraft.apple": "Apple",
    "block.keep": "Kept block",
    "tool.tip": "Deals %s damage\\nand heals %d HP",
    "already.zh": "中文",
    "number.value": 42,
}
ZH_OFFICIAL = {"block.keep": "保留方块", "extra.old": "旧键"}


def make_jar(path):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\n")
        zf.writestr("assets/demo/textures/x.png", b"\x89PNG")
        inner = io.BytesIO()
        with zipfile.ZipFile(inner, "w", zipfile.ZIP_DEFLATED) as zin:
            zin.writestr("assets/nest/lang/en_us.json", json.dumps({"nest.key": "Nested text %d"}))
        zf.writestr("META-INF/jarjar/nested.jar", inner.getvalue())
        zf.writestr("assets/demo/lang/en_us.json", json.dumps(EN_PAYLOAD))
        zf.writestr("assets/demo/lang/zh_cn.json", json.dumps(ZH_OFFICIAL))


def produce_output(jar, tmp):
    entries, _ = T.scan_lang_entries(jar)
    src = T.JarSource(jar)
    parsed = {e: json.loads(src.read(e).decode("utf-8-sig")) for e in entries}
    parsed["assets/demo/lang/en_us.json"].update({
        "item.minecraft.apple": "苹果", "tool.tip": "造成 %s 伤害\\n回复 %d 生命"})
    parsed[next(e for e in entries if "!/" in e)]["nest.key"] = "嵌套文本 %d"
    return T.write_jar(jar, parsed, tmp, source=src)


def read_output(out):
    with zipfile.ZipFile(out) as z:
        return {n: z.read(n) for n in z.namelist()}


def test_write_jar():
    print("[write_jar]")
    tmp = _mkdtemp("write-")
    try:
        jar = tmp / "demo-1.0.jar"
        make_jar(jar)
        entries, _ = T.scan_lang_entries(jar)
        check("扫描到 2 个语言文件", len(entries) == 2, str(entries))
        check("扫描到嵌套条目", any("!/" in e for e in entries))
        out = produce_output(jar, tmp)
        check("输出文件存在", out.exists(), str(out))
        files = read_output(out)
        root = json.loads(files["assets/demo/lang/en_us.json"].decode("utf-8"))
        zh = json.loads(files["assets/demo/lang/zh_cn.json"].decode("utf-8"))
        check("保留纹理条目", "assets/demo/textures/x.png" in files)
        check("保留 MANIFEST", "META-INF/MANIFEST.MF" in files)
        check("en_us 已写入译文", root.get("item.minecraft.apple") == "苹果", repr(root))
        check("en_us 保留未翻译条目",
              root.get("already.zh") == "中文" and root.get("number.value") == 42, repr(root))
        check("en_us 保留原文键顺序", list(root) == list(EN_PAYLOAD), repr(list(root)))
        check("zh_cn 原键保留", zh.get("block.keep") == "保留方块", repr(zh))
        # 官方 zh_cn 中原文已不存在的键会被丢弃（文件与 en_us 保持一致）\n        check("zh_cn 丢弃原文已无的旧键", "extra.old" not in zh, repr(zh))
        # zh_cn 的更新需要显式选中该条目（与界面上的语言文件选择一致）
        with zipfile.ZipFile(io.BytesIO(files["META-INF/jarjar/nested.jar"])) as zi:
            inner = {n: zi.read(n) for n in zi.namelist()}
        check("嵌套 jar 已重写",
              json.loads(inner["assets/nest/lang/en_us.json"].decode("utf-8"))["nest.key"]
              == "嵌套文本 %d", str(list(inner)))
        check("嵌套 jar 新增 zh_cn", "assets/nest/lang/zh_cn.json" in inner)
        entries2, _ = T.scan_lang_entries(jar)
        check("原 jar 未被修改", entries2 == entries)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


# ------------------------------------------------------------------ 完整流程（假引擎）
class Recorder(T.Translator):
    def __init__(self, *a, **kw):
        super().__init__(*a, **kw)
        self.logs = []
        self.rows = []
        self.calls = 0

    def log(self, msg, level="info"):
        self.logs.append((level, msg))

    def row(self, entry, path, src, dst, level):
        self.rows.append((entry, path, src, dst, level))

    def call_api(self, items):
        self.calls += 1
        out = {}
        for k, v in items.items():
            translated = (v["t"].replace("Apple", "苹果").replace("Deals", "造成")
                          .replace("damage", "伤害").replace("Nested", "嵌套")
                          .replace("text", "文本"))
            if T.CJK_RE.search(translated):
                out[int(k)] = translated + "（译）"
        return out


def run_with_fake_api(jar, entries, tmp, use_dict=False):
    def fake_api(self, glossary, items):
        return self.call_api(items)

    def fake_vmct(text, timeout=15):
        if text == "Apple":
            return [{"origin_name": "Apple", "trans_name": "苹果",
                     "frequency": "10", "all_mods": "demo"}]
        return []

    orig_api, orig_vmct = T.Translator._api_request, T.vmct_search
    T.Translator._api_request = fake_api
    T.vmct_search = fake_vmct
    try:
        tr = Recorder(jar, entries, key="sk-test", base="http://example.invalid",
                      model="test", batch=10, outdir=tmp, use_dict=use_dict)
        out = tr.run()
    finally:
        T.Translator._api_request = orig_api
        T.vmct_search = orig_vmct
    return tr, out


def test_full_run():
    print("[full run]")
    tmp = _mkdtemp("run-")
    try:
        jar = tmp / "demo-1.0.jar"
        make_jar(jar)
        entries, _ = T.scan_lang_entries(jar)
        tr, out = run_with_fake_api(jar, entries, tmp, use_dict=True)
        files = read_output(out)
        en = json.loads(files["assets/demo/lang/en_us.json"].decode("utf-8"))
        warn_rows = [r for r in tr.rows if r[4] == "warn"]
        check("流程输出 jar", out.exists())
        check("有被翻译的行", any(r[4] == "ok" and r[2] != r[3] for r in tr.rows))
        check("无占位符错误行", not warn_rows, str(warn_rows[:3]))
        check("已有中文条目不被覆盖", en.get("already.zh") == "中文", repr(en))
        check("数字值保持不变", en.get("number.value") == 42, repr(en))
        check("缓存已写入", (tmp / "teatool_cache.json").exists())

        tr2, out2 = run_with_fake_api(jar, entries, tmp)
        check("断点续跑不再调用接口", tr2.calls == 0, "second=%d" % tr2.calls)
        check("续跑同样产出 jar", out2.exists())
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def test_cancel():
    print("[cancel]")
    tmp = _mkdtemp("cancel-")
    try:
        jar = tmp / "demo-1.0.jar"
        make_jar(jar)
        tr = Recorder(jar, ["assets/demo/lang/en_us.json"], key="k",
                      base="http://example.invalid", model="m", batch=10, outdir=tmp,
                      use_dict=False)
        tr.stop()
        try:
            tr.run()
            check("取消抛出 Canceled", False)
        except T.Canceled:
            check("取消抛出 Canceled", True)
        check("取消时不生成 jar", not list(tmp.glob("*-zhcn.jar")))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def test_cli_bad_input():
    print("[cli errors]")
    proc = subprocess.run([sys.executable, str(APP_DIR / "teatool.py"), "--cli"],
                          input=b"jar=C:/nope/x.jar\n", capture_output=True, timeout=60)
    out = proc.stdout.decode("utf-8", "replace")
    check("缺少 jar 时返回失败", proc.returncode == 1 and "FAIL" in out, out[-200:])


def test_cli_protocol():
    print("[cli]")
    tmp = _mkdtemp("cli-")
    try:
        jar = tmp / "demo-1.0.jar"
        make_jar(jar)
        stdin = ("jar=%s\nprovider=免费接口\nmodel=自定义接口\n"
                 "custom_url=http://127.0.0.1:9/{text}\noutdir=%s\nuse_dict=0\n"
                 % (jar.as_posix(), tmp.as_posix()))
        proc = subprocess.run([sys.executable, str(APP_DIR / "teatool.py"), "--cli"],
                              input=stdin.encode("utf-8"), capture_output=True, timeout=180)
        out = proc.stdout.decode("utf-8", "replace")
        err = proc.stderr.decode("utf-8", "replace")
        check("CLI 退出码 0", proc.returncode == 0, err[-400:] + out[-400:])
        check("CLI 输出 STATUS", "STATUS" in out)
        check("CLI 输出 OUTPATH", "OUTPATH" in out)
        check("CLI 输出 DONE", out.strip().splitlines()[-1].startswith("DONE"))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    test_text_helpers()
    test_write_jar()
    test_full_run()
    test_cancel()
    test_cli_bad_input()
    test_cli_protocol()
    print()
    if FAILS:
        print("FAILED: %d" % len(FAILS))
        for name in FAILS:
            print(" - " + name)
        sys.exit(1)
    print("ALL TESTS PASSED")
