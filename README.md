# StudyOS

<p align="center">
  <img src="docs/studyos/brand-mark.png" width="96" height="96" alt="StudyOS">
</p>

<h3 align="center">面向自主学习与考试备考的个人学习操作系统</h3>

<p align="center">
  A self-hosted learning operating system for independent study and exam preparation.
</p>

<p align="center">
  <a href="LICENSE"><img alt="License: AGPL-3.0-only" src="https://img.shields.io/badge/license-AGPL--3.0--only-2f5d50"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-2f5d50">
  <img alt="Blazor WebAssembly" src="https://img.shields.io/badge/Blazor-WebAssembly-2f5d50">
  <img alt="SQLite" src="https://img.shields.io/badge/database-SQLite-2f5d50">
</p>

---

## 这是什么

StudyOS 是一套自托管的个人学习系统。它把**今天学什么、资料在哪里、学到了哪一步、下一步怎么调整**放进同一个环境，而不是散落在日历、网盘、聊天记录和十几个待办应用里。

它面向的是需要长期自主备考的人：固定六科、分阶段推进、每天有限的可支配时间、大量网课与资料、以及"计划完成"和"真正掌握"之间的差距。

StudyOS 基于开源项目 [StudyAtrium](https://github.com/lukislp/studylife) 二次开发，核心定位是**学习执行系统**，不是课程平台，也不是学生管理后台：

- **计划 ≠ 完成**：计划中的章节、看过的视频都不等于掌握；完成需要本人确认，掌握需要独立检测。
- **AI 只建议，不替你做主**：AI 学习教练可以提议排课与调整，但必须经过预览、确认，写入后可撤销。
- **资料先于任务**：每个学习任务都绑定稳定的资料入口；入口未绑定时明确标记"待绑定"，不生成假链接。
- **安静的界面**：不靠积分、勋章、排行榜驱动；只回答"现在该做什么"。

> 本仓库是 StudyOS 的**公开脱敏版本**。生产环境的学习数据、服务器信息、账号密钥与签名材料不在其中；内置的备考计划是**虚构演示数据**，详见 [docs/DEMO-DATA.md](docs/DEMO-DATA.md)。

## 界面

| 学习首页 | 今日执行 |
| --- | --- |
| ![学习首页](docs/studyos/desktop-home.png) | ![今日执行](docs/studyos/desktop-today.png) |

| 备考方案 | 资料准备 |
| --- | --- |
| ![备考方案](docs/studyos/desktop-studyplan.png) | ![资料准备](docs/studyos/desktop-prepare.png) |

| 七位 AI 学习教练 | 移动端 |
| --- | --- |
| ![AI 学习教练](docs/studyos/desktop-coach.png) | ![移动端今日](docs/studyos/mobile-today.png) |

截图来自本仓库内置演示数据的本地实例；AI 未配置时页面会明确提示，而不是假装可用。

## 核心能力

### 学习执行

- **今日执行闭环**：首页只呈现当前任务、剩余时间与下一步；一键开始、记录实际分钟、结束并填写结果。
- **周计划与课表**：按天查看已排、已完成与剩余容量；周计划可打印成纸质清单。
- **动态调整**：逾期但未开始的任务可以顺延；已开始、已完成、已计时或手工安排的任务不会被 AI 覆盖。
- **降档与保底**：正常日、降档、保底、休息四档，容量不足时优先减量，而不是把欠账堆到第二天。

### 备考规划

- **六科计划文档**：阶段、教学周、章节目标、课表模板、分数检查点都以可版本化的计划文档描述。
- **导入前预览**：导入计划前展示将创建的内容、校验问题与差异；重复导入同一版本不会产生重复任务。
- **成绩与掌握度分账**：原始分、赋分、排名分别记录；掌握度只来自独立检测（L0–L4），不由"看完视频"推导。
- **资料目录**：课程、讲义、检测卷、真题按资料库结构组织；文件夹绑定是继承关系，不等于其中每个文件已验证。

### AI 学习教练

- **七位教练**：一位总教练 + 六位学科老师，共享同一套服务商配置，但各自拥有独立的人设、上下文与对话记录。
- **确定性上下文预算**：按层级裁剪上下文，长对话在结束时生成结构化摘要，而不是无限追加历史。
- **排课需确认**：AI 生成的排课建议先进入预览，由本人确认后才在单个事务中写入；撤销不会删除真实学习记录。
- **失败不影响学习**：没有配置 Key、服务商不可用或额度耗尽时，计划、资料与记录仍然可用。

### 记录与复盘

- 学习记录、专注计时、笔记、统计与周报（复用 StudyAtrium 的成熟能力）。
- 通通行密钥（Passkey）或用户名 + 密码登录；支持多用户。
- Web Push 通知、数据导出与备份。

## 技术架构

```mermaid
flowchart LR
    subgraph Client["客户端"]
        WASM["Blazor WebAssembly\n(StudyLife.Client, PWA)"]
        Android["Android 原生 WebView 壳\n(独立仓库/安装包)"]
    end

    subgraph Server["ASP.NET Core (.NET 10)"]
        API["REST API\n(auth / plan / resources / coach)"]
        Coach["AI 教练编排\n上下文裁剪 / 工具校验 / 事务写入"]
        Worker["后台任务\n提醒 / 报表 / 备份 / 推送"]
        DB[("SQLite\n(EF Core, 91 条迁移)")]
    end

    subgraph External["外部服务（可选）"]
        LLM["OpenAI 兼容的 LLM 服务"]
    end

    WASM --> API
    Android --> WASM
    API --> DB
    API --> Coach
    Coach --> LLM
    Worker --> DB
```

| 层 | 技术 |
| --- | --- |
| 前端 | Blazor WebAssembly、PWA、27 种语言界面 |
| 后端 | ASP.NET Core、.NET 10、EF Core |
| 数据 | SQLite（默认）；上游同时支持 PostgreSQL |
| AI | 任意 OpenAI 兼容接口（默认 DeepSeek），Key 加密保存 |
| 部署 | 单进程自托管，`systemd` + `nginx` 即可；也保留上游的容器与 K8s 清单 |
| 客户端 | 渐进式 Web 应用；Android 为独立的原生 WebView 壳 |

## 快速开始

### 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download)（本仓库在 `10.0.404` 上验证）
- Git（`external/push-relay` 是 Git 子模块）
- 可选：Node.js 仅用于上游的无障碍测试

### 克隆与构建

```bash
git clone --recurse-submodules https://github.com/Foxz1425/StudyOS-Public.git
cd StudyOS-Public

dotnet build StudyLife.sln -c Release
```

### 运行

```bash
dotnet dev-certs https --trust   # 首次本地运行，信任开发证书
dotnet run --project src/StudyLife.Server
```

打开 <https://localhost:53963>。首次启动时，控制台会打印一次性**安装码**；在 `/register` 输入它即可创建第一个账号（推荐密码登录；也支持通行密钥）。

### 载入演示数据

1. 进入 **备考方案** → **预览导入** → 确认导入内置计划。
2. 回到 **今日** → 导入首周任务。
3. 得到六科、五个阶段、13 个教学周、31 条首周任务与 44 条资料占位。

演示数据全部为虚构内容，说明见 [docs/DEMO-DATA.md](docs/DEMO-DATA.md)。正式使用时应替换为自己的计划文档与资料入口。

### 配置 AI（可选）

进入 **AI 学习教练 → 设置**，填写 OpenAI 兼容的服务地址、模型名与 API Key。Key 经服务端加密后保存，不会下发到浏览器，也不写入日志与导出文件。

未配置时，教练页面会明确提示"尚未配置 AI"，其余功能不受影响。

## Android 客户端

StudyOS 的 Android 客户端是一个极简的原生 WebView 壳：固定简体中文、禁用 Service Worker、冷启动比对服务端版本并清理 HTTP 缓存、`target=_blank` 交给系统浏览器、注入安全区处理。

本公开仓库**不包含** APK、签名密钥与构建凭据；客户端作为独立工程维护，避免把生产签名材料带入开源仓库。

## 演示数据

- 内置计划是**虚构数据**：示例考生、示例老师、示例分数、示例资料目录，不对应任何真实考生。
- 目标分、参考分、资料标签、首周任务全部由脚本生成，不含生产库导出的任何记录。
- 计划文档使用与真实部署相同的格式；更换为自己的计划时不需要改代码。
- 详细边界与替换方法见 [docs/DEMO-DATA.md](docs/DEMO-DATA.md)。

## 工程与质量

本仓库在发布前执行的实际检查（Windows 11 / .NET 10.0.404）：

| 检查 | 结果 |
| --- | --- |
| Release 构建 `dotnet build StudyLife.sln -c Release` | 0 警告 / 0 错误 |
| 全量自动化测试（Shared / Client / Server / TTS） | 4,536 项通过，0 失败 |
| i18n 表一致性 `python tools/check-i18n.py` | 通过（32 组表 × 27 种语言） |
| 日期格式检查 `python tools/check-date-formats.py` | 通过 |
| 代码格式 `dotnet format --verify-no-changes` | 通过 |
| 许可证与 REUSE 合规 | 保留上游版权声明与第三方许可清单 |
| 干净数据库初始化 | 91 条迁移、57 张表、`integrity_check=ok` |
| 本地沙盒启动 | `/healthz/ready`、`/api/system/version`、`/login` 均 200 |

测试命令：

```bash
dotnet test tests/StudyLife.Server.Tests/StudyLife.Server.Tests.csproj -c Release
dotnet test tests/StudyLife.Client.Tests/StudyLife.Client.Tests.csproj -c Release
dotnet test tests/StudyLife.Shared.Tests/StudyLife.Shared.Tests.csproj -c Release
dotnet test tests/StudyLife.Tts.Tests/StudyLife.Tts.Tests.csproj -c Release
```

> 测试通过不等于真实使用验收。本仓库的验收范围是：构建、自动化测试、干净数据库初始化、本地沙盒渲染与演示数据导入；真机、生产部署与外部 AI 服务不在公开验收范围内，也未宣称通过。

## 与上游 StudyAtrium 的关系

StudyOS 是 [StudyAtrium](https://github.com/lukislp/studylife)（原名 StudyLife）的二次开发版本：

- **上游基线**：`lukislp/studylife` 的 `v4.10.0` 提交 `2f9823a8`。
- **保留**：上游 Git 历史、许可证、版权声明、第三方许可清单、基础设施文档与社区文件。
- **新增**：六科备考计划、资料绑定、今日执行闭环、AI 七教练与排课确认/撤销、移动端课表、中文本地化等。
- **未包含**：生产环境数据、服务器配置、Android 签名与安装包。

上游项目与作者不为此分支背书；本分支的问题与 PR 指向上游仓库时，请遵守上游的贡献流程。

### 上游开源贡献

- PR [#704 Simplified Chinese Localization](https://github.com/lukislp/studylife/pull/704) 已于 **2026-12-04** 合并。
- 内容：29 张本地化资源表、1,490 个翻译键、51 个变更文件；上游合并前运行了 4,622 项本地测试。
- 合并提交：`5090558969b4732488a6f34dd04e0909d1229628`。
- 以上数字属于上游仓库的合并记录，**不是**本公开版本的测试结果；本版本的测试结果见上一节。

## 宣传片

宣传片的剧本、叙事与旁白由作者本人控制，本仓库仅预留素材位置（`docs/studyos/`）。当前没有对外视频地址，也不虚构播放链接。

## 隐私与许可

- **隐私**：本仓库不包含真实学习记录、成绩、目标分数、网盘链接、服务器地址、账号凭据或 API Key。内置数据为虚构演示数据。
- **许可**：许可证为 [AGPL-3.0-only](LICENSE)，与上游一致。你可以使用、研究、修改和分发本项目；若修改后作为网络服务向他人提供，必须向其提供对应源代码。
- **署名**：上游版权归 Lukas Körber 与 StudyAtrium 贡献者所有；StudyOS 的新增部分同样以 AGPL-3.0-only 发布。第三方组件许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- **商标**：StudyAtrium 是其作者的标识；本分支不使用其名义宣传，也不代表上游立场。

## 已知限制

- 界面中仍有部分来自上游的 `StudyAtrium` 名称与内部命名空间（例如浏览器标题），不影响功能；完整品牌替换不在本次公开范围内。
- 内置演示计划的日期固定为 2026 年 12 月；它不是动态生成的"今天"，用于稳定复现截图与验收。
- AI 教练需要自备 OpenAI 兼容服务；本仓库不附带 Key，也不提供托管服务。
- WebView 内的 Web Push 与通行密钥不可用；原生通知需另行配置。
- 本仓库是作品展示与可运行源码，**不承诺长期维护、商业支持或未来版本计划**。

## English

StudyOS is a self-hosted learning operating system for independent study and exam preparation, built on [StudyAtrium](https://github.com/lukislp/studylife). It combines a six-subject study plan, resource binding, a daily execution loop, records and review, and seven AI coaches whose scheduling proposals require explicit confirmation and can be undone.

The goal is to answer one question well: **what should I do now, and what is the evidence that I actually learned it?**

This public repository is a desensitized snapshot: no real study records, scores, credentials, server details, or signing material. The bundled study plan is fictional demo data (see [docs/DEMO-DATA.md](docs/DEMO-DATA.md)).

```bash
git clone --recurse-submodules https://github.com/Foxz1425/StudyOS-Public.git
cd StudyOS-Public
dotnet build StudyLife.sln -c Release
dotnet run --project src/StudyLife.Server
```

Licensed under AGPL-3.0-only. Upstream copyright belongs to the StudyAtrium authors.
