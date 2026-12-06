#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""一键构建 TeaTool 发行包（仅用 Python 标准库）。

用法：
    python tools/build_release.py                  # 构建轻量源码包 + WPF 自包含包
    python tools/build_release.py --no-wpf         # 只构建源码包（不装 .NET 8 SDK 也能用）
    python tools/build_release.py --skip-tests     # 跳过自测
    python tools/build_release.py --version 2.3.1  # 指定版本号（默认取 teatool.VERSION）

产物写入 dist/：
    TeaTool-v<版本>.zip               源码包：Python 界面即可使用
    TeaTool-WPF-v<版本>-win-x64.zip   自包含 WPF 界面：接收方无需安装 Python 与 .NET
    dist/SHA256SUMS.txt               两个压缩包的 SHA-256 校验值

打包时自动排除本地配置（可能含 API Key）、缓存、构建中间文件。
"""

import argparse
import hashlib
import os
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DIST = ROOT / "dist"
BUILD_TMP = ROOT / ".test-tmp" / "release-build"
APP_NAME = "TeaTool"
WPF_PROJECT = ROOT / "dotnet" / "TeaTool.Wpf" / "TeaTool.Wpf.csproj"
WPF_OUT = ROOT / "dotnet" / "TeaTool.Wpf" / "bin" / "Release" / "net8.0-windows" / "win-x64" / "publish"

# 源码包内容（相对仓库根目录）
SOURCE_FILES = [
    "LICENSE",
    "README.md",
    "CHANGELOG.md",
    "teatool.py",
    "tests/test_core.py",
    "dotnet/TeaTool.Client/CoreClient.cs",
    "dotnet/TeaTool.Client/CoreEvent.cs",
    "dotnet/TeaTool.Client/TeaTool.Client.csproj",
    "dotnet/TeaTool.Wpf/App.xaml",
    "dotnet/TeaTool.Wpf/App.xaml.cs",
    "dotnet/TeaTool.Wpf/ConfigStore.cs",
    "dotnet/TeaTool.Wpf/MainWindow.xaml",
    "dotnet/TeaTool.Wpf/MainWindow.xaml.cs",
    "dotnet/TeaTool.Wpf/Models.cs",
    "dotnet/TeaTool.Wpf/TeaTool.Wpf.csproj",
    "dotnet/TeaTool.Wpf/Themes/Dark.xaml",
    "dotnet/TeaTool.Wpf/Themes/Light.xaml",
    "fonts/OPPO Sans 4.0.ttf",
    "fonts/OPPO Sans 4.0 License Notice.txt",
    "tools/build_release.py",
    "tools/publish.py",
    "tools/push_github.py",
    "启动Python版.bat",
    "启动WPF版.bat",
]

# 绝不打包（本地配置可能含 API Key / 缓存 / 构建中间产物）
FORBIDDEN = (
    "teatool_config.json", "teatool_wpf.json",
    "teatool_cache.json", "teatool_vmct_cache.json",
)


def say(msg):
    print(msg, flush=True)


def read_version():
    text = (ROOT / "teatool.py").read_text(encoding="utf-8")
    match = re.search(r'^VERSION\s*=\s*"([0-9A-Za-z.\-]+)"', text, re.M)
    if not match:
        raise SystemExit("无法从 teatool.py 读取 VERSION")
    return match.group(1)


def sha256_file(path):
    digest = hashlib.sha256()
    with open(path, "rb") as fh:
        for block in iter(lambda: fh.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def run_tests():
    say("[1/4] 运行离线自测 ...")
    proc = subprocess.run([sys.executable, str(ROOT / "tests" / "test_core.py")],
                          cwd=str(ROOT))
    if proc.returncode != 0:
        raise SystemExit("自测未通过，已终止打包（可用 --skip-tests 跳过）")
    say("      自测通过")


def check_forbidden(paths):
    bad = [str(p) for p in paths if p.name in FORBIDDEN]
    if bad:
        raise SystemExit("待打包列表中出现了本地配置文件：%s" % ", ".join(bad))


def zip_dir_tree(zf, folder, arc_prefix, skip_names=()):
    """把目录整树写入 zip，跳过缓存与配置。"""
    for base, dirs, names in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if d not in ("__pycache__", "cache", ".git"))
        rel_dir = os.path.relpath(base, folder)
        for name in sorted(names):
            if name in FORBIDDEN or name in skip_names or name.endswith((".pyc", ".tmp", ".pdb")):
                continue
            full = Path(base) / name
            rel = name if rel_dir == "." else "%s/%s" % (Path(rel_dir).as_posix(), name)
            zf.write(full, "%s/%s" % (arc_prefix, rel))


def build_source_zip(version):
    say("[2/4] 构建源码包 ...")
    target = DIST / ("%s-v%s.zip" % (APP_NAME, version))
    missing = [rel for rel in SOURCE_FILES if not (ROOT / rel).exists()]
    if missing:
        raise SystemExit("缺少源码文件：%s" % ", ".join(missing))
    check_forbidden(ROOT / rel for rel in SOURCE_FILES)
    prefix = "%s-v%s" % (APP_NAME, version)
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for rel in SOURCE_FILES:
            zf.write(ROOT / rel, "%s/%s" % (prefix, rel))
    say("      %s（%s）" % (target.relative_to(ROOT), human_size(target.stat().st_size)))
    return target


def find_dotnet(explicit=""):
    if explicit:
        return explicit
    found = shutil.which("dotnet")
    if found:
        return found
    for candidate in (r"C:\Program Files\dotnet\dotnet.exe",
                      r"C:\Program Files (x86)\dotnet\dotnet.exe"):
        if os.path.exists(candidate):
            return candidate
    return None


def nuget_cache_packages():
    """返回本机 NuGet 全局缓存中已下载的包 id（小写）。"""
    root = Path(os.environ.get("NUGET_PACKAGES") or (Path.home() / ".nuget" / "packages"))
    if not root.is_dir():
        return set()
    return {item.name.lower() for item in root.iterdir() if item.is_dir()}


def has_runtime_packs(packages):
    """自包含发布需要 apphost / 裁剪数据包；离线机器上通常没有。"""
    host = [name for name in packages if name.startswith("microsoft.netcore.app.host.")]
    return bool(host)


def run_dotnet(args, extra_env=None):
    env = dict(os.environ)
    env.update(extra_env or {})
    return subprocess.run(args, cwd=str(ROOT), env=env).returncode


def locate_built_exe(out_dir):
    for path in (out_dir / "TeaTool.Wpf.exe",
                 ROOT / "dotnet" / "TeaTool.Wpf" / "bin" / "Release" / "net8.0-windows" / "TeaTool.Wpf.exe"):
        if path.exists():
            return path
    return None


def build_app(version, dotnet):
    """用 SDK 自带的还原编译 WPF（不访问 nuget.org，离线可用）。"""
    return run_dotnet([dotnet, "build", str(WPF_PROJECT), "-c", "Release", "-nologo",
                       "-p:Version=%s" % version])


def _dotnet_dir(dotnet):
    path = Path(dotnet)
    if path.name.lower() == "dotnet.exe" and path.is_absolute():
        return path.parent
    return Path(r"C:\Program Files\dotnet")


def discover_runtime(dotnet):
    """在本机安装的 .NET 中挑出与 SDK 主版本一致的桌面运行时，返回打包所需目录。"""
    root = _dotnet_dir(dotnet)
    shared = root / "shared"
    fxr_root = root / "host" / "fxr"
    if not (shared / "Microsoft.WindowsDesktop.App").is_dir() or not fxr_root.is_dir():
        return None
    desktop = sorted((shared / "Microsoft.WindowsDesktop.App").iterdir(), key=lambda p: p.name)
    core = sorted((shared / "Microsoft.NETCore.App").iterdir(), key=lambda p: p.name)
    fxr = sorted(fxr_root.iterdir(), key=lambda p: p.name)
    if not (desktop and core and fxr):
        return None
    wpf = desktop[-1]
    core_ver = wpf.name if (shared / "Microsoft.NETCore.App" / wpf.name).is_dir() else core[-1].name
    return {
        "root": root,
        "fxr": fxr[-1],
        "core": shared / "Microsoft.NETCore.App" / core_ver,
        "wpf": wpf,
    }


def stage_bundled_runtime(dotnet, stage):
    r"""把本机 .NET 运行时复制成可随包分发的目录结构。

    apphost 用 DOTNET_ROOT 定位运行时，期望 <root>\host\fxr\<ver>\hostfxr.dll
    与 <root>\shared\<框架>\<ver>\，启动脚本会把 DOTNET_ROOT 指到这里。
    """
    info = discover_runtime(dotnet)
    if not info:
        return None
    runtime = stage / "runtime"
    if runtime.exists():
        shutil.rmtree(runtime)
    (runtime / "host" / "fxr" / info["fxr"].name).mkdir(parents=True)
    copies = [
        (info["fxr"], runtime / "host" / "fxr" / info["fxr"].name),
        (info["core"], runtime / "shared" / "Microsoft.NETCore.App" / info["core"].name),
        (info["wpf"], runtime / "shared" / "Microsoft.WindowsDesktop.App" / info["wpf"].name),
    ]
    for src, dst in copies:
        shutil.copytree(src, dst, dirs_exist_ok=True)
    return {
        "runtime": runtime,
        "core": info["core"].name,
        "wpf": info["wpf"].name,
        "fxr": info["fxr"].name,
    }


def package_wpf(version, exe, payload, mode, suffix, label, extra_entries=()):
    """把 WPF 程序与负载（自包含运行时 / 发布产物）打成压缩包。"""
    target = DIST / ("%s-WPF-v%s-%s.zip" % (APP_NAME, version, suffix))
    prefix = "%s-WPF-v%s" % (APP_NAME, version)
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        zip_dir_tree(zf, exe.parent, prefix + "/app")
        for src, arc in extra_entries:
            zip_dir_tree(zf, src, prefix + "/" + arc)
        zf.write(ROOT / "LICENSE", prefix + "/LICENSE")
        zf.write(ROOT / "README.md", prefix + "/README.md")
        zf.write(ROOT / "CHANGELOG.md", prefix + "/CHANGELOG.md")
        zf.write(ROOT / "teatool.py", prefix + "/teatool.py")
        zf.write(ROOT / "fonts" / "OPPO Sans 4.0.ttf", prefix + "/fonts/OPPO Sans 4.0.ttf")
        zf.write(ROOT / "fonts" / "OPPO Sans 4.0 License Notice.txt",
                 prefix + "/fonts/OPPO Sans 4.0 License Notice.txt")
        with open(ROOT / "启动WPF版.bat", "rb") as fh:
            zf.writestr(prefix + "/启动WPF版.bat", fh.read())
        bat = "启动WPF版-自包含.bat" if "bundle" in mode or mode == "portable" else None
        if bat and (ROOT / bat).exists():
            with open(ROOT / bat, "rb") as fh:
                zf.writestr(prefix + "/" + bat, fh.read())
    say("      %s（%s，%s）" % (target.relative_to(ROOT), human_size(target.stat().st_size), label))
    return target


def build_wpf(version, dotnet, mode):
    """构建并打包 WPF 发行包，返回 (zip 路径, 是否自包含)。

    mode:
      bundle     自包含：复用本机已安装的 .NET 8 运行时，无需联网（离线可用）
      portable   dotnet publish --self-contained（需联网下载运行时包）
      framework  框架依赖，接收方需已安装 .NET 8 桌面运行时
    """
    stem = ROOT / "dotnet" / "TeaTool.Wpf" / "bin" / "Release" / "net8.0-windows"
    if mode in ("bundle", "framework"):
        code = build_app(version, dotnet)
    else:
        out_dir = WPF_OUT
        cmd = [dotnet, "publish", str(WPF_PROJECT), "-c", "Release", "-nologo",
               "-p:Version=%s" % version, "-o", str(out_dir),
               "-r", "win-x64", "--self-contained", "true"]
        if not has_runtime_packs(nuget_cache_packages()):
            cmd.append("--no-restore")
        code = run_dotnet(cmd)
        stem = out_dir
    exe = locate_built_exe(stem)
    if code != 0 or not exe:
        raise SystemExit("WPF 构建失败（退出码 %s，exe=%s）" % (code, exe))

    if mode == "bundle":
        stage = BUILD_TMP / "bundle"
        if stage.exists():
            shutil.rmtree(stage)
        (stage / "app").mkdir(parents=True)
        zip_dir_tree_copy(exe.parent, stage / "app")
        info = stage_bundled_runtime(dotnet, stage)
        if not info:
            raise SystemExit("本机找不到可复制的 .NET 8 桌面运行时")
        say("      已复制 .NET %s 运行时（NETCore.App/Core %s + WindowsDesktop %s + wxr %s）"
            % (info["wpf"], info["core"], info["wpf"], info["fxr"]))
        return package_wpf(version, stage / "app" / exe.name, None, mode,
                           "win-x64", "自包含（内置 .NET %s）" % info["wpf"],
                           extra_entries=[(stage / "runtime", "runtime")]), True
    if mode == "portable":
        return package_wpf(version, exe, None, mode, "win-x64", "自包含 win-x64"), True
    return package_wpf(version, exe, None, mode, "win-x64-fx",
                       "框架依赖，需本机 .NET 8 桌面运行时"), False


def zip_dir_tree_copy(src, dst):
    """把目录中的文件（不含子目录）复制到目标目录，用于整理发布负载。"""
    for item in Path(src).iterdir():
        if item.is_file() and item.suffix.lower() != ".pdb":
            shutil.copy2(item, Path(dst) / item.name)


def human_size(size):
    for unit in ("B", "KB", "MB", "GB"):
        if size < 1024 or unit == "GB":
            return "%.1f %s" % (size, unit) if unit != "B" else "%d B" % size
        size /= 1024.0


def verify_zip(path, must_contain, allow_prefixes=False):
    with zipfile.ZipFile(path) as zf:
        bad = zf.testzip()
        if bad:
            raise SystemExit("%s 校验失败：%s" % (path.name, bad))
        names = set(zf.namelist())
    leaked = [n for n in names if os.path.basename(n) in FORBIDDEN]
    if leaked:
        raise SystemExit("%s 中混入了本地配置：%s" % (path.name, ", ".join(leaked)))
    if allow_prefixes:
        missing = [n for n in must_contain
                   if not any(item == n or item.startswith(n + "/") for item in names)]
    else:
        missing = [n for n in must_contain if n not in names]
    if missing:
        raise SystemExit("%s 缺少文件：%s" % (path.name, ", ".join(missing)))
    return len(names)


def main():
    parser = argparse.ArgumentParser(description="构建 TeaTool 发行包")
    parser.add_argument("--version", help="版本号，默认读取 teatool.py 的 VERSION")
    parser.add_argument("--no-wpf", action="store_true", help="只构建源码包")
    parser.add_argument("--fx", action="store_true",
                        help="WPF 使用框架依赖模式（体积更小，需安装 .NET 8 运行时）")
    parser.add_argument("--mode", choices=("auto", "bundle", "portable", "framework"),
                        default="auto",
                        help="WPF 打包方式：auto 自动选择（默认）、bundle 复用本机 .NET 运行时做自包含包"
                             "（离线可用）、portable dotnet publish 自包含（需联网）、framework 框架依赖")
    parser.add_argument("--skip-tests", action="store_true", help="跳过离线自测")
    parser.add_argument("--dotnet", default="", help="dotnet 可执行文件路径")
    args = parser.parse_args()

    version = args.version or read_version()
    DIST.mkdir(parents=True, exist_ok=True)
    BUILD_TMP.mkdir(parents=True, exist_ok=True)
    say("%s v%s · 输出目录 %s" % (APP_NAME, version, DIST.relative_to(ROOT)))

    if not args.skip_tests:
        run_tests()
    else:
        say("[1/4] 已跳过自测")

    produced = [(build_source_zip(version), False)]
    prefix = "%s-v%s" % (APP_NAME, version)

    mode = "framework" if args.fx else args.mode
    if not args.no_wpf:
        dotnet = find_dotnet(args.dotnet)
        if not dotnet:
            raise SystemExit("未找到 dotnet（需要 .NET 8 SDK）。可加 --no-wpf 只打源码包，"
                             "或先安装 SDK 后重试。")
        if mode == "auto":
            # 优先做出真正无需安装 .NET 的自包含包；本机运行时可直接复制即可，无需联网
            mode = "bundle" if discover_runtime(dotnet) else "framework"
        say("[3/4] 构建 WPF 界面（mode=%s）..." % mode)
        produced.append(build_wpf(version, dotnet, mode))
    else:
        say("[3/4] 跳过 WPF 构建（--no-wpf）")

    say("[4/4] 校验并生成 SHA256SUMS.txt ...")
    for path, self_contained in produced:
        if "WPF" in path.name:
            wpf_prefix = "%s-WPF-v%s" % (APP_NAME, version)
            must = [wpf_prefix + "/启动WPF版.bat", wpf_prefix + "/app/TeaTool.Wpf.exe",
                    wpf_prefix + "/app/TeaTool.Wpf.dll", wpf_prefix + "/teatool.py",
                    wpf_prefix + "/LICENSE", wpf_prefix + "/fonts/OPPO Sans 4.0.ttf"]
            if self_contained:
                # 自包含包必须同时带启动器与运行时，否则接收方仍然跑不起来
                must += [wpf_prefix + "/启动WPF版-自包含.bat"]
                runtime = discover_runtime(find_dotnet(args.dotnet) or "")
                if runtime:
                    must += ["%s/runtime/shared/Microsoft.WindowsDesktop.App/%s"
                             % (wpf_prefix, runtime["wpf"].name)]
                    must += ["%s/runtime/host/fxr/%s/hostfxr.dll"
                             % (wpf_prefix, runtime["fxr"].name)]
            count = verify_zip(path, must, allow_prefixes=self_contained)
            say("      %s：%d 个文件，自包含=%s，校验通过"
                % (path.name, count, "是" if self_contained else "否"))
        else:
            count = verify_zip(path, [prefix + "/teatool.py", prefix + "/README.md",
                                      prefix + "/fonts/OPPO Sans 4.0.ttf", prefix + "/LICENSE"])
            say("      %s：%d 个文件，校验通过" % (path.name, count))
    sums = DIST / "SHA256SUMS.txt"
    lines = []
    for path, _ in produced:
        lines.append("%s  %s" % (sha256_file(path), path.name))
    sums.write_text("\n".join(lines) + "\n", encoding="utf-8")
    say("      %s" % sums.relative_to(ROOT))
    for line in lines:
        say("      " + line)
    say("完成。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
