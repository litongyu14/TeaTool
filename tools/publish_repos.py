#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 TeaTool 发布到 GitHub 与 Gitee（纯 API，无需安装 git）。

用法：
    set GITHUB_TOKEN=ghp_xxx        （Windows；Linux/macOS 用 export）
    set GITEE_TOKEN=xxx
    python tools/publish_repos.py --github-user 你的用户名 --gitee-user 你的用户名

    # 只发布到其中一个平台
    python tools/publish_repos.py --github-user 你的用户名 --only github

    # 已有仓库时直接指定地址
    python tools/publish_repos.py --github-repo https://github.com/you/teatool

    # 先演练，不写任何远端数据
    python tools/publish_repos.py --github-user you --gitee-user you --dry-run

做了什么：
    1. 收集要上传的源码文件（自动排除本地配置 / 缓存 / 构建产物 / dist）
    2. 在 GitHub、Gitee 上创建公开仓库（已存在则复用）
    3. 通过 Git Data API 一次性提交全部文件（增量：已存在的 blob 直接复用）
    4. 创建 GitHub Release / Gitee 发行版，并把 dist/ 下的压缩包作为附件上传
    5. 生成 SHA256SUMS.txt 一并上传

凭证只从环境变量读取，不会写入任何文件；日志中也不会回显 token。
"""

import argparse
import base64
import fnmatch
import hashlib
import json
import mimetypes
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIST = os.path.join(ROOT, "dist")

# 与 .gitignore 保持一致：这些文件绝不推送
NEVER_SEND = [
    "teatool_config.json", "teatool_wpf.json",
    "teatool_cache.json", "teatool_vmct_cache.json",
    "*.tmp", "*.pyc",
]
# 目录（任意层级出现即跳过）
NEVER_DIRS = {".git", "dist", ".test-tmp", "__pycache__", ".screenshots", ".cache",
              "obj", "bin"}
# 本次发布需要从远端移除的历史遗留文件（旧版本才有，已在 2.3.0 删除）
OBSOLETE = [
    "java-src/Engine.java", "java-src/JarScan.java", "java-src/Store.java",
    "java-src/TeaTool.java", "java-src/Theme.java",
    "TeaTool.jar", "启动Java版.bat",
]

# 平台单文件大小上限（GitHub 单 blob 100MB；Gitee Release 附件 100MB）
MAX_BLOB_MB = 95


def read_version():
    import re
    with open(os.path.join(ROOT, "teatool.py"), encoding="utf-8") as fh:
        text = fh.read()
    match = re.search(r'^VERSION\s*=\s*"([0-9A-Za-z.\-]+)"', text, re.M)
    return match.group(1) if match else "0.0.0"


def redact(text, secret):
    if not secret:
        return text
    return text.replace(secret, "***")


# ---------------------------------------------------------------- 文件收集

def collect_files():
    """返回 (待上传列表, 被跳过列表)；路径统一使用 /。"""
    files, skipped = [], []
    for base, dirs, names in os.walk(ROOT):
        dirs[:] = sorted(d for d in dirs if d not in NEVER_DIRS)
        rel_dir = os.path.relpath(base, ROOT)
        for name in sorted(names):
            rel = name if rel_dir == "." else "%s/%s" % (
                rel_dir.replace(os.sep, "/"), name)
            if any(fnmatch.fnmatch(name, pat) for pat in NEVER_SEND):
                skipped.append(rel)
                continue
            files.append(rel)
    return files, skipped


def check_sizes(files):
    too_big = []
    for rel in files:
        size = os.path.getsize(os.path.join(ROOT, rel))
        if size > MAX_BLOB_MB * 1024 * 1024:
            too_big.append((rel, size))
    if too_big:
        for rel, size in too_big:
            print("  超过 %d MB：%s（%.1f MB）" % (MAX_BLOB_MB, rel, size / 1024 / 1024))
        raise SystemExit("存在超大文件，请改用 Git LFS 或排除后再试")


def read_bytes(path):
    with open(path, "rb") as fh:
        return fh.read()


# ---------------------------------------------------------------- HTTP 封装

class HttpError(SystemExit):
    pass


def request(method, url, token, payload=None, data=None, headers=None,
            timeout=120, form=None):
    """发送请求；payload 走 JSON，data 走原始字节，form 走 multipart。"""
    hdrs = {"User-Agent": "teatool-publisher", "Accept": "application/json"}
    body = None
    if payload is not None:
        body = json.dumps(payload).encode("utf-8")
        hdrs["Content-Type"] = "application/json"
    elif form is not None:
        boundary = "----teatool" + uuid.uuid4().hex
        body = encode_multipart(form, boundary)
        hdrs["Content-Type"] = "multipart/form-data; boundary=" + boundary
    elif data is not None:
        body = data
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(url, data=body, method=method, headers=hdrs)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
            status = resp.status
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", "ignore")[:400]
        raise SystemExit("%s %s 失败（HTTP %s）：%s" % (method, url, exc.code, detail))
    except Exception as exc:
        raise SystemExit("%s %s 网络错误：%s" % (method, url, exc))
    text = raw.decode("utf-8", "ignore") if raw else ""
    try:
        return json.loads(text) if text else {}
    except json.JSONDecodeError:
        return {"raw": text, "status": status}


def encode_multipart(fields, boundary):
    """fields: [(name, value, filename_or_None)]；value 为 str 或 bytes。"""
    out = []
    for name, value, filename in fields:
        out.append(("--" + boundary + "\r\n").encode("utf-8"))
        if filename:
            ctype = mimetypes.guess_type(filename)[0] or "application/octet-stream"
            out.append(('Content-Disposition: form-data; name="%s"; filename="%s"\r\n'
                        % (name, filename)).encode("utf-8"))
            out.append(("Content-Type: %s\r\n\r\n" % ctype).encode("utf-8"))
            out.append(value if isinstance(value, bytes) else str(value).encode("utf-8"))
        else:
            out.append(('Content-Disposition: form-data; name="%s"\r\n\r\n'
                        % name).encode("utf-8"))
            out.append(value if isinstance(value, bytes) else str(value).encode("utf-8"))
        out.append(b"\r\n")
    out.append(("--" + boundary + "--\r\n").encode("utf-8"))
    return b"".join(out)


# ---------------------------------------------------------------- 平台实现

class GitHub:
    name = "github"
    label = "GitHub"
    API = "https://api.github.com"
    WEB = "https://github.com"
    TOKEN_ENV = "GITHUB_TOKEN"

    def __init__(self, token):
        self.token = token
        self.headers = {
            "Authorization": "Bearer " + token,
            "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28",
        }

    def api(self, method, path, payload=None, **kw):
        url = path if path.startswith("http") else self.API + path
        return request(method, url, self.token, payload=payload,
                       headers=self.headers, **kw)

    def whoami(self):
        return self.api("GET", "/user").get("login")

    def default_branch(self, full):
        """读取仓库默认分支（已有仓库可能是 master），新仓库用 main。"""
        try:
            repo = self.api("GET", "/repos/%s" % full)
        except SystemExit:
            return None
        return repo.get("default_branch") or "main"

    def ensure_repo(self, user, name, private, description):
        try:
            repo = self.api("GET", "/repos/%s/%s" % (user, name))
            print("  复用已有仓库：%s" % repo["html_url"])
            return repo
        except SystemExit as exc:
            if "HTTP 404" not in str(exc):
                raise
        repo = self.api("POST", "/user/repos", {
            "name": name, "private": private, "description": description,
            "auto_init": False, "has_issues": True, "has_wiki": False,
        })
        print("  已创建仓库：%s" % repo["html_url"])
        return repo

    def existing_tree(self, full, branch):
        try:
            ref = self.api("GET", "/repos/%s/git/ref/heads/%s" % (full, branch))
            commit = ref["object"]["sha"]
            tree = self.api("GET", "/repos/%s/git/trees/%s?recursive=1" % (full, commit))
            blobs = {i["path"]: i["sha"] for i in tree.get("tree", []) if i["type"] == "blob"}
            return blobs, commit
        except SystemExit as exc:
            msg = str(exc)
            if "HTTP 404" in msg or "HTTP 409" in msg:
                return {}, None
            raise

    def push(self, full, branch, files, message):
        known, parent = self.existing_tree(full, branch)
        entries, reused, uploaded = [], 0, 0
        for rel in files:
            sha = known.get(rel)
            if sha:
                entries.append({"path": rel, "mode": "100644", "type": "blob", "sha": sha})
                reused += 1
                continue
            blob = read_bytes(os.path.join(ROOT, rel))
            created = self.api("POST", "/repos/%s/git/blobs" % full, {
                "content": base64.b64encode(blob).decode("ascii"),
                "encoding": "base64",
            })
            entries.append({"path": rel, "mode": "100644", "type": "blob",
                            "sha": created["sha"]})
            uploaded += 1
        tree = self.api("POST", "/repos/%s/git/trees" % full, {"tree": entries})
        payload = {"message": message, "tree": tree["sha"]}
        if parent:
            payload["parents"] = [parent]
        commit = self.api("POST", "/repos/%s/git/commits" % full, payload)
        if parent:
            self.api("PATCH", "/repos/%s/git/refs/heads/%s" % (full, branch),
                     {"sha": commit["sha"], "force": False})
        else:
            self.api("POST", "/repos/%s/git/refs" % full,
                     {"ref": "refs/heads/" + branch, "sha": commit["sha"]})
        print("  提交 %s（上传 %d 个，复用 %d 个）" % (commit["sha"][:7], uploaded, reused))
        return "%s/%s/tree/%s" % (self.WEB, full, branch)

    def upload_asset(self, full, release_id, path, label=None):
        filename = os.path.basename(path)
        size = os.path.getsize(path)
        upload_url = "https://uploads.github.com/repos/%s/releases/%d/assets" % (
            full, release_id)
        url = "%s?name=%s" % (upload_url, urllib.parse.quote(filename))
        headers = dict(self.headers, **{
            "Content-Type": "application/zip" if filename.endswith(".zip")
            else "text/plain",
            "Content-Length": str(size),
        })
        print("    上传附件 %s（%.1f MB）..." % (filename, size / 1024 / 1024))
        return request("POST", url, self.token, data=read_bytes(path),
                       headers=headers, timeout=1800)

    def ensure_release(self, full, tag, name, body, branch="main"):
        try:
            rel = self.api("GET", "/repos/%s/releases/tags/%s" % (full, tag))
            print("  复用已有 Release：%s" % tag)
            return rel
        except SystemExit as exc:
            if "HTTP 404" not in str(exc):
                raise
        rel = self.api("POST", "/repos/%s/releases" % full, {
            "tag_name": tag, "name": name, "body": body, "draft": False,
            "prerelease": False, "target_commitish": branch,
        })
        print("  已创建 Release：%s" % rel.get("html_url"))
        return rel

    def release_assets(self, full, release_id):
        return {a["name"] for a in
                self.api("GET", "/repos/%s/releases/%d/assets" % (full, release_id))}

    def remove_files(self, full, branch, paths):
        """通过 contents API 删除历史遗留文件（对不存在的文件静默跳过）。"""
        removed = 0
        for rel in paths:
            try:
                info = self.api("GET", "/repos/%s/contents/%s" % (
                    full, urllib.parse.quote(rel)), params={"ref": branch})
            except SystemExit as exc:
                if "HTTP 404" in str(exc):
                    continue
                raise
            sha = info.get("sha") if isinstance(info, dict) else None
            if not sha:
                continue
            self.api("DELETE", "/repos/%s/contents/%s" % (full, urllib.parse.quote(rel)),
                     {"message": "chore: 移除 %s（2.3.0 已不再使用）" % rel,
                      "sha": sha, "branch": branch})
            print("  已移除遗留文件：%s" % rel)
            removed += 1
        return removed


class Gitee:
    name = "gitee"
    label = "Gitee"
    API = "https://gitee.com/api/v5"
    WEB = "https://gitee.com"
    TOKEN_ENV = "GITEE_TOKEN"

    def __init__(self, token):
        self.token = token

    def api(self, method, path, payload=None, params=None, **kw):
        url = path if path.startswith("http") else self.API + path
        params = params or {}
        if params:
            url = url + ("&" if "?" in url else "?") + urllib.parse.urlencode(params)
        return request(method, url, self.token, payload=payload, **kw)

    def whoami(self):
        return (self.api("GET", "/user", params={"access_token": self.token})
                .get("login"))

    def default_branch(self, full):
        try:
            repo = self.api("GET", "/repos/%s" % full,
                            params={"access_token": self.token})
        except SystemExit:
            return None
        return repo.get("default_branch") or "master"

    def ensure_repo(self, user, name, private, description):
        login = self.whoami()
        owner = login or user
        try:
            repo = self.api("GET", "/repos/%s/%s" % (owner, name),
                            params={"access_token": self.token})
            print("  复用已有仓库：%s" % repo["html_url"])
            return repo
        except SystemExit as exc:
            if "HTTP 404" not in str(exc):
                raise
        repo = self.api("POST", "/user/repos", {
            "access_token": self.token, "name": name, "private": private,
            "description": description, "auto_init": False,
            "has_issues": True, "has_wiki": False,
        })
        print("  已创建仓库：%s" % repo["html_url"])
        return repo

    def existing_tree(self, full, branch):
        """Gitee 支持 contents API 递归列出；没有 Git Data API 的 tree 复用能力。"""
        files = {}
        stack = [""]
        while stack:
            path = stack.pop()
            try:
                items = self.api("GET", "/repos/%s/contents/%s" % (full, path),
                                 params={"access_token": self.token,
                                         "ref": branch})
            except SystemExit as exc:
                if "HTTP 404" in str(exc):
                    continue
                raise
            if not isinstance(items, list):
                continue
            for item in items:
                if item["type"] == "dir":
                    stack.append(item["path"])
                else:
                    files[item["path"]] = item.get("sha")
        return files, None

    def push(self, full, branch, files, message):
        known, _ = self.existing_tree(full, branch)
        # Gitee 没有等价的 Git Data API，逐个文件经 contents API 提交
        created = updated = skipped = 0
        for rel in files:
            blob = read_bytes(os.path.join(ROOT, rel))
            # 统一按字节计算 git blob 哈希（字体等二进制文件不能按文本处理）
            local_sha = hashlib.sha1(
                b"blob %d\0" % len(blob) + blob).hexdigest()
            remote_sha = known.get(rel)
            if remote_sha and remote_sha == local_sha:
                skipped += 1
                continue
            payload = {
                "access_token": self.token,
                "content": base64.b64encode(blob).decode("ascii"),
                "message": message,
                "branch": branch,
            }
            if remote_sha:
                payload["sha"] = remote_sha
                self.api("PUT", "/repos/%s/contents/%s" % (full, urllib.parse.quote(rel)),
                         payload)
                updated += 1
            else:
                self.api("POST", "/repos/%s/contents/%s" % (full, urllib.parse.quote(rel)),
                         payload)
                created += 1
        print("  新增 %d 个，更新 %d 个，未变 %d 个" % (created, updated, skipped))
        return "%s/%s/tree/%s" % (self.WEB, full, branch)

    def upload_asset(self, full, release_id, path, label=None):
        filename = os.path.basename(path)
        size = os.path.getsize(path)
        print("    上传附件 %s（%.1f MB）..." % (filename, size / 1024 / 1024))
        return self.api(
            "POST", "/repos/%s/releases/%d/attach_files" % (full, release_id),
            form=[
                ("access_token", self.token.encode("utf-8"), None),
                ("file", read_bytes(path), filename),
            ],
            timeout=1800,
        )

    def ensure_release(self, full, tag, name, body, branch="main"):
        # 注意：Gitee 在 tag 不存在时返回 200 + null（而不是 404），必须判空
        rel = self.api("GET", "/repos/%s/releases/tags/%s" % (full, tag),
                       params={"access_token": self.token})
        if isinstance(rel, dict) and rel.get("id"):
            print("  复用已有发行版：%s" % tag)
            return rel
        rel = self.api("POST", "/repos/%s/releases" % full, {
            "access_token": self.token, "tag_name": tag, "name": name,
            "body": body, "target_commitish": branch, "prerelease": False,
        })
        print("  已创建发行版：%s" % rel.get("html_url"))
        return rel

    def release_assets(self, full, release_id):
        assets = self.api("GET", "/repos/%s/releases/%d" % (full, release_id),
                          params={"access_token": self.token})
        return {a["name"] for a in (assets.get("assets") or [])}

    def remove_files(self, full, branch, paths):
        removed = 0
        for rel in paths:
            try:
                info = self.api("GET", "/repos/%s/contents/%s" % (
                    full, urllib.parse.quote(rel)),
                    params={"access_token": self.token, "ref": branch})
            except SystemExit as exc:
                if "HTTP 404" in str(exc):
                    continue
                raise
            sha = info.get("sha") if isinstance(info, dict) else None
            if not sha:
                continue
            self.api("DELETE", "/repos/%s/contents/%s" % (full, urllib.parse.quote(rel)),
                     {"access_token": self.token,
                      "message": "chore: 移除 %s（2.3.0 已不再使用）" % rel,
                      "sha": sha, "branch": branch})
            print("  已移除遗留文件：%s" % rel)
            removed += 1
        return removed


PLATFORMS = {"github": GitHub, "gitee": Gitee}


# ---------------------------------------------------------------- 主流程

def release_notes(version):
    path = os.path.join(ROOT, "CHANGELOG.md")
    text = read_bytes(path).decode("utf-8-sig") if os.path.exists(path) else ""
    lines = text.splitlines()
    out, capture = [], False
    for line in lines:
        if line.startswith("## "):
            if capture:
                break
            capture = ("v" + version) in line or version in line
            continue
        if capture:
            out.append(line)
    body = "\n".join(out).strip()
    return body or "TeaTool v%s" % version


def publish(platform_cls, token, user, repo_name, repo_url, files, version,
            private, dry_run):
    label = platform_cls.label
    print("\n=== %s ===" % label)
    client = platform_cls(token)
    login = client.whoami()
    print("  已认证为：%s" % login)

    if repo_url:
        parsed = urllib.parse.urlparse(repo_url.rstrip("/"))
        full = parsed.path.strip("/").replace(".git", "")
    else:
        repo = client.ensure_repo(user or login, repo_name, private,
                                  "Minecraft 模组 jar 汉化工具（Python 核心 + .NET WPF 界面，"
                                  "内置 .NET 运行时的自包含发行包）")
        full = repo["full_name"] if "full_name" in repo else "%s/%s" % (login, repo_name)

    # 已有仓库可能是 master 分支，必须沿用，避免另起一条分叉的分支
    branch = client.default_branch(full) or "main"
    print("  目标仓库：%s（分支 %s）" % (full, branch))

    if dry_run:
        print("  [dry-run] 将推送 %d 个文件到 %s/%s" % (len(files), full, branch))
        print("  [dry-run] 将移除遗留文件：%s" % ", ".join(OBSOLETE))
        print("  [dry-run] 将创建 Release v%s 并上传 dist/ 附件" % version)
        return {"platform": label, "repo": "%s/%s" % (platform_cls.WEB, full)}

    tree_url = client.push(full, branch, files,
                           "release: TeaTool v%s（自包含 WPF 发行包与核心修复）" % version)
    print("  源码：%s" % tree_url)

    removed = client.remove_files(full, branch, OBSOLETE)
    if removed:
        print("  共移除 %d 个遗留文件" % removed)

    assets = []
    if os.path.isdir(DIST):
        for name in sorted(os.listdir(DIST)):
            path = os.path.join(DIST, name)
            if not os.path.isfile(path):
                continue
            if name == "SHA256SUMS.txt" or (name.endswith(".zip") and version in name):
                assets.append(path)
    rel = client.ensure_release(full, "v" + version, "TeaTool v" + version,
                                release_notes(version), branch)
    release_id = rel.get("id") if isinstance(rel, dict) else None
    if not release_id:
        raise SystemExit("创建发行版失败：%s" % rel)
    existing = client.release_assets(full, release_id)
    notes_path = os.path.join(DIST, "RELEASE_NOTES.md")
    with open(notes_path, "w", encoding="utf-8") as fh:
        fh.write(release_notes(version))
    upload_list = list(assets) + [notes_path]
    for path in upload_list:
        name = os.path.basename(path)
        if name in existing:
            print("    跳过已存在的附件：%s" % name)
            continue
        client.upload_asset(full, release_id, path)
    return {
        "platform": label,
        "repo": tree_url,
        "release": rel.get("html_url", ""),
        "assets": [os.path.basename(p) for p in upload_list],
    }


def main():
    parser = argparse.ArgumentParser(description="发布 TeaTool 到 GitHub 与 Gitee")
    parser.add_argument("--github-user", help="GitHub 用户名")
    parser.add_argument("--gitee-user", help="Gitee 用户名 / 命名空间")
    parser.add_argument("--github-repo", help="已有 GitHub 仓库地址")
    parser.add_argument("--gitee-repo", help="已有 Gitee 仓库地址")
    parser.add_argument("--name", default="teatool", help="仓库名，默认 teatool")
    parser.add_argument("--gitee-name", help="Gitee 仓库名（默认同 --name）")
    parser.add_argument("--only", choices=("github", "gitee"), help="只发布到某一个平台")
    parser.add_argument("--private", action="store_true", help="创建私有仓库")
    parser.add_argument("--dry-run", action="store_true", help="只演练，不写远端")
    parser.add_argument("--message", default="", help="（保留）提交说明")
    args = parser.parse_args()

    version = read_version()
    files, skipped = collect_files()
    check_sizes(files)
    print("TeaTool v%s · 待上传源码 %d 个文件" % (version, len(files)))
    for rel in files:
        print("  %-46s %8d bytes" % (rel, os.path.getsize(os.path.join(ROOT, rel))))
    if skipped:
        print("已排除（本地配置 / 缓存）：%s" % ", ".join(skipped))

    results = []
    targets = []
    if args.only in (None, "github"):
        targets.append((GitHub, "github"))
    if args.only in (None, "gitee"):
        targets.append((Gitee, "gitee"))

    for cls, key in targets:
        token = os.environ.get(cls.TOKEN_ENV, "").strip()
        if not token:
            print("\n=== %s ===\n  跳过：未设置环境变量 %s" % (cls.label, cls.TOKEN_ENV))
            if args.only == key:
                return 1
            continue
        user = args.github_user if key == "github" else args.gitee_user
        repo_url = args.github_repo if key == "github" else args.gitee_repo
        repo_name = args.name if key == "github" else (args.gitee_name or args.name)
        if not repo_url and not (user or token):
            print("  %s：需要 --%s-user 或已有仓库地址" % (cls.label, key))
            continue
        try:
            results.append(publish(cls, token, user, repo_name, repo_url, files,
                                   version, args.private, args.dry_run))
        except SystemExit as exc:
            print("  %s 发布失败：%s" % (cls.label, redact(str(exc), token)))

    print("\n===== 结果 =====")
    for item in results:
        print("[%s] 源码：%s" % (item["platform"], item["repo"]))
        if item.get("release"):
            print("        发行版：%s" % item["release"])
            print("        附件：%s" % ", ".join(item.get("assets", [])))
    return 0 if results else 1


if __name__ == "__main__":
    sys.exit(main())
