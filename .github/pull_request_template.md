## 变更说明 / Description

<!-- 请简要说明本次 PR 解决的问题或新增的功能，若有关联 Issue 请填写 Closes #编号 -->

## 目标分支确认 / Target Branch

- [ ] 日常功能开发 / Bug 修复已选择合入 **`develop`** 分支
- [ ] 仅正式发版或紧急热修（`hotfix/*`）才合入 **`main`** 分支

## 变更类型 / Type of Change

- [ ] 新功能 (`feat`)
- [ ] 问题修复 (`fix`)
- [ ] UI / 交互优化 (`style` / `perf`)
- [ ] 重构 (`refactor`)
- [ ] 文档 / 翻译 (`docs`)
- [ ] 构建 / CI / 工具 (`chore`)

## 测试与检查清单 / Checklist

- [ ] 严格遵守 C# 5 语法规范（不使用 `?.`、`$"..."`、`out var`、`nameof`、表达式体属性 `=>`）
- [ ] 本地编译 `MacDock.exe` 通过且 `mac-dock/check-icon.ps1` 检查通过
- [ ] 已在 Windows 10 / 11 实机验证界面与交互（如有 UI 改动建议附上前后对比截图）
- [ ] 未提交 `.exe`、日志、个人配置（`dock.txt`）或 `.idea/` 等本地文件
