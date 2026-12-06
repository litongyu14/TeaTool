#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""一键初始化 TeaTool 的 git 仓库并推送（适用于未安装 Git 的环境）。

用法：
    python tools/publish.py                 # 交互式：输入用户名/仓库名，弹出网页授权
    python tools/publish.py --dry-run       # 只检查环境，不推送

脚本会：
  1. 检查本机是否已有 git（没有则给出安装提示）
  2. 若没有凭据配置，则引导 GitHub 设备码授权（浏览器里输入一次验证码）
  3. git init / add / commit / push 到 https://github.com/<用户>/<仓库>
"""

import argparse
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.parse
import urllib.request

REPO_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REMOTE_HOST = "github.com"
CLIENT_ID = os.environ.get("TEATOOL_OAUTH_CLIENT_ID", "")  # 可选：自己的 OAuth App
DEFAULT_BRANCH = "main"


def run(cmd, cwd=REPO_DIR, check=True):
    print("$ " + " ".join(cmd))
    proc = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True)
    out = (proc.stdout or "") + (proc.stderr or "")
    if out.strip():
        print(out.strip())
    if check and proc.returncode != 0:
        raise SystemExit("命令失败：%s" % " ".join(cmd))
    return proc


def find_git():
    exe = shutil.which("git")
    if exe:
        return exe
    for path in (
        r"C:\Program Files\Git\cmd\git.exe",
        r"C:\Program Files (x86)\Git\cmd\git.exe",
        os.path.expanduser(r"~\AppData\Local\Programs\Git\cmd\git.exe"),
        os.path.expanduser("~/scoop/apps/git/current/cmd/git.exe"),
    ):
        if os.path.exists(path):
            return path
    return None


def device_login():
    """用 GitHub 设备码流程获取 access token（需要 OAuth App 的 client id）。"""
    if not CLIENT_ID:
        print("[认证] 未配置 OAuth App，跳过自动授权。")
        print("       可以在设置环境变量 TEATOOL_OAUTH_CLIENT_ID 后重试，")
        print("       或改用 Personal Access Token（见 README 的发布说明）。")
        return None
    body = urllib.parse.urlencode({"client_id": CLIENT_ID, "scope": "repo"}).encode()
    req = urllib.request.Request("https://github.com/login/device/code", data=body,
                                 headers={"Accept": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as resp:
        code = json.load(resp)
    print("\n请打开 %s 并输入验证码：%s\n" % (code["verification_uri"], code["user_code"]))
    interval = int(code.get("interval", 5))
    deadline = time.time() + int(code.get("expires_in", 900))
    while time.time() < deadline:
        time.sleep(interval)
        body = urllib.parse.urlencode({
            "client_id": CLIENT_ID,
            "device_code": code["device_code"],
            "grant_type": "urn:ietf:params:oauth:grant-type:device_code",
        }).encode()
        req = urllib.request.Request("https://github.com/login/oauth/access_token", data=body,
                                     headers={"Accept": "application/json"})
        with urllib.request.urlopen(req, timeout=30) as resp:
            data = json.load(resp)
        if data.get("access_token"):
            return data["access_token"]
        if data.get("error") not in ("authorization_pending", "slow_down"):
            print("授权失败：%s" % data.get("error_description", data.get("error")))
            return None
    return None


def main():
    parser = argparse.ArgumentParser(description="初始化并推送到 GitHub")
    parser.add_argument("--repo", help="仓库地址，如 https://github.com/me/teatool")
    parser.add_argument("--user", help="GitHub 用户名")
    parser.add_argument("--name", default="teatool", help="仓库名（默认 teatool）")
    parser.add_argument("--branch", default=DEFAULT_BRANCH)
    parser.add_argument("--dry-run", action="store_true", help="只检查，不推送")
    args = parser.parse_args()

    git = find_git()
    if not git:
        print("未找到 git。请先安装 Git for Windows：https://git-scm.com/download/win")
        print("或用 winget 安装：winget install --id Git.Git -e --source winget")
        return 1
    print("[环境] git: %s" % git)

    if not os.path.isdir(os.path.join(REPO_DIR, ".git")):
        run([git, "init", "-b", args.branch])
    name_now = subprocess.run([git, "config", "user.name"], cwd=REPO_DIR,
                              capture_output=True, text=True).stdout.strip()
    if not name_now:
        name = input("请输入 git 提交用的用户名: ").strip() or "TeaTool"
        email = input("请输入 git 提交用的邮箱: ").strip() or "teatool@users.noreply.github.com"
        run([git, "config", "user.name", name])
        run([git, "config", "user.email", email])

    if args.repo:
        remote = args.repo.rstrip("/")
        if remote.endswith(".git"):
            remote = remote[:-4]
    else:
        user = (args.user or "").strip()
        if not user:
            user = input("GitHub 用户名: ").strip()
        if not user:
            print("需要 GitHub 用户名（或用 --repo 指定仓库地址）。")
            return 1
        remote = "https://%s/%s/%s" % (REMOTE_HOST, user, args.name)

    run([git, "add", "-A"])
    status = subprocess.run([git, "status", "--porcelain"], cwd=REPO_DIR,
                            capture_output=True, text=True).stdout
    sensitive = [line for line in status.splitlines()
                 if any(k in line for k in ("teatool_config.json", "teatool_java.properties",
                                            "cache.json", "java-build", "dist/"))]
    if sensitive:
        print("检测到可能不应提交的文件：")
        for line in sensitive:
            print("  " + line)
        if input("仍要继续？输入 yes 继续: ").strip().lower() != "yes":
            return 1
    if not status.strip():
        print("没有需要提交的改动。")
    else:
        run([git, "commit", "-m", "chore: 初始化 TeaTool 仓库"])
    run([git, "remote", "remove", "origin"], check=False)
    run([git, "remote", "add", "origin", remote])
    print("[远程] origin -> %s" % remote)

    token = os.environ.get("GITHUB_TOKEN") or device_login()
    if token:
        push_url = remote.replace("https://", "https://x-access-token:%s@" % token)
    else:
        push_url = remote
    if args.dry_run:
        print("[dry-run] 跳过推送。")
        return 0
    run([git, "push", "-u", "origin", "HEAD:%s" % args.branch], check=False)
    if push_url != remote:
        run([git, "push", "-u", push_url, "HEAD:%s" % args.branch], check=False)
    print("完成：%s" % remote)
    return 0


if __name__ == "__main__":
    sys.exit(main())
