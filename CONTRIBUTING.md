# Contributing to MacDock

> 中文贡献与分支管理指南请见 [CONTRIBUTING.zh-CN.md](CONTRIBUTING.zh-CN.md)。

Thank you for contributing to MacDock! Please follow the branch workflow and coding guidelines below so Pull Requests can be reviewed and merged cleanly.

## Branch Strategy

This repository follows a standard GitHub two-branch release model:

| Branch | Purpose | Rules |
| :--- | :--- | :--- |
| `main` | Stable, release-ready code (tagged for GitHub Releases) | Protected: merge via PR only (from `develop` or `hotfix/*`), CI must pass, no force push |
| `develop` | Default integration branch for ongoing development | Protected: merge feature/fix PRs here first, CI must pass, no force push |
| `feat/<topic>` | New features or enhancements (branched from `develop`) | PR into `develop` |
| `fix/<topic>` | Bug fixes (branched from `develop`) | PR into `develop` |
| `docs/<topic>` | Documentation and localization updates (branched from `develop`) | PR into `develop` |
| `refactor/<topic>` | Code refactoring and performance improvements (branched from `develop`) | PR into `develop` |
| `hotfix/<topic>` | Urgent fixes for production releases (branched from `main`) | PR into `main`, then sync back into `develop` |

## Contribution Workflow

1. **Fork** this repository on GitHub and clone your fork locally.
2. Create a working branch from `develop`:
   ```bash
   git fetch origin
   git checkout -b feat/your-feature origin/develop
   ```
3. Make focused, clean changes in `mac-dock/` or `installer/`.
4. **Strict C# 5 compatibility**: MacDock targets `.NET Framework 4.x` (`csc.exe` `/langversion:5`). Do **not** use C# 6+ syntax (`?.`, `$"..."`, `out var`, `nameof`, expression-bodied members `=>`).
5. Build and verify locally on Windows 10 / 11:
   ```powershell
   powershell -ExecutionPolicy Bypass -File installer\build-all.ps1
   ```
   Ensure `mac-dock\check-icon.ps1` passes with zero errors.
6. Push your branch to your fork and open a **Pull Request targeting `develop`** (or `main` only for `hotfix/*`).

## Hygiene & Security

- Open an issue first before starting large architectural changes.
- Do not commit build outputs (`.exe`, `.zip`), logs, IDE folders (`.idea/`), secrets, or personal `dock.txt` data.
- For security issues, see [SECURITY.md](SECURITY.md).
