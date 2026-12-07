# MacDock 贡献与分支管理指南

> English version: [CONTRIBUTING.md](CONTRIBUTING.md)

欢迎参与 MacDock 的开发与优化！为了保证主干稳定、协作清晰，本仓库采用标准的 GitHub 分支管理规范，请按以下流程进行开发与提交。

## 一、分支管理模型

| 分支名 | 用途 | 合并与保护规则 |
| :--- | :--- | :--- |
| `main` | **稳定发布分支**，始终处于可编译、可发布状态，对应 GitHub Releases | 受保护：禁止强推与删除，仅通过 PR 从 `develop`（发版）或 `hotfix/*`（紧急热修）合入，需通过 CI 构建检查 |
| `develop` | **日常开发集成分支**，汇聚新功能、Bug 修复与体验优化 | 受保护：禁止强推与删除，所有日常开发 PR 均合入此分支，需通过 CI 构建检查 |
| `feat/<主题>` | 新功能开发（从 `develop` 拉出，例如 `feat/island-lyrics`） | 提交 PR 合入 `develop` |
| `fix/<主题>` | Bug 修复（从 `develop` 拉出，例如 `fix/tray-click`） | 提交 PR 合入 `develop` |
| `docs/<主题>` | 文档与多语言翻译更新（从 `develop` 拉出） | 提交 PR 合入 `develop` |
| `refactor/<主题>` | 代码重构与性能优化（从 `develop` 拉出） | 提交 PR 合入 `develop` |
| `hotfix/<主题>` | 线上版本紧急修复（从 `main` 拉出） | 提交 PR 合入 `main`，合并后同步回 `develop` |

## 二、标准开发提交流程

1. **Fork 本仓库**到你自己的 GitHub 账号，并克隆到本地：
   ```bash
   git clone https://github.com/<你的用户名>/MacDock.git
   cd MacDock
   git remote add upstream https://github.com/chashiheng-byte/MacDock.git
   ```
2. **从 `develop` 拉取最新代码并创建开发分支**：
   ```bash
   git fetch upstream
   git checkout -b feat/你的功能名 upstream/develop
   ```
3. **编写代码与本地验证**：
   - **必须严格遵循 C# 5 语法**：项目使用 `.NET Framework 4.x` 编译器（`/langversion:5`），**请勿使用** `?.`、`$"..."`、`out var`、`nameof`、属性表达式体 `=>` 等 C# 6+ 语法。
   - **本地编译与打包验证**（不会影响正在运行的程序）：
     ```powershell
     powershell -ExecutionPolicy Bypass -File installer\build-all.ps1
     ```
   - 确认 0 编译错误，且 `mac-dock\check-icon.ps1` 校验通过。
4. **提交规范**：
   - 保持单次 PR 聚焦一个小主题，提交信息清晰说明改动点；
   - 禁止提交编译产物（`.exe` / `.zip`）、运行日志、IDE 配置目录（`.idea/`）以及个人 `dock.txt` / 密钥数据。
5. **推送分支并发起 Pull Request**：
   ```bash
   git push -u origin feat/你的功能名
   ```
   在 GitHub 上发起 Pull Request，**目标分支选择 `develop`**，按 PR 模板填写测试说明（如涉及 UI 改动请附上截图），等待 GitHub Actions 自动构建通过与维护者审核合并。

## 三、版本发布流程（维护者参考）

1. 在 `develop` 分支充分测试稳定后，发起 `develop -> main` 的 Release PR 并合并；
2. 在 `main` 分支运行 `installer\build-all.ps1` 生成 `release\MacDock-Setup.exe` 与 `release\SHA256SUMS.txt`；
3. 为 `main` 创建语义化标签（如 `v3.4.1-zh.2`）并推送，在 GitHub Releases 发布安装包。
