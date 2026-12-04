# TeaTool

Minecraft 模组 jar 汉化工具，提供 **Python 图形界面** 与 **Java Swing 深色界面** 两种前端，翻译与打包逻辑复用同一套 Python 核心。

把模组 jar 里的英文语言文件翻译为简体中文，并重新打包为 `原名-zhcn.jar`，原 jar 不会被修改。

## 功能特性

- 自动扫描 `assets/*/lang/*.json`，支持 `META-INF/jarjar/*.jar` 内的嵌套语言文件（最多 3 层）
- 已有官方中文会保留，只翻译缺失或仍为英文的条目
- 占位符保护：`%s`、`%d`、`%1$s`、`%(name)s`、`{0}`、`§a` 颜色码、换行等，翻译后自动校验，不一致则保留原文
- 多服务商：大模型、无 Key 免费引擎、官方免费额度接口
- 可选 VMCT 词典（dict.vmct.top）作为术语参考，精确命中直接采用
- 本地缓存 + 断点续跑，重复文本不重复请求
- 重新打包时保留全部 zip 条目与压缩方式，签名文件按需删除
- 支持自定义术语表（每行 `英文=中文`）
- Java 界面为深色扁平风，零第三方依赖

## 运行环境

| 用途 | 要求 |
|---|---|
| Python 界面 / 翻译核心 | Python 3.9+，仅标准库，无需安装任何 pip 包 |
| Java 界面 | Java 21+（`javac` / `java`） |

Java 界面本质上是 Python 核心的前端，运行 `TeaTool.jar` 时 **`teatool.py` 必须与 jar 放在同一目录**。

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

「自动」模式会依次尝试；某引擎额度耗尽会自动停用并切换。设置环境变量 `MYMEMORY_EMAIL` 可提升 MyMemory 每日额度。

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

## 构建 Java 界面

```bash
javac -encoding UTF-8 -d java-build java-src/*.java
jar --create --file TeaTool.jar --main-class TeaTool -C java-build .
```

## 目录结构

```
teatool.py              Python 界面 + 翻译/打包核心（含 --cli 模式）
TeaTool.jar             Java 界面（需与 teatool.py 同目录）
java-src/               Java 源码
  TeaTool.java          主界面与交互
  Theme.java            深色主题与自绘控件
  Engine.java           Python 进程与协议
  JarScan.java          嵌套 jar 扫描与签名检测
  Store.java            配置存储
启动Java版.bat          双击启动 Java 界面
teatool_config.json     Python 配置（本机生成，已忽略）
teatool_java.properties Java 配置（本机生成，已忽略）
```

## 工作原理

1. 扫描 jar 内语言文件，读取英文 JSON 并保留键顺序
2. 避开已有中文，收集待翻译条目
3. 可选查询 VMCT 词典获取术语，精确命中直接采用
4. 分批调用所选服务翻译，自动校验占位符
5. 生成 / 合并 `zh_cn.json`（或按源文件命名规则），用中文内容覆盖 `en_us.json`
6. 逐条复制原 zip 条目并替换目标文件，输出 `-zhcn.jar`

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

## 免责声明

本项目仅用于个人学习与本地汉化。请遵守模组作者的分发许可，不要公开分发未经授权的模组文件。

## License

[MIT](LICENSE)
