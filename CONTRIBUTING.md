# 开发和验证

先按[首页](README.md#从源码开始)在一个可写的独立目录构建。已注册给客户端的程序可能还在运行，建议把开发副本和日常使用的副本分开。两份程序仍会访问同一 Windows 用户的数据，真实桌面验证请使用测试账户和样例文件。

## 技术选型

并肩桌面使用 [Windows 子会话](https://learn.microsoft.com/zh-cn/windows/win32/termserv/child-sessions)获得独立的窗口和输入焦点。这样智能体能直接使用本机的开发工具和源码，也意味着两边可能同时写同一个文件。需要并行构建时，请使用单独的工作目录和输出目录。

MCP 服务使用标准输入输出与客户端通信。它把任务交给单独的工作进程，客户端可用任务编号查询进度。查看器负责交互和登录，MCP 不收集登录密码。

程序使用 C#、.NET 10 和 Windows Forms。源码目录和项目文件使用 `AgentDesk` 前缀。构建后的程序、客户端配置和用户数据目录使用 `DeskTandem`。

| 要改的行为 | 从这里开始 |
| --- | --- |
| 命令行、启动与子会话核对 | [Program](src/AgentDesk/Program.cs)、[Guard](src/AgentDesk/Guard.cs) |
| 对外工具名、参数与校验 | [DesktopMcp](src/AgentDesk/DesktopMcp.cs)、[DesktopActions](src/AgentDesk/DesktopActions.cs) |
| 任务登记、断线、取消和结果 | [McpTasks](src/AgentDesk/McpTasks.cs)、[McpWorker](src/AgentDesk/McpWorker.cs) |
| 桌面操作、前台窗口和复用 | [DesktopSession](src/AgentDesk/DesktopSession.cs)、[DesktopWindows](src/AgentDesk/DesktopWindows.cs)、[ResidentDesktop](src/AgentDesk/ResidentDesktop.cs) |
| 任务列表、设置和客户端注册 | [TaskForm](src/AgentDesk.Settings/TaskForm.cs)、[SettingsForm](src/AgentDesk.Settings/SettingsForm.cs)、[AgentClients](src/AgentDesk/AgentClients.cs) |
| 登录和人工协助 | [LoginWindow](src/AgentDesk.Viewer/LoginWindow.cs)、[SeatWindow 扩展](src/AgentDesk.Viewer/SeatWindow.AgentDesk.cs)、[ViewerSummary](src/AgentDesk.Viewer/ViewerSummary.cs) |
| 自启动项备份、筛选与还原 | [StartupItems](src/AgentDesk/StartupItems.cs)、[StartupFilter](src/AgentDesk/StartupFilter.cs) |

`src/AgentDesk.Viewer` 中的文件编入指定版本的 Anode 源码。[查看器构建脚本](tools/Build-Viewer.ps1)在临时目录应用改动。修改查看器后要运行完整构建，单独构建设置项目不会更新查看器。升级上游时，同步检查[便携版](tools/Prepare-Anode.ps1)、源码版本、校验值、程序里的版本检查和[第三方声明](THIRD-PARTY-NOTICES.md)。

## 自动检查

在项目根目录运行以下命令。测试入口是[可执行项目](tests/SettingsChecks/Program.cs)，通过时会输出各组的 `passed.`，退出码为 `0`。

```powershell
dotnet run -c Release --project .\tests\SettingsChecks\SettingsChecks.csproj
```

检查覆盖任务状态、桌面复用、主窗口、智能体配置、登录控件、自启动恢复和设置保存。测试使用独立的样本与临时目录，无需输入真实密码。环境自检另用 `.\artifacts\DeskTandem\DeskTandem.exe check`。验证 MCP 参数时，核对服务返回的 `tools/list` 与[示例](docs/mcp.md#从命令到结果)。

## 需要真人参与的验证

- **桌面隔离效果**　在主桌面持续编辑一份样本文档，让智能体在子会话操作另一个窗口。核对前台、输入去向和文件内容。遇到单实例程序时，单独检查是否转到主桌面。
- **读屏与接管**　检查登录框初始焦点、列表序号、复选框状态和状态栏。请求一次协助，分别听首次进入和 Shift+Tab 返回后的正文，再验证释放、再次接管与完成。记录 Windows 版本、读屏软件和实际听到的内容。
- **恢复**　分别覆盖一次性桌面和保留桌面。取消单条命令后查看窗口，停止整个任务后核对清理状态、自启动项和下一个任务能否正常开始。保留桌面测试结束后注销测试桌面。

提交修复时说明复现步骤、修改范围和实际跑过的检查。对涉及登录、任务编号或截图的问题，请按[安全报告指引](SECURITY.md#报告问题)处理。

## 后续计划

优先验证在全新 Windows 环境中的安装和首次接入，以及长时间使用读屏、单实例程序和调试器时主桌面是否受干扰。交付方面，再验证安装、升级失败恢复和卸载，重点检查进行中的任务、已有设置和其他 MCP 服务是否保持正常。这些项目尚待验证。
