# 并肩桌面 DeskTandem

让智能体在本机的另一个 Windows 桌面里运行命令、操作软件和测试界面。你可以继续用主桌面写代码，在需要时打开查看器，接手某一步，再交还给智能体。

例如，你可以让 Codex 在子会话里运行一个项目的测试，读回失败用例和退出码。也可以让 Claude Code 打开刚编译的程序，按键盘顺序检查对话框。任务由智能体通过本地 MCP 工具组合完成。

**两个桌面使用同一个 Windows 账户。** 子会话有自己的窗口和输入焦点，但可以访问你的文件、网络和用户配置。改写同一个工作目录会影响主桌面。只接入可信的智能体，运行不可信的软件请使用独立的隔离环境。[了解共享范围和风险](SECURITY.md)

## 使用安装包

需要 x64 版 Windows 10 或 11 专业版、企业版或教育版。家庭版缺少所需的远程桌面主机支持，详见 [Anode 的系统要求](https://github.com/skulitom/Anode/tree/9580cf53371b78c3950ae34f53c18784ed495877)。

1. 在 [Releases](https://github.com/MIN086/DeskTandem/releases) 下载 `DeskTandem-版本号-win-x64-setup.exe` 和 `SHA256SUMS.txt`。如果还没有发布版本，可以[从源码构建](#从源码开始)。Actions 中标有 `unsigned` 的文件仅供测试。
2. [核对签名与校验值](docs/release.md#验证下载)，运行安装程序。安装到当前 Windows 账户，自带 .NET 运行库。安装程序不会启用远程桌面或自动接入智能体。
3. 按[首次配置](docs/guide.md#首次配置)检查环境，从开始菜单打开“并肩桌面”，然后[连接智能体](#连接智能体)。

## 从源码开始

开发者还需安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，准备 Windows PowerShell、`curl.exe` 和能访问 GitHub、NuGet 的网络。

在 PowerShell 中进入准备用来存放项目的目录，用 Git 获取源码。

```powershell
git clone https://github.com/MIN086/DeskTandem.git
Set-Location -LiteralPath .\DeskTandem
```

如果已经下载并解压源码，可跳过上一步。进入含有 `tools` 文件夹的项目根目录，运行构建脚本。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Build.ps1
```

[构建脚本](tools/Build.ps1)会下载并校验指定版本的 Anode，编译查看器和并肩桌面。请将 `artifacts` 下的 `DeskTandem` 和 `DeskTandem.Viewer` 两个文件夹保留在一起。选好长期使用的路径后再接入智能体，客户端会记录程序的完整路径。

### 检查 Windows 环境

```powershell
.\artifacts\DeskTandem\DeskTandem.exe check
```

看到“会话保护自检通过”即可继续。检查不会登录或关闭已有桌面。如果已有子会话在使用，等它结束后再检查。如果提示环境未就绪，先看[首次配置与故障处理](docs/guide.md#首次配置)。构建和检查都不会自动开启远程桌面。

## 连接智能体

安装版从开始菜单打开。自行构建时，在项目根目录运行以下命令。

```powershell
.\artifacts\DeskTandem\DeskTandem.exe
```

1. 在任务列表按 **Alt+P** 打开设置。进入设置时无需登录。
2. 在“智能体”页勾选 Codex、Claude Code 或 Antigravity。使用 ChatGPT 客户端或 MyCodex 时勾选 Codex，不需要另装命令行。查看该项的检测结果，注册成功后重启对应客户端。再按“安装 Skill”，让智能体知道什么时候该用并肩桌面，见 [Skill 说明](docs/guide.md#安装-skill)。其他支持本地 stdio 的客户端可用“复制配置”，见 [MCP 接入说明](docs/mcp.md)。
3. 在智能体的对话里试试下面的任务。通常由 Windows 自动登录。如果弹出“并肩桌面登录”窗口，请输入当前 Windows 账户的密码，PIN 不能用。请勿将密码发给智能体。

> 请用并肩桌面新建任务，名称为“首次验证”。在子会话里运行 `cmd.exe /d /c echo DeskTandem-OK`，把输出和退出码告诉我。最后释放任务并确认清理状态。桌面不可用时请停下，不要改在主桌面运行。

预期输出是 `DeskTandem-OK`，退出码为 `0`。默认设置下，任务结束后子会话会注销。主窗口的“已结束”表示桌面任务已结束，测试是否通过要看命令输出和退出码。

## 日常使用

- **想旁观任务**　选中正在运行的任务，按 **Alt+V**。默认仅查看。
- **收到协助请求**　在查看器按 **Ctrl+Alt+G** 接管。按 **Ctrl+Alt+F10** 只释放键鼠，按 **Ctrl+Alt+F11** 完成协助并让智能体继续。
- **需要停止任务**　在主窗口按 **Alt+S**。一次性桌面中的未保存内容可能丢失。

[用户指南与键盘操作](docs/guide.md) · [MCP 工具与调用示例](docs/mcp.md) · [开发和验证](CONTRIBUTING.md) · [打包与发布](docs/release.md) · [安全与问题报告](SECURITY.md)

## 许可证

并肩桌面采用 [MIT 许可证](LICENSE)。项目使用 [Anode](https://github.com/skulitom/Anode) 的子会话能力和 [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)，各组件的来源与许可见[第三方声明](THIRD-PARTY-NOTICES.md)。
