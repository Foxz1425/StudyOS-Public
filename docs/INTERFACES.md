# StudyOS 接口边界（现行说明）

> 机器可读契约以构建生成的 [`api/openapi.json`](api/openapi.json) 为准（OpenAPI 3.1.1 `StudyLife.Server | v1`）。本文补充数据真源、幂等、兼容与安全语义，适用于 V5.3.17 Sunset。`docs/core-only/` 的阶段报告是历史证据，其中部分“旧页面仍写旧字段/新页未实现”等描述已被 V5.3.5+ 取代。

## 1. 认证与通用规则

- 除登录、系统版本、健康检查等公开端点外使用既有会话认证；设备同步使用独立最小权限 `srd_` 设备令牌。令牌只放认证头，不写 URL、日志或正文。
- 时间戳传输 UTC，课堂/计划/提醒按 Asia/Shanghai 解释，区间含始不含终。`/api/system/version` 返回 `1.0.0+<commit>`。

## 2. 计划、排课与日历

| 边界 | 语义 |
| --- | --- |
| `GET /api/studyplan`、`GET /api/studyplan/day?date=` | 有效计划、阶段、任务/资源/绑定与进度；课程、教师、首步、验收、资源线索均由真实数据驱动。 |
| 个人政策与设置 | 作息/容量归 `Settings` 与 `EffectivePlanPolicy`；变更须同步未来已写课表、AI 日卡与规则并保留历史。 |
| `/api/studyplan/auto-schedule*` | 自动排课状态、开启/暂停/运行/撤销/变更。首次明确开启后启动补跑、每日 05:00 检查，只维护今天至 +14 天且不越过考前一天；真实记录/计时/手工/已确认任务受保护。 |
| AI 排课预览→应用→回滚 | 变更集 `draft` 确认时在事务中按当前日历重验并认领；应用/回滚保留真实记录，不修改被保护任务；普通建议不自动写入。 |
| 下一周建议接口 | V5.3.2 手动生成入口为历史兼容；现行 V5.3.4+ 主机制是用户首次开启的自动滚动排课。 |

## 3. 课堂时钟、教师与提醒快照

| 边界 | 语义 |
| --- | --- |
| `GET /api/class-clock/status` | `CoreOnlyReminderSnapshotService` 读取真实 `Sessions`、`PlanLaunchTasks`、成功覆盖与个人政策，计算 `BeforeClass / InClass / WrapUp / Break / LunchBreak / Preparation / AfterSchool / NoClass / Unknown`。只有完整日覆盖、成功 horizon 与政策午休可得出确定状态。 |
| 教师字段 | 生效 V5 政策的教师与状态优先；只有 `verified` 填 `Teacher`，其余仅 `TeacherCandidate/TeacherStatus`；未命中政策才回退旧 `PlanSubjects`。 |
| `GET /api/reminder-sync/snapshot` | 需会话认证，返回提醒计划版本与 occurrence/事件；设备侧快照由 D4 加密缓存。 |
| `/api/reminder-sync/devices*` | 设备列表、当前设备撤销、后台授权/轮换；仅安全元数据，不返回密钥/令牌明文，按账号隔离。 |
| 本地原生桥 | 仅可信 HTTPS 主框架、严格白名单与类型/长度校验。V5.3.7 新消息：`motion-state`、`open-native`（`app_info` / `startup_background`）、`delayed-test`（15/30/60 秒）、`delayed-test-cancel`、`test-ack`（显式 seen/heard）、`self-test`。未知消息拒绝。 |
| 测试通知 | 即时测试沿用预览 ID 7302；延时测试独立 7303 与专用 tag，单次精确闹钟，不写真实提醒计划/ledger/学习数据。时间线分开记录 plan/trigger/posted/systemActive/userSaw/userHeard/click/outcome，不得自动推断看到或听见。 |

## 4. 统一反馈与统计

| 边界 | 语义 |
| --- | --- |
| `POST /api/core-only/feedback/lessons/{lessonId}/submissions` | 新账本唯一写入口；lessonId 为 `s:<sessionId>` 原课次；`submissionId` 幂等，`expectedRevision` 乐观并发更正；撤课只读不可写。 |
| `/api/core-only/feedback/lessons/{lessonId}/stats`、`/history`、月度历史/未登记 | 同一原课次去重，D5 明确值优先并保留 0 与未知区别；旧 `PlanLaunchTasks` 只读回退不改写；无法放置的旧记录单列，不计任何一天。 |
| 草稿/自动保存 | 草稿 key 绑定账号+原课次，跨节/换课仍写回原课次；倒计时结束、打开通知、进入课堂不自动计分钟、完成或掌握。 |
| 自动排课/AI 保护谓词 | 读取同一 `LegacyFeedbackEvidence` 与 D5 记录；只替换未触碰自动任务，保留完成/已计时/有反馈/手工/已确认项。 |

## 5. 兼容与非目标

- 旧固定首周种子仅历史；自动排课读取真实覆盖、阶段/专题政策，不把计划当完成。2026-12-31 后按阶段目标与内嵌专题目录推进，AI 提议专题需确认。
- 单条笔记 `/api/notes` 与反馈 `selfNote` 非同一模型；当前 AI 上下文不把 `selfNote` 当已接入笔记。
- 网盘仅存用户手动绑定链接/角色，不下载内容、不读播放位置、不虚构题号/资料或打开结果。
- 本文描述当前源码中的接口；部署、数据库与运维说明不在本仓库中。
