# TeaTool

Minecraft 模组 jar 汉化工具，提供 **Python 图形界面** 与 **Java Swing 界面（深色 / 明亮双主题）** 两种前端，翻译与打包逻辑复用同一套 Python 核心。

把模组 jar 里的英文语言文件翻译为简体中文，并重新打包为 `原名-zhcn.jar`，原 jar 不会被修改。

## 功能特性

- 自动扫描 `assets/*/lang/*.json`，支持 `META-INF/jarjar/*.jar` 内的嵌套语言文件（最多 3 层）
- 已有中文会保留，只翻译缺失或仍为英文的条目
- 中文文件与英文字符串保持同步：输出 jar 中的 `en_us.json` 与 `zh_cn.json` 内容一致，避免游戏里出现英文与中文混排
- 占位符保护：`%s`、`%d`、`%1$s`、`%(name)s`、`{0}`、`§a` 颜色码、换行等，翻译后自动校验，不一致则保留原文
- 多服务商：大模型、无 Key 免费引擎、官方免费额度接口
- 可选 VMCT 词典（dict.vmct.top）作为术语参考，精确命中直接采用；查询结果缓存，下次秒开
- 本地缓存 + 断点续跑，重复文本不重复请求；取消后已完成的译文同样写入缓存
- 重新打包时保留全部 zip 条目顺序、时间戳与压缩方式，签名文件按需删除
- 打包先写临时文件并完整性校验，失败不会留下半成品 jar
- 支持自定义术语表（每行 `英文=中文`），只发送当前批次实际命中的术语
- Java 界面为扁平风，支持深色 / 明亮模式一键切换（记忆上次选择），内置 OPPO Sans 4.0 字体，零第三方依赖；Python 界面与 Java 界面共用同一核心

## 运行环境

| 用途 | 要求 |
|---|---|
| Python 界面 / 翻译核心 | Python 3.9+，仅标准库，无需安装任何 pip 包 |
| Java 界面 | Java 21+（`javac` / `java`） |

Java 界面本质上是 Python 核心的前端，运行 `TeaTool.jar` 时 **`teatool.py` 必须与 jar 放在同一目录**；界面字体从同目录的 `fonts/OPPO Sans 4.0.ttf` 加载，缺少该文件时会自动回退到系统字体。

## 快速开始

### 方式一：Python 界面

```bash
python teatool.py
```

### 方式二：Java 界面

双击 `启动Java版.bat`，或执行：

```bash
java -jar TeaTool.jar
```

> 如果双击 jar 没有反应，说明系统没有关联 Java，请使用 `启动Java版.bat`。

启动后：

1. 点击「浏览」选择模组 jar
2. 等待扫描完成，默认自动选中英文语言文件
3. 选择服务商并填写 Key（免费接口无需 Key）
4. 点击「开始汉化」
5. 输出文件位于输出目录，命名为 `原名-zhcn.jar`

## 支持的翻译服务

### 大模型（OpenAI 兼容，需要 Key）

| 服务商 | 默认地址 | 默认模型 |
|---|---|---|
| DeepSeek | `https://api.deepseek.com` | `deepseek-chat` |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-plus` |
| Kimi | `https://api.moonshot.cn/v1` | `kimi-k2-turbo-preview` |
| 腾讯元宝 | `https://tokenhub.tencentmaas.com/v1` | `hy4-flash` |

模型名可以手动输入；接口不支持 `response_format` / `temperature` 时会自动降级重试。

### 无 Key 免费接口

- MyMemory（默认优先，每日额度有限）
- Google
- Lingva
- SimplyTranslate
- 自定义接口（URL 模板 + JSON 字段路径）

「自动」模式会依次尝试；某引擎额度耗尽会自动停用并切换。Python 版可设置并发数加速（Java 界面固定为 1，避免触发限流）。设置环境变量 `MYMEMORY_EMAIL` 可提升 MyMemory 每日额度。

### 官方免费额度接口

| 服务商 | Key 格式 |
|---|---|
| 百度翻译 | `APPID:密钥` |
| 有道翻译 | `应用ID:应用密钥` |
| 腾讯云翻译 | `SecretId:SecretKey`（默认地域 ap-guangzhou） |

需要在对应平台注册并开通服务，免费额度以控制台为准。

## Key 与配置

- Python 版配置：`teatool_config.json`
- Java 版配置：`teatool_java.properties`
- 两者互相独立，均只保存在本机，已加入 `.gitignore`
- 勾选「记住」才会保存 Key；取消勾选可不在本地留存
- 翻译缓存位于用户缓存目录，**不会写入 mods / 输出目录**：
  - Windows：`%LOCALAPPDATA%\TeaTool\cache`
  - macOS：`~/Library/Caches/TeaTool`
  - Linux：`~/.cache/teatool`
- 旧版本遗留在输出目录的 `teatool_cache.json` / `teatool_vmct_cache.json` 会在下次运行时自动合并到新位置并删除

Python 版还支持环境变量：

```
DEEPSEEK_API_KEY
DASHSCOPE_API_KEY
MOONSHOT_API_KEY
HUNYUAN_API_KEY
BAIDU_TRANSLATE_KEY
YOUDAO_KEY
TENCENT_TMT_KEY
MYMEMORY_EMAIL
```

## 性能选项（Python 界面）

- **批大小**：每次发送给大模型的条目数，默认 100
- **并发**：免费 / 官方接口的并发线程数（大模型保持顺序请求，避免限流）
- **断点续跑**：复用 VMCT 词典缓存（`teatool_vmct_cache.json`）

## 构建与测试

```bash
# Java 界面
javac -encoding UTF-8 -d java-build java-src/*.java
jar --create --file TeaTool.jar --main-class TeaTool -C java-build .

# 核心自测（离线，不访问网络）
python tests/test_core.py
```

`tests/test_core.py` 会验证占位符校验、嵌套 jar 重写、官方中文合并、断点续跑、取消与命令行协议，
生成的临时文件位于 `.test-tmp/`，可随时删除。

### 发布到 GitHub

仓库已附带两个零依赖的小工具（仅用 Python 标准库）：

```bash
# 方式一：本机已有 Git
python tools/publish.py --user 你的用户名

# 方式二：本机没有 Git（纯 API 上传，需要 Personal Access Token）
set GITHUB_TOKEN=ghp_xxx
python tools/push_github.py --user 你的用户名 --create --push
```

两个脚本都会自动跳过 `teatool_config.json`、`teatool_java.properties`、缓存与构建产物，
不会把 API Key 推到远端。

## 目录结构

```
teatool.py              Python 界面 + 翻译/打包核心（含 --cli 模式）
TeaTool.jar             Java 界面（需与 teatool.py 同目录）
fonts/                  OPPO Sans 4.0 字体与授权说明（Java 界面使用）
java-src/               Java 源码
  TeaTool.java          主界面与交互（含明暗主题切换）
  Theme.java            明暗主题、字体与自绘控件
  Engine.java           Python 进程与协议
  JarScan.java          嵌套 jar 扫描与签名检测
  Store.java            配置存储
tests/test_core.py      核心逻辑离线自测
tools/                  发布辅助脚本（publish.py / push_github.py）
启动Java版.bat          双击启动 Java 界面
teatool_config.json     Python 配置（本机生成，已忽略）
teatool_java.properties Java 配置（本机生成，已忽略）
```

## 工作原理

1. 一次性读取 jar 及其嵌套 jar 的条目，解析语言文件（保留键顺序）
2. 跳过已有中文的条目，收集待翻译条目
3. 可选查询 VMCT 词典获取术语，精确命中直接采用
4. 分批调用所选服务翻译，自动校验占位符，失败项单独补译
5. 以英文文件为基准合并译文；若已有官方 `zh_cn.json`，则保留官方译法并补入缺失键
6. 重建 jar：保留全部条目顺序与时间戳，写入英文文件并同步 `zh_cn.json`
7. 校验输出 jar 后改名输出 `-zhcn.jar`

## 命令行模式（供 Java 界面调用）

```bash
python teatool.py --cli
```

stdin 每行 `key=URL编码后的值`（`entry=` 可重复，`end=1` 表示结束），stdout 为制表符分隔的事件行：
`LOG`、`STATUS`、`STATS`、`PROGRESS`、`ROW`、`OUTPATH`、`DONE`、`FAIL`。

## 常见问题

**免费接口额度不够？**
MyMemory 匿名额度较小，可设置 `MYMEMORY_EMAIL`，或改用大模型 / 官方接口。

**百度翻译报 54001？**
Key 格式应为 `APPID:密钥`，检查冒号与密钥是否填反。

**模组有嵌套 jar，会漏翻吗？**
不会。工具会递归扫描 `META-INF/jarjar/` 内的语言文件并写回。

**修改后模组加载失败？**
jar 若带签名，修改后签名失效。程序检测到 `META-INF/*.SF/.RSA/.DSA` 时会提示删除。

**会覆盖官方中文吗？**
不会。已有中文条目会保留，只补缺失部分；`zh_tw` 等其他语言文件不改动。
输出 jar 中的 `en_us.json` 会与合并后的中文内容一致，避免游戏界面英文中文混排。

**中途取消了怎么办？**
已完成的译文保存在 `teatool_cache.json`，下次运行会自动跳过，直接接着翻译。

## 免责声明

本项目仅用于个人学习与本地汉化。请遵守模组作者的分发许可，不要公开分发未经授权的模组文件。

## License

[MIT](LICENSE)

Java 界面使用了 [OPPO Sans 4.0](https://www.coloros.com/article/A00000074/) 字体，
字体版权归 Guangdong OPPO Mobile Telecommunications Corp., Ltd. 所有，
按 OPPO Sans Fonts License Agreement 随程序原样分发，授权全文见
[fonts/OPPO Sans 4.0 License Notice.txt](fonts/OPPO%20Sans%204.0%20License%20Notice.txt)。
