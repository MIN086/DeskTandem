# 第三方软件声明

[项目许可证](LICENSE)适用于并肩桌面自身的代码。以下组件在构建或运行时使用，各自保留原作者的许可和署名。

## Anode

[Anode](https://github.com/skulitom/Anode) 提供 Windows 子会话、窗口操作和命令执行能力。并肩桌面使用两份独立的构建产物。

- [便携版准备脚本](tools/Prepare-Anode.ps1)下载 [v0.11.5](https://github.com/skulitom/Anode/releases/tag/v0.11.5)，校验压缩包和可执行文件，提取原版命令行程序及其许可。
- [查看器构建脚本](tools/Build-Viewer.ps1)下载并校验[固定版本的源码](https://github.com/skulitom/Anode/tree/9580cf53371b78c3950ae34f53c18784ed495877)，在临时目录修改窗口、登录、键盘接管和协助状态处理，并让内部命令和 MCP 使用指定的日志目录。编译后的查看器保留上游许可。

两份产物的 Anode 许可原文如下。

```text
MIT License

Copyright (c) 2026 skulitom

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## .NET 和 NuGet 依赖

[主项目](src/AgentDesk/AgentDesk.csproj)使用 [ModelContextProtocol.Core 2.4.0](https://www.nuget.org/packages/ModelContextProtocol.Core/2.4.0)，由 Model Context Protocol a Series of LF Projects, LLC 提供，采用 [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0)。

下表列出本次源码构建解析出的其他主要依赖，许可信息来自对应版本的 NuGet 包。更新依赖后请重新核对。

| 用途 | 组件 | 许可 |
| --- | --- | --- |
| MCP 库依赖 | Microsoft.Extensions.AI.Abstractions 10.11.0、Microsoft.Extensions.DependencyInjection.Abstractions 10.0.14、Microsoft.Extensions.Logging.Abstractions 10.0.14 | MIT，Microsoft Corporation |
| 查看器音频 | [NAudio.Wasapi](https://www.nuget.org/packages/NAudio.Wasapi/3.3.0) 与 NAudio.Core 3.3.0 | MIT，Mark Heath |
| 查看器上游依赖 | [Nefarius.ViGEm.Client 1.21.256](https://www.nuget.org/packages/Nefarius.ViGEm.Client/1.21.256) | MIT，Nefarius Software Solutions e.U. |
| 系统组件 | System.ServiceProcess.ServiceController 10.0.14、System.Numerics.Tensors 9.0.0 | MIT，Microsoft Corporation |
| 运行环境 | [.NET 10](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) 与 [Windows Desktop](https://github.com/dotnet/winforms/blob/main/LICENSE.TXT) | MIT，另含第三方声明 |

## 安装包中的许可文件

安装包自带 Windows x64 运行库。安装根目录下的 `licenses` 文件夹包含本声明、项目 MIT 许可、[Apache License 2.0 全文](licenses/Apache-2.0.txt)以及构建所用的 .NET 和 Windows Desktop 运行库许可与第三方声明。`anode` 和 `DeskTandem.Viewer` 分别保留上游的 `LICENSE`。上表中的 MIT 组件沿用各自的版权声明与 MIT 许可条款。
