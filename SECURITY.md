# 安全策略

StudyOS 是 [StudyAtrium](https://github.com/lukislp/studylife) 的个人二次开发分支，作为公开作品展示与可运行源码提供，**不承诺安全响应 SLA，也不提供商业支持**。

## 报告问题

- **本分支新增代码**（计划导入、资料绑定、AI 教练与排课）的问题：请通过本仓库的 GitHub Security Advisories 私下报告；如果该渠道不可用，请开一个不含敏感细节的 issue 说明"需要私下沟通"。
- **上游组件**（认证、推送、同步、基础设施）的问题：请同时报告给 [上游项目](https://github.com/lukislp/studylife/security/advisories/new)，上游的修复会更快到达所有分支。

请不要在公开 issue 中粘贴可被利用的细节、真实数据、凭据或服务器地址。

## 范围说明

- 本仓库不包含生产部署、真实数据库、账号凭据或 Android 签名材料；与这些资产相关的问题不在本仓库范围内。
- 演示数据是虚构的，其中的"资料链接"从未存在，也不应被当作真实地址。
- 自托管部署的安全加固（TLS、反向代理、备份、密钥管理）由部署者负责；上游的 `docs/SECURITY-ASSURANCE.md` 与 `docs/ARCHITECTURE.md` 可作为参考。
