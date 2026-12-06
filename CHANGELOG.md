# 更新日志

## v2.3.0（2026-12-06）

新增一键发行流程，并修复打包与断点续跑中的若干问题。

### 新增

- **一键构建发行包**：`python tools/build_release.py`
  - 生成 `dist/TeaTool-v2.3.0.zip`（源码包，Python 界面即可用）
  - 生成 `dist/TeaTool-WPF-v2.3.0-win-x64.zip`（**自包含版，接收方无需安装 .NET**）
  - `--fx` 另出框架依赖版 `...-win-x64-fx.zip`（体积更小，需本机已装 .NET 8）
  - 自包含包把本机已安装的 .NET 8 运行时（NETCore.App + WindowsDesktop.App + hostfxr）
    复制进 `runtime/`，配合 `启动WPF版-自包含.bat` 用 `DOTNET_ROOT` 指向它启动，
    **全程不需要联网**（无需访问 nuget.org）
  - 自动先跑离线自测，再校验压缩包完整性（含自包含包必须带运行时与启动器），
    并写入 `dist/SHA256SUMS.txt`
  - 打包时强制排除 `teatool_config.json` / `teatool_wpf.json` / 缓存与构建中间产物，避免 API Key 泄露
  - 可选参数：`--no-wpf` 只打源码包、`--mode auto|bundle|portable|framework`、`--fx`、`--skip-tests`、`--version x.y.z`
- **`启动WPF版-自包含.bat`**：自包含启动器；修正了 `chcp 65001` 放在脚本头部导致
  cmd 按错误代码页重读 UTF-8 批处理、中文行被截断而使脚本解析失败的问题
- **发布包即开即用**：WPF 包根目录的 `启动WPF版.bat` 会自动定位 `app/TeaTool.Wpf.exe`；
  新增 `启动Python版.bat`，自动探测 `python` / `py -3` / `python3`
- 启动脚本改为 UTF-8 并 `chcp 65001`，中文提示不再乱码
- `teatool.py` 增加 `VERSION` 常量，`--json` 握手事件中的 `version` 随之更新；.NET 程序集补上 2.3.0 版本信息

### 修复

- **打包时可能误删普通文件**：MANIFEST 中的签名名可能不带 `META-INF/` 前缀，
  旧逻辑用 `META-INF/` 正则去匹配，匹配不到时又按同名条目处理；现在只删除
  `META-INF/*.SF/.RSA/.DSA/.EC` 中真实存在且被 MANIFEST 登记的签名文件，同名普通条目保留
- **输出 jar 可能出现重复条目**：同时选中 `en_us.json` 和 `zh_cn.json` 时，旧逻辑会
  写出两条同名记录，导致部分工具报 `ZipException`；现在统一写出一次，并在打包后
  增加「条目唯一性」校验，发现重复直接报错而不是产出问题 jar
- **嵌套 jar 中多余的中文文件**：`rewrite_zip` 会把已经写过的中文文件再补写一遍，现在跳过
- **取消后断点续跑失效**：`_save_cache_soon` 会 2 秒限流，取消时最后一次写入可能被跳过；
  现在取消也会强制落盘，并在日志中提示已保存的条数
- **大模型请求的无谓重试**：参数错误 / 模型不存在等 4xx 不再重试 4 次，直接放弃本批；
  限流与 5xx 仍按退避重试；`422` 也会触发 `response_format` / `temperature` 降级
- **免费引擎故障静默**：某个免费引擎整体不可用时会提示一次，而不是悄悄被跳过
- 免费接口每次尝试前检查取消标志，取消后不再继续发请求

### 测试

- 新增用例：取消后缓存落盘与续跑复用、签名文件识别（含同名普通条目）、
  选中中英双语文件时不产生重复条目；离线自测从 46 项增加到 53 项

## v2.2.0

- 新增 .NET 8 WPF 界面（PCL2 扁平风、深色 / 明亮主题、6 种强调色、动效）与 `dotnet/TeaTool.Client`
- 新增 JSON Lines 协议（`--json`）与 `--scan` / `--providers` 查询
- 引入 VMCT 词典参考、术语表、断点续跑与批量并发

## v2.1.0

- 新增官方免费额度接口（百度 / 有道 / 腾讯云）与自定义免费接口
- 支持 `META-INF/jarjar` 嵌套 jar 重写

## v2.0.0

- 首个公开发行版：扫描 `assets/*/lang/*.json`，翻译后重新打包为 `原名-zhcn.jar`
