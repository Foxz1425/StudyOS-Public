# StudyOS

**一个拥有时间感的个人学习系统。**

StudyOS 是一个自托管的学习执行空间：把课程、任务、资料、学习记录、提醒与 AI 教练放到同一个有时间感的界面里。它基于开源项目 [StudyAtrium](https://github.com/lukislp/studylife) 二次开发，沿用 **AGPL-3.0-only**。

公开版本：`v5.3.17-sunset`（Sunset｜放学）。内置计划、教师、分数、资料与截图均来自**虚构演示数据**，不连接作者的服务器，也不包含真实学习记录、API Key、签名或生产数据库。

## 1. 产品简介

StudyOS 关心的不是“还能再排多少任务”，而是**此刻该做什么，以及做完之后留下了什么证据**。

- 六科备考计划可以预览、导入、调整与回滚。
- 今日页围绕当前课程状态呈现倒计时、下一步和资料入口。
- 今日／课表／记录构成一条短路径：看课、开始、记录、回看。
- AI 教练只读取结构化数据并给出建议；排课必须预览、由本人确认后才会写入。
- 没有 API Key、没有网络时，计划、任务、资料与记录仍可使用。

界面采用纸白朱砂与暖黑淡金两套主题。动效服务于时间感，不在静置页面持续消耗帧。

## 2. 最新界面展示

以下画面由公开版本的隔离演示实例生成；数据为虚构，不取自作者环境。

| 今日首页 | 上课状态 |
| --- | --- |
| <img src="docs/studyos/home.png" width="280" alt="今日首页（演示）"> | <img src="docs/studyos/class.png" width="280" alt="上课状态（演示）"> |

| 课间状态 | 记录页 |
| --- | --- |
| <img src="docs/studyos/break.png" width="280" alt="课间状态（演示）"> | <img src="docs/studyos/records.png" width="280" alt="记录页（演示）"> |

| 放学｜落日 · 夜航 | 放学｜落日 · 日间 |
| --- | --- |
| <img src="docs/studyos/sunset-night.png" width="280" alt="落日夜航主题（演示）"> | <img src="docs/studyos/sunset-day.png" width="280" alt="落日日间主题（演示）"> |

## 3. 核心功能

- **今日首页**：当前课程、下一节课、第一步任务、倒计时与快捷记录入口。
- **课程状态**：上课、普通课间、大课间、午休、课前准备、放学与无课状态由服务端课堂时钟统一计算。
- **课表**：七节固定作息，每节 50 分钟；每天六科各至少一节，余下一节按真实学习情况动态分配给数学、物理或化学。
- **学习记录**：统一记录当前课次的学习分钟、正确率、自述、卡点与视频续播位置；草稿始终绑定原课次。
- **自动排课**：本人明确开启后，只维护今天至未来 14 天；已完成、已计时、有真实记录或手工安排的任务不会被覆盖。
- **资料绑定**：任务引用稳定的资料目录与文件；未绑定就显示“待绑定”，不编造网盘链接或课程时长。
- **提醒**：Android 原生闹钟与通知，居家／图书馆／静默三种提醒模式；Web 负责设置与同步，系统通知由 Android 投递。
- **AI 学习教练**：一位总教练与六位学科教练；OpenAI 兼容接口由使用者自行配置。

## 4. 课程状态与动态视觉

默认课表固定为北京时间：

- 10:00–10:50、11:00–11:50、12:10–13:00、14:00–14:50、15:00–15:50、16:10–17:00、17:10–18:00。
- 普通课间 10 分钟，大课间 20 分钟，午休 13:00–14:00。
- 正常日 350 分钟，自然周全量 2450 分钟；不把多天预算堆到同一天，也不在课间或午休排学习。

课堂画布用六科八弦、时间刻度、书页／铃铛／茶杯等形态表达当前状态。状态变化才启动对应动效；静置、终态、隐藏页面与“减少动态”模式会停止逐帧循环。页面切换、卡片开合和状态过渡有明确的起止与可打断路径。

## 5. 放学落日设计

当完整教学日结束、当日有课且最后一节课已经结束后，今日页进入 **放学** 状态：

- 背景从课中画布收束为“落日”画面：日轮、弦线与低对比度暖色层次。
- 仅在真实最后一节课结束的实时边界，从末帧播放一次约 2.8 秒的转场，然后静止；刷新、重进、后台恢复或开启“减少动态”时直接显示终态，不重播。
- 日间主题是纸白朱砂，夜航主题是暖黑淡金；两套主题共用几何布局与无障碍语义。
- 放学只代表当日已到收束时刻：它不补记学习分钟，不自动写完任务，也不修改课表。

## 6. 快速开始

要求：Git、.NET 10 SDK；Node.js 仅用于可选的 JavaScript 回归。Android 客户端另需 JDK 17 与 Android SDK。

```bash
git clone --recurse-submodules https://github.com/Foxz1425/StudyOS-Public.git
cd StudyOS-Public
dotnet build StudyLife.sln -c Release
dotnet run --project src/StudyLife.Server
```

打开 <https://localhost:53963>。首次启动时控制台会输出一次性**安装码**；在 `/register` 使用它创建第一个账号（支持用户名密码，也支持通行密钥）。

### 使用内置演示计划

1. 打开 **备考方案**，先“预览导入”，确认内置演示计划没有校验错误后再应用。
2. 在 **今日** 载入示例首周任务，或到 **课表** 查看未来安排。
3. 示例计划使用 `2026-12` 的固定演示日期，用来稳定复现结构与截图；它不是“今天”的动态课表。真实使用时请配置自己的课程、日期与资料。

演示数据全部为虚构内容，详见 [docs/DEMO-DATA.md](docs/DEMO-DATA.md)。

## 7. 部署指南

公开仓库提供可自行构建、自行部署的源码，不提供作者的线上服务。最小自托管路径：

```bash
dotnet publish src/StudyLife.Server -c Release -r linux-x64 --self-contained true -o publish/studyos
```

1. 在服务器上为 `publish/studyos/app_data` 提供可写且持久化的目录（SQLite 数据库、备份与安装码在这里）；不要提交该目录。
2. 以普通用户运行服务，例如 `ASPNETCORE_URLS=http://127.0.0.1:5180 dotnet StudyLife.Server.dll`，由 Nginx 或同类反向代理终止 HTTPS 并转发到本机端口。
3. 为通行密钥与正确的外部地址设置 `Fido2__ServerDomain=你的域名` 和 `Fido2__Origins__0=https://你的域名`；反向代理需要传递 `Host`、`X-Forwarded-Proto` 与 `X-Forwarded-For`。
4. 首次注册前保留控制台输出的一次性安装码；注册后按备份策略备份 `app_data/studylife.db`。
5. 如果启用上游的容器／PostgreSQL 部署路径，可参考仓库原有的 `docker-compose.scale.yml`、`docs/SCALING.md` 与 `docs/ARCHITECTURE.md`；它们属于上游通用能力，不是本项目的官方托管方案。

生产使用前请把默认演示计划替换为自己的计划，并保留独立备份。不要将真实数据库、签名材料或密钥提交到 Git。

## 8. Android 使用方式

Android 原生壳位于 [`android/StudyOS-TWA`](android/StudyOS-TWA)，版本 **5.3.17 / 5317**。它承载同一套 Web 界面，并提供本地系统闹钟、通知通道、后台刷新与课堂 Live Update 入口。

1. 用 Android Studio 或 JDK 17 + Android SDK 36 构建 `android/StudyOS-TWA`。
2. 在 `local.properties` 写入 `studyos.server.url=https://study.example.org`，或在构建前设置环境变量 `STUDYOS_SERVER_URL`。该值是**默认 HTTPS 服务 origin**，必须是 HTTPS、不能带路径或查询参数。
3. 首次启动时，客户端也会显示原生“服务器地址”页面，输入并保存自己的 HTTPS 地址；之后可在应用信息页修改。修改地址会清除旧地址下的 WebView 会话、缓存与本地提醒凭据。
4. 重新进行账号登录。应用不会预置账号、API Key 或作者服务器。

```bash
cd android/StudyOS-TWA
./gradlew testDebugUnitTest      # Linux/macOS
gradlew.bat testDebugUnitTest    # Windows
```

公开 Release 不附带 Android APK：作者没有为本公开仓库建立独立的公开发布签名密钥，也不会复用私人密钥。请使用你自己的签名配置构建。Android 深链的 scheme/host 由构建时的默认地址写入 Manifest；运行中修改服务器地址后，WebView 与后台组件会跟随新地址，但系统深链仍只对应构建时配置的 host。地址校验支持域名和 IPv4，不支持 IPv6 字面量。详见 [android/README.md](android/README.md)。

## 9. AI 服务配置

AI 是可选能力。未配置 Key 时，教练页明确显示“尚未配置 AI”，计划、课表、记录与提醒仍可使用。

1. 进入 **AI 学习教练 → 设置**。
2. 填写 OpenAI 兼容服务的 Base URL、模型名与 API Key；也可以使用服务商提供的兼容网关。
3. 保存后 Key 只在服务端加密存储，只回显末几位；不写入日志、提示词或浏览器。实际模型能力与计费由你自己选择的服务商决定。
4. AI 的排课建议必须由本人确认后才写入；普通建议不会自动排课，也不会自动写掌握度。

本仓库不内置 Key，也不提供免费或托管的模型额度。

## 10. 数据隐私与安全

- **无真实数据**：仓库内的计划、目标、教师、资料与学习记录均为虚构演示内容。
- **无私人服务依赖**：Web 端只连接你部署的服务器；Android 首次启动必须由使用者配置自己的 HTTPS 服务地址。
- **无凭据**：不包含 API Key、数据库、备份、Keystore、签名密码或服务器凭据。
- **本地优先**：默认数据库是服务器内容目录下的 SQLite 文件；你可自行备份、导出或迁移。
- **AI 最小化**：AI 请求只发送必要学习上下文；不接收用户密码、API Key 或无关设备信息。
- **许可证义务**：AGPL-3.0-only 要求你在通过网络向他人提供修改后的服务时，按其条款提供对应源码。

## 11. 技术架构

| 层 | 实现 |
| --- | --- |
| 前端 | .NET 10、Blazor WebAssembly、PWA；单一课堂时钟 Store 与课堂组件 |
| 服务端 | ASP.NET Core、EF Core、SQLite（也保留上游 PostgreSQL 支持） |
| 共享逻辑 | 课堂状态、提醒事件、落日与动效策略的纯逻辑测试 |
| Android | Java WebView 壳、AlarmManager、通知通道、后台刷新与安全桥 |
| AI | OpenAI 兼容 HTTP 接口；用户自备服务与 Key |

```mermaid
flowchart LR
    Web["Blazor WASM / PWA"] --> API["ASP.NET Core API"]
    Android["Android WebView 壳"] --> Web
    API --> DB[("SQLite")]
    API --> Clock["EffectivePlanPolicy → 课堂时钟 → 今日/课表/记录"]
    API --> Coach["AI 教练：建议 → 预览 → 确认 → 撤销"]
```

更详细的模块边界见 [docs/STUDYOS-ARCHITECTURE.md](docs/STUDYOS-ARCHITECTURE.md)，接口语义见 [docs/INTERFACES.md](docs/INTERFACES.md)。

## 12. 开发与贡献

```bash
dotnet build StudyLife.sln -c Release
dotnet test StudyLife.sln -c Release --no-build

node --test tests/classroom-visual/geometry.test.mjs
node --test tests/classroom-visual/motion.test.mjs
node --test tests/classroom-visual/motion-activity.test.cjs
node --test tests/classroom-visual/long-press.test.mjs
node --test tests/reminder-sync/reminder-sync.test.cjs

python tools/check-i18n.py
python tools/check-date-formats.py
```

提交前请避免把凭据、真实学情、数据库、签名或本机路径写进代码与测试夹具。Android 使用 `./gradlew testDebugUnitTest`，不需要签名密钥即可运行 JVM 测试。

上游 StudyAtrium 的历史与社区文件尽量原样保留；本公开仓库的问题与改动请先在本仓库讨论，不要自动向上游投稿或提交 PR。

## 13. 已知限制

- 内置演示计划的日期固定为 2026 年 12 月，不能自动切换到“今天”；截图使用隔离实例的固定时间窗口呈现上课、课间与放学态。
- 公开仓库不提供 APK；Android 真机与 OEM 系统能力（特别是 ColorOS 流体云、锁屏与息屏外观、不同厂商的省电策略）只做到源码与 JVM／编译级验证，不宣称全部真机通过。
- 已实现的 120 Hz 自适应请求、Canvas 动效与停帧策略不构成“所有设备实际 120 Hz”的承诺；实际帧率取决于设备与系统版本。
- 原生 Android 深链的 host 是编译期 Manifest 配置；运行时切换服务器后，通知与 WebView 跟随新地址，但系统“用 StudyOS 打开”仍绑定构建时的 host。
- 公开版本保留上游 **StudyAtrium / StudyLife** 的部分命名空间、标题与文档；这些属于许可证归属与兼容层，不代表本仓库是上游官方版本。
- AI 质量、外部服务可用性与费用由使用者选择的服务商决定；本项目不提供托管 AI 服务。

## 14. 致谢与开源许可证

StudyOS 基于 [StudyAtrium / StudyLife](https://github.com/lukislp/studylife)（原作者 Lukas Körber 与贡献者）二次开发。原项目及本项目均以 [AGPL-3.0-only](LICENSE) 发布；上游的版权声明、贡献者信息、`THIRD-PARTY-NOTICES.md` 与字体许可（SIL Open Font License 1.1）均保留。详见 [ATTRIBUTION.md](ATTRIBUTION.md)。

上游 PR [#704](https://github.com/lukislp/studylife/pull/704) 的简体中文本地化记录属于上游合并历史，本仓库保留其来源说明，但本版本的构建、测试与截图以本仓库当前提交的实际执行结果为准。
