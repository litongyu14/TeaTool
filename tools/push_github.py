#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 TeaTool 源码推送到 GitHub（不需要安装 Git）。

用法：
    set GITHUB_TOKEN=ghp_xxx 或 gh_xxx        （Windows；Linux/macOS 用 export）
    python tools/push_github.py --user 你的用户名 --create --push

    # 已有仓库时：
    python tools/push_github.py --repo https://github.com/you/teatool --push

选项：
    --user       GitHub 用户名（创建仓库时必填）
    --name       仓库名，默认 teatool
    --repo       已有仓库地址，例如 https://github.com/you/teatool
    --private    创建私有仓库
    --branch     分支名，默认 main
    --message    提交说明
    --max-mb     单文件大小上限（默认 95），超过会拒绝推送
    --push       真正执行推送（不加则只做演练检查）
"""

import argparse
import base64
import fnmatch
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
API = "https://api.github.com"

# 与 .gitignore 保持一致：这些文件绝不推送
NEVER_SEND = [
    "teatool_config.json", "teatool_java.properties",
    "teatool_cache.json", "teatool_vmct_cache.json",
    "*.tmp", "hs_err_pid*.log",
]
NEVER_DIRS = [".git", "dist", "java-build", ".test-tmp", "__pycache__"]


def api(method, path, token, payload=None, raw=False):
    url = path if path.startswith("http") else API + path
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib.request.Request(url, data=data, method=method, headers={
        "Authorization": "Bearer " + token,
        "Accept": "application/vnd.github+json",
        "User-Agent": "teatool-publisher",
        "Content-Type": "application/json",
    })
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            body = resp.read().decode("utf-8")
            return (resp.status, body if raw else (json.loads(body) if body else {}))
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", "ignore")
        raise SystemExit("GitHub API %s %s 失败（HTTP %s）：%s" % (method, url, exc.code, detail))


def collect_files():
    files = []
    skipped = []
    for base, dirs, names in os.walk(ROOT):
        rel_dir = os.path.relpath(base, ROOT)
        parts = [] if rel_dir == "." else rel_dir.split(os.sep)
        if any(p in NEVER_DIRS for p in parts) or any(
                d in NEVER_DIRS for d in dirs):
            dirs[:] = [d for d in dirs if d not in NEVER_DIRS]
        for name in names:
            rel = os.path.relpath(os.path.join(base, name), ROOT).replace(os.sep, "/")
            if any(fnmatch.fnmatch(name, pat) for pat in NEVER_SEND):
                skipped.append(rel)
                continue
            files.append(rel)
    return sorted(files), skipped


def read_bytes(rel):
    with open(os.path.join(ROOT, rel), "rb") as fh:
        return fh.read()


def ensure_repo(token, user, name, private):
    _, data = api("GET", "/user", token)
    login = data.get("login") or user
    if _exists(token, login, name):
        _, repo = api("GET", "/repos/%s/%s" % (login, name), token)
        print("使用已有仓库：%s" % repo["html_url"])
    else:
        _, repo = api("POST", "/user/repos", token, {
            "name": name, "private": private,
            "description": "Minecraft 模组 jar 汉化工具（Python 核心 + Java 界面）",
            "auto_init": False,
        })
        print("已创建仓库：%s" % repo["html_url"])
    return login, repo


def _exists(token, login, name):
    try:
        api("GET", "/repos/%s/%s" % (login, name), token)
        return True
    except SystemExit as exc:
        if "HTTP 404" in str(exc):
            return False
        raise


def existing_blobs(repo_full, branch, token):
    """返回 路径 -> sha 的映射（用于增量提交）。"""
    if branch is None:
        return {}, None
    try:
        _, ref = api("GET", "/repos/%s/git/ref/heads/%s" % (repo_full, branch), token)
        commit = ref["object"]["sha"]
        _, tree = api("GET", "/repos/%s/git/trees/%s?recursive=1" % (repo_full, commit), token)
        return {item["path"]: item["sha"] for item in tree.get("tree", [])
                if item["type"] == "blob"}, commit
    except SystemExit as exc:
        if "HTTP 404" in str(exc) or "HTTP 409" in str(exc):
            return {}, None
        raise


def main():
    parser = argparse.ArgumentParser(description="通过 GitHub API 推送源码")
    parser.add_argument("--user", help="GitHub 用户名（创建仓库时用）")
    parser.add_argument("--name", default="teatool")
    parser.add_argument("--repo", help="已有仓库地址")
    parser.add_argument("--private", action="store_true")
    parser.add_argument("--branch", default="main")
    parser.add_argument("--message", default="chore: 上传 TeaTool 源码")
    parser.add_argument("--max-mb", type=float, default=95)
    parser.add_argument("--push", action="store_true", help="真正推送（默认只演练）")
    args = parser.parse_args()

    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
    if not token:
        print("请先设置环境变量 GITHUB_TOKEN（Fine-grained token，需 Contents: Read and write；创建仓库还需 Administration: Read and write）。")
        return 1

    files, skipped = collect_files()
    too_big = [f for f in files if os.path.getsize(os.path.join(ROOT, f)) > args.max_mb * 1024 * 1024]
    print("待上传文件 %d 个：" % len(files))
    for rel in files:
        print("  %-40s %8d bytes" % (rel, os.path.getsize(os.path.join(ROOT, rel))))
    if skipped:
        print("已跳过（本地配置/缓存/构建产物）：%s" % ", ".join(skipped))
    if too_big:
        print("以下文件超过 %.0f MB，请改用 Git LFS 或手动排除：%s" % (args.max_mb, too_big))
        return 1
    if not args.push:
        print("\n演练完成，未推送。确认无误后加 --push 执行。")
        return 0

    if args.repo:
        parsed = urllib.parse.urlparse(args.repo.rstrip("/"))
        full = parsed.path.strip("/").replace(".git", "")
    else:
        if not args.user:
            print("创建仓库需要 --user")
            return 1
        login, repo = ensure_repo(token, args.user, args.name, args.private)
        full = "%s/%s" % (login, repo["name"])

    known, parent = existing_blobs(full, args.branch, token)
    entries = []
    for rel in files:
        blob = read_bytes(rel)
        if known.get(rel):
            entries.append({"path": rel, "mode": "100644", "type": "blob", "sha": known[rel]})
            continue
        _, created = api("POST", "/repos/%s/git/blobs" % full, token, {
            "content": base64.b64encode(blob).decode("ascii"), "encoding": "base64"})
        entries.append({"path": rel, "mode": "100644", "type": "blob", "sha": created["sha"]})
    _, tree = api("POST", "/repos/%s/git/trees" % full, token, {"tree": entries})
    payload = {"message": args.message, "tree": tree["sha"]}
    if parent:
        payload["parents"] = [parent]
    _, commit = api("POST", "/repos/%s/git/commits" % full, token, payload)
    try:
        api("PATCH", "/repos/%s/git/refs/heads/%s" % (full, args.branch), token,
            {"sha": commit["sha"], "force": False})
    except SystemExit:
        api("POST", "/repos/%s/git/refs" % full, token,
            {"ref": "refs/heads/" + args.branch, "sha": commit["sha"]})
    print("已推送：https://github.com/%s/tree/%s （提交 %s）" % (full, args.branch, commit["sha"][:7]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
