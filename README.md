# AI 运维工具箱

> Windows 上的单文件桌面工具，把 [Pi coding agent](https://github.com/earendil-works/pi) 生态的
> 日常运维收进一个窗口：检查更新、升级组件、管理技能。

## ⬇️ 直接下载（不想自己编译的看这里）

| 平台 | 文件 | 说明 |
|---|---|---|
| **Windows 免安装** | [AiOpsToolbox-v1.2.0-win64-portable.exe](https://github.com/andersonhobbes88-boop/ai-ops-toolbox/releases/download/v1.2.0/AiOpsToolbox-v1.2.0-win64-portable.exe) | 双击即用，不需要管理员权限，不写注册表，放 U 盘也能跑 |

> 📦 [**查看所有版本 / Release 页面**](../../releases)

**系统要求**：Windows 10 / 11，自带 .NET Framework 4.x 即可，无需安装其他运行时。

**首次运行被拦怎么办**：exe 没有代码签名，Windows SmartScreen 会提示「未知发布者」——
点「更多信息」→「仍要运行」；或右键 exe → 属性 → 底部勾「解除锁定」→ 确定。

![运维页](docs/screenshots/ops.png)

## 它解决什么问题

用 Pi 一段时间后会积累一堆需要手动维护的东西：

- Pi 本体、Pi Web、飞书 CLI、各种扩展插件，各自有各自的升级命令
- 装了几十个技能，想看看装了哪些、哪些禁用了、有没有更好的
- Pi Web 被托盘托管，升级时文件被占用，得先停服务

这个工具把这些操作集中到两个标签页里，每一步都有实时输出。

![技能管理](docs/screenshots/skills.png)

## 功能

### 运维

| 功能 | 做什么 |
|---|---|
| 检查全部更新 | 对比 Pi / Pi Web / 飞书 CLI / 扩展插件与 npm 最新版，只读 |
| 更新 Pi 本体 | `pi update` |
| 更新 Pi Web | 退出托盘 → 安装 → 重启托盘 → 验证（自动处理文件占用） |
| 更新飞书 CLI + 技能 | `lark-cli update` + `npx skills update` |
| 更新 Pi 插件 | `pi update --extensions` |
| 飞书登录 / 续期 | 程序内显示二维码，扫码授权 |
| 清理临时文件和缓存 | `%TEMP%` 垃圾 + npm 缓存 / npx 副本 |
| 版本一览 | 各组件当前版本 + Pi Web 运行状态 |

### 技能管理

- **已安装**：扫描 `~/.agents/skills`，显示名称 / 来源 / 启用状态
  - 双击切换启用禁用（改名 `SKILL.md` ↔ `SKILL.md.disabled`，可逆）
  - 右键：打开目录、在 skills.sh 查看、删除
- **搜索**：检索 [skills.sh](https://skills.sh) 的技能库
  - 支持中文关键词（自动扩展成英文再搜）
  - 选中显示介绍原文 + 中文翻译
  - 已安装的标绿
  - Ctrl 多选批量安装

## 三步上手

1. **下载**：点上面的表格，或者去 [Releases](../../releases) 挑版本
2. **双击运行**（文件名可以随意改）
3. **首次打开**：顶部会显示检测到的 Pi / Pi Web / 飞书 CLI 版本

单文件约 80 KB，免安装，不留痕迹（配置只写 `%LOCALAPPDATA%\AIOpsToolbox\`）。

## 从源码构建

需要 **.NET Framework 4.x**（Windows 10/11 自带），**不需要装 SDK**——用系统里的 `csc.exe` 编译：

```bat
build.bat
```

产物是 `AiOpsToolbox.exe`，改个名就能用。

## 依赖的命令行工具

这些是**可选**的——只有对应功能需要：

| 工具 | 用到的功能 |
|---|---|
| `pi` | 所有 Pi 相关功能、版本检查 |
| `pi-web` | Pi Web 更新、状态查询 |
| `lark-cli` | 飞书 CLI 更新、登录续期 |
| `npx`（Node.js） | 技能安装、技能搜索 |
| `python` | 技能描述中文化（可选功能） |

工具会检测不到时给出提示，不会崩溃。

## 配置文件

运行时数据存放在 `%LOCALAPPDATA%\AIOpsToolbox\`：

| 文件 | 内容 |
|---|---|
| `window.json` | 窗口位置、尺寸、最大化状态 |
| `ui.json` | 界面缩放比例（100% / 125% / 150% / 175%） |

删掉这些文件即恢复默认。

## 技术实现

- **C# WinForms**，单文件 exe
- 用系统自带 `csc.exe`（.NET Framework 4.0 编译器）编译，无需 MSBuild / SDK
- 布局用 `TableLayoutPanel` / `FlowLayoutPanel` / `SplitContainer`，没有绝对定位
- `AutoScaleMode.Dpi` + 手动缩放系数，4K 屏可调
- 所有外部命令异步执行，输出实时刷到日志区，支持中途停止（`taskkill /T`）

代码全部在 `src/Program.cs` 一个文件里（约 2600 行），方便阅读和改。

## 已知限制

- **仅 Windows**（依赖 .NET Framework 和 Win32 API）
- 除 Pi 生态外的功能需要对应的 CLI 存在，缺失时只提示不崩溃
- 技能搜索依赖 skills.sh 的公开接口，偶发限流
- 没有自动更新机制（重新下载 exe 覆盖即可）

## 相关项目

- [Pi coding agent](https://github.com/earendil-works/pi) — 本工具服务的对象
- [Pi Web](https://github.com/agegr/pi-web) — Web UI
- [skills.sh](https://skills.sh) — Agent 技能生态

## License

Copyright (C) 2026 AI 运维工具箱 contributors

当前 `main` 分支采用 Apache License 2.0，完整条款见 [LICENSE](LICENSE)。

`v1.2.0` 源码归档采用 MIT License，完整条款见 [该版本的 LICENSE](https://github.com/andersonhobbes88-boop/ai-ops-toolbox/blob/v1.2.0/LICENSE)。
