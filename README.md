# WorkLog Lite

![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-2563EB)
![C#](https://img.shields.io/badge/C%23-5-512BD4)
![MIT](https://img.shields.io/badge/License-MIT-2E8555)
![版本 v4.0.2](https://img.shields.io/badge/Version-v4.0.2-475569)
![ZIP 71.9 KiB](https://img.shields.io/badge/ZIP-71.9%20KiB-0369A1)

**一款极简 Windows 工作记录工具，4.0.2 ZIP 约 72 KiB。** 轻量、离线、免安装，无需管理员权限。

快速记录待办事项、拆分子任务、追踪完成进度，每周自动整理工作总结。所有工作数据均保存在本地，无需联网或注册账号。

项目由个人发起。ChatGPT 协助产品设计和需求分析，Codex 完成代码开发和技术测试。

**项目状态**　计划开发已完成，4.0.2 已通过用户实机验收，确认为首个公开发布版本。项目进入日常使用及维护期。

## 主要功能

- **快速录入**。一个输入框记录分类、工作内容和截止日期，识别「下周一」等自然语言日期。支持子任务、实际完成日期及撤销。
- **迷你窗口**。主窗口和迷你窗口共享数据，支持按需置顶。
- **自动周报**。按实际完成日期归集工作，周五自动生成，错过时在下次运行补齐已到期周期。历史周报可查看、编辑、复制及导出 TXT，已保存的正文受保护。
- **本地数据与备份**。使用 SQLite 存储，支持每日和手动备份、保护性恢复，以及 ZIP/JSON 数据导入导出。
- 支持系统托盘。关闭到托盘、全局快捷键及当前用户开机启动可选，默认关闭。

## 界面预览

以下为 4.0 在 Windows 125% 显示缩放下的实际截图，使用虚构的通用办公数据。

| 主窗口 | 迷你窗口 |
| --- | --- |
| [<img src="screenshots/01-main.png" width="600" alt="主窗口中的五组待办事项">](screenshots/01-main.png) | [<img src="screenshots/03-mini.png" width="264" alt="已置顶的迷你窗口">](screenshots/03-mini.png) |

**子任务进度与实际完成日期**

[![展开项目实施方案的四个子任务，两项已完成并显示日期](screenshots/02-subtasks.png)](screenshots/02-subtasks.png)

**周报正文与历史周期**

[![周报正文和已展开的历史周期选择器](screenshots/04-weekly-report.png)](screenshots/04-weekly-report.png)

## 获取与启动

4.0.2 已完成最终验收。正式发布后，可从 Releases 下载 `WorkLogLite-4.0.2.zip`。 [v4.0.2 发布说明](RELEASE_v4.0.2.md)

完整解压到可写且会长期保留的目录，双击 `WorkLogLite.exe`。保留同目录的 `WorkLogLite.exe.config`。首次启动生成空白数据库。

4.0.2 的目标环境为 Windows 10 1809 或更新版本、Windows 11，具备 .NET Framework 4.7.2 或更高版本及 Windows 自带的 `winsqlite3.dll`。

4.0.1 在 Windows 10 1809、.NET Framework 4.7.2 和旧版系统 SQLite 的办公电脑上通过 16 项完整实机验收，包括 SQLite 备份恢复及 ZIP 数据导入导出。4.0.2 在同一台电脑上通过 5 项增量验收，覆盖独立解压启动、通用提示、任务录入及日期识别、读取 4.0.1 测试数据副本和重启后数据保留。 [兼容性与验证](RELEASE_v4.0.2.md#兼容性与验证)

## 快速录入

```text
日常工作 / 整理例会纪要 / 下周一
资料整理 / 核对清单 / 12.31
整理项目笔记
```

核对预览后回车。日期支持今天、明天、下周一、月底，以及 `12.31`、`12-31`、`12月31日`、`12月31号`、`2026.12.31`、`2026-12-31`。省略年份时取当天或之后最近的有效日期，指定年份时可录入过去日期。周报页也可快速录入，当前正文会保留。

## 备份、升级与恢复

数据库位于程序目录的 `data/worklog.sqlite3`，快照位于 `backups/`。每日自动备份默认保留最近 7 份，可改为 15 或 30 份。手动及保护性备份不参与每日清理。跨电脑迁移使用设置中的「导出全部数据」和「导入历史数据」，合并是默认导入方式。

升级前关闭程序，保留旧程序、原始 `data` 和 `backups`，并另行导出迁移包。在独立目录用数据副本验证新版。降级应使用升级前的旧库副本，先保留升级后新增或修改的记录。详见 [使用说明](release/使用说明.txt) 和 [升级与数据恢复](release/升级与数据恢复说明.txt)。

## 从源码编译

在 Windows 上从仓库根目录运行：

```powershell
.\build.ps1 -OutputDirectory dist\local
```

脚本使用 Windows 的 .NET Framework C# 编译器。默认读取系统安装的 4.7.2 目标引用程序集，也可解开 Microsoft 官方 NuGet 包，通过 `-ReferenceAssemblyDirectory` 指向其中的 `build/.NETFramework/v4.7.2`。本地已有引用程序集时可离线编译。如需生成含说明的 ZIP，可加 `-PackagePath dist\WorkLogLite-local.zip`。 [Microsoft 4.7.2 引用程序集](https://www.nuget.org/packages/Microsoft.NETFramework.ReferenceAssemblies.net472/1.0.3)

界面采用 C# 5、WinForms 和 PerMonitorV2。业务数据使用系统 `winsqlite3.dll`，当前 SQLite Schema 为 2。数据交换使用 UTF-8 JSON、ZIP 和 SHA-256，当前格式为 v2，可读取 v1。系统 DLL、.NET Framework 和系统字体随 Windows 环境提供。

## 开发历程与协作

[公开开发历程](DEVELOPMENT_JOURNEY.md)

| 阶段 | 成果 |
| --- | --- |
| 第一阶段 | 极简原型、快速录入、迷你窗口、实际完成日期及高 DPI 调整。 |
| 第二阶段 | SQLite 持久化、版本化数据交换、一致性备份及恢复。 |
| 第三阶段 | 历史周报、周五自动生成、桌面辅助及固定顶部布局。 |
| 第四阶段 | 跨版本与数据安全验证、三档组件测量、4.0 交付准备。 |

需求取舍和实际体验由项目发起人验收，阶段进度和技术验证按断点记录。

## 已知限制

4.0 已在一台 Windows、.NET Framework 4.8.1、125% 缩放环境实启，并检查双窗同步及周报页录入。三档压力测试测量的是 SQLite 和 ZIP/JSON 组件，最大档为 60,000 条主子任务和 520 份周报。大库的完整 WinForms 操作耗时与内存尚未实测。

仅安装 .NET Framework 4.8 的环境、其他未覆盖的 Windows 构建与缩放组合，以及其他设备上的桌面辅助功能和策略差异仍待验证。

## 开源协议

项目采用 MIT 许可，版权声明为 `Copyright (c) 2026 dev-rookie-G`。Windows 提供的 .NET Framework、SQLite 系统 DLL 和系统字体适用各自条款。 [完整 MIT 许可](LICENSE)
