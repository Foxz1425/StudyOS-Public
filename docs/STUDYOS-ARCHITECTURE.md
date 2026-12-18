# StudyOS 现行架构（v5.3.17 Sunset）

本文描述公开版本当前代码。更细的上游架构和历史设计见 [ARCHITECTURE.md](ARCHITECTURE.md)；接口语义见 [INTERFACES.md](INTERFACES.md)。

## 1. 系统边界

- **服务端**：ASP.NET Core / .NET 10，EF Core + SQLite（保留 PostgreSQL 支持）。`Gaokao` 是学习计划与学习执行领域层。
- **Web 客户端**：Blazor WebAssembly PWA；桌面与手机共享组件。手机上用“今日 / 课表 / 记录”三入口与“更多”。
- **Android**：`android/StudyOS-TWA` 是 Java WebView 壳，`android/core-only-d4` 是纯 Java 的提醒同步与校验核心。默认服务器地址为空占位，由使用者在首次启动或构建时配置自己的 HTTPS origin。
- **数据**：内置的 `studyos-demo-*.json|md` 是虚构演示数据；真实数据只在使用者自己的部署中。

## 2. 计划、作息与课堂状态

- `EffectivePlanPolicy` 是生效政策的单一来源。v5.3.14 起执行固定七节作息：10:00–18:00，每节 50 分钟；正常日 350 分钟、每周 2450 分钟；午休 13:00–14:00。
- 每天六科各至少一节，余下一节按当前反馈动态给数学、物理或化学；不写死固定科目顺序。
- `CoreOnlyReminderSnapshotService` 从真实的 `Sessions`、`PlanLaunchTasks`、成功自动排课覆盖、政策午休和生效教师生成课堂状态。状态包括 `BeforeClass`、`InClass`、`WrapUp`、`Break`、`LunchBreak`、`Preparation`、`AfterSchool`、`NoClass`、`Unknown`。
- `AfterSchool` 只在一个完整教学日有课、且当日最后一节有效课程的 `EndsAt` 已过时成立；它不写死 18:00。`DismissalAt` 仅用于提醒配置。
- 教师只有在状态为 `verified` 时才作为确认教师返回；其余仅返回 `TeacherCandidate` / `TeacherStatus`。未命中政策的课程才回退旧 `PlanSubjects`。

## 3. 自动排课与反馈

- `PlanAutoScheduleService` 与 `PlanAutoScheduleHostedService` 在用户明确开启后，启动时补跑、每日 05:00（Asia/Shanghai）检查，维护今天至未来 14 天；不一次写满全年，也不调用 AI。
- 确定性排课遵守固定七节课节、六科覆盖、日／周容量与未完成任务的顺延规则；已完成、已开始计时、有真实反馈、手工安排或已确认任务受保护。
- AI 的排课建议经过校验、预览、确认后在一个事务内应用，并可撤销。普通 AI 建议不会自动排课或写掌握度。
- D5 统一反馈以 `CoreOnlyFeedbackRecords` / `CoreOnlyFeedbackSubmissions` 为准；旧 `PlanLaunchTasks` 的反馈只读回退。同一课次只计一次，草稿绑定原课次，跨课不会丢回原课。

## 4. 课堂呈现与 Sunset

- 客户端使用单例 `ClassroomClockStore` 与单一 `ClassroomExperience`，让今日与课表共享状态，不在切换视图时重置时钟。
- 六科画布共用几何构建器；八弦、时间点、书页／铃铛／茶杯按真实学科和当前状态绘制。动效由真实过渡触发，在终态、隐藏、后台与“减少动态”时停止 rAF；倒计时更新只在显示文本改变时写 DOM。
- Sunset 在真实最后一节课结束边界从当前末帧播放一次落日转场，约 2.8 秒后停止并保持静态；刷新、重进、后台恢复或减少动态时直接进入终态，不重播。主题有纸白朱砂（日间）与暖黑淡金（夜航）两套。
- 页面、详情、提醒条与拖拽交互动效使用可打断的 Web Animations / FLIP 与明确的状态收尾；没有在空闲页面维持逐帧 Java 或浏览器动画循环。

## 5. 提醒与 Android

- 服务端提供提醒快照；Web 只做设置、同步与状态显示。Android 用 AlarmManager、通知通道和设备后台任务负责投递。
- 三种提醒模式：居家（录音铃声）、图书馆（无声，按事件短震或仅通知）、静默（仅视觉通知）。模式与通道偏好保存在设备本地；切换不重排课程或重复注册提醒。
- D4 `ReminderWebBridge` 只接受当前配置 origin 的主框架消息，消息有类型、大小与白名单校验；设备凭据由 Android Keystore 保护。
- Android 首次启动显示服务器地址页面，仅接受 HTTPS origin。修改地址会清理旧地址的原生计划、闹钟、凭据与 WebView 存储。深链 host 在构建时通过 Gradle `manifestPlaceholders` 写入；运行时地址修改不会重写 Manifest。

## 6. 安全与数据

- 认证沿用上游的多用户模型：通行密钥或用户名密码；会话仅存于浏览器本地并由请求头携带。登录页、备份与数据库恢复等敏感入口沿用上游保护。
- AI API Key 由服务端加密存储，仅回显末位；服务端不会把用户 Key 写入日志或返回客户端。没有 Key 时除 AI 外的核心学习流程仍可运行。
- 备份、导出与恢复属于上游通用能力；自托管者应使用独立的服务器目录保存 SQLite、备份与密钥，不要提交到 Git。
- 公开仓库的 CI 只做构建、四套 .NET 测试与两项文本一致性检查；JavaScript 与 Android JVM 测试可在本地按 README 命令运行。
