# 通过 MCP 控制并肩桌面

[使用指南](guide.md) · [安全边界](../SECURITY.md) · [源码与测试](../CONTRIBUTING.md)

并肩桌面提供本地 stdio 服务。客户端启动 `DeskTandem.exe`，依次传入 `mcp` 和 `--desktop`。任务可以是执行一条命令、运行测试或操作任意已授权的桌面软件。服务不要求预先登记项目。

## 接入客户端

使用设置页时，勾选智能体会调用对应客户端的命令行注册服务，取消勾选会移除对应的并肩桌面配置。修改前留意提示中的用户或项目范围，尤其是团队共享的 `.mcp.json`。修改后重启客户端。

ChatGPT 客户端、MyCodex 等基于 Codex 的程序和 Codex 命令行共用 `%USERPROFILE%\.codex\config.toml`，在“Codex”一项注册一次即可，设置了 `CODEX_HOME` 时使用该目录。找不到 `codex` 命令时，并肩桌面直接修改这个文件，只增删自己的配置，修改前在原位置留下 `.bak` 备份。遇到无法安全修改的写法会停下并说明，文件保持原样。WSL 和 SSH 环境里的 Codex 使用各自的配置，不在此范围。

找不到其他客户端命令时，请检查 `claude` 或 `agy` 是否可用，再按 Alt+T 重新检测。安装路径改变、注册项重复或已停用时，使用“修复”并核对确认框。合并多个注册范围时会保留一个用户级配置。

如果客户端支持 `mcpServers`，可从设置页复制包含本机实际路径的配置。手动接入时把下面的示例路径改成实际路径，将 `desktandem` 项合入已有配置，保留其他服务。

```json
{
  "mcpServers": {
    "desktandem": {
      "command": "C:\\Tools\\DeskTandem\\artifacts\\DeskTandem\\DeskTandem.exe",
      "args": ["mcp", "--desktop"]
    }
  }
}
```

如需禁止弹出登录框，在 `args` 末尾加 `"--no-prompt"`。保存的密码和 Windows 自动登录都不可用时，任务会返回 `login_required`。这个参数只控制登录提示，智能体发起协助仍会显示查看器。

## 从命令到结果

下面的 JSON 展示 `tools/call` 的 `params`，按顺序逐次发送。实际调用时，为每项新任务生成新的非零 UUID，并用首次返回的 `task_id` 替换后面的占位符。该值可以控制任务，请只在客户端内部使用。

### 1. 检查并申请桌面

调用 `desktop_status`，参数为 `{}`。`available` 表示可以立即使用，`busy` 表示有任务在用，此时申请会自动排队，`queued` 是已在排队的任务数。其他状态先处理问题。它检查当前能否接收任务，不能代替 Windows 环境自检。

以下 UUID 仅作格式示例。`title` 会显示在本机任务历史中，请用不含隐私的单行文字，最长 64 个字符。

```json
{
  "name": "desktop_open",
  "arguments": {
    "request_id": "a12ac781-2c99-4224-b39b-73e6f85072da",
    "title": "首次验证"
  }
}
```

### 2. 等待桌面就绪

收到 `task_id` 后查询进度。`queued` 表示正在排队，`position` 为 1 就是下一个，轮到时会自动启动。遇到 `starting` 或 `waiting_for_login` 时继续等待。只有 `ready` 允许操作桌面。任何阶段遇到 `done: true` 都停止操作，检查 `status`、`reason` 和 `cleanup`。

```json
{
  "name": "desktop_get_task",
  "arguments": { "task_id": "<task_id>", "wait_ms": 5000 }
}
```

### 3. 在子会话执行命令

`args` 数组中每个元素是一个独立参数。`path` 只写文件名时从系统目录和 PATH 查找，不使用 `cwd` 中的同名程序。运行项目里的程序请写绝对路径。工具不会自动启动 shell，这里显式调用 Windows 命令解释器来执行 `echo`。

```json
{
  "name": "desktop_exec",
  "arguments": {
    "task_id": "<task_id>",
    "path": "cmd.exe",
    "args": ["/d", "/c", "echo DeskTandem-OK"],
    "waitMs": 5000
  }
}
```

### 4. 读完输出并检查退出码

保存 `stdout` 和 `stderr`。若 `finished` 为假或 `hasMoreOutput` 为真，用返回的 `jobId` 和最新的 `cursor` 继续读，直到进程结束且输出读完。第一次就读完可跳过下面这次调用。核对 `exitCode` 和输出内容，留意 `outputTruncated`。

```json
{
  "name": "desktop_job",
  "arguments": {
    "task_id": "<task_id>",
    "action": "read",
    "jobId": "<jobId>",
    "after": "<cursor>",
    "waitMs": 5000
  }
}
```

### 5. 释放任务并确认清理状态

保存需要的结果和文件，确保所有命令已经结束，再释放任务。重复第 2 步查询进度，直到 `done` 为真。`cleanup` 为 `complete` 表示清理完成，`released` 表示已交还保留的桌面，`unknown` 表示还需[人工核对](guide.md#处理自启动和异常退出)。

```json
{
  "name": "desktop_release",
  "arguments": { "task_id": "<task_id>" }
}
```

要测试自己的项目，把第 3 步改成测试程序及其参数。例如在已授权的 .NET 仓库中，使用 `"path": "dotnet.exe"`、`"args": ["test", "-c", "Release"]`，并把 `cwd` 设为该项目的本机绝对目录。输出按 UTF-8 解码。需要保留完整日志时，让测试程序写入约定的文件，完成后告诉用户文件位置。

## 工具一览

按客户端返回的 `tools/list` 查看当前版本的完整参数。除了 `desktop_status` 和 `desktop_open`，其余工具均需传入 `task_id`。

| 用途 | 工具 |
| --- | --- |
| 查询、申请、跟踪、释放 | `desktop_status`、`desktop_open`、`desktop_get_task`、`desktop_release` |
| 任务取消和人工协助 | `desktop_cancel_task`、`desktop_request_help` |
| 启动程序、执行命令、读取或取消命令 | `desktop_run`、`desktop_exec`、`desktop_job` |
| 查看进程、列出窗口、管理单个窗口 | `desktop_processes`、`desktop_windows`、`desktop_window` |
| 读取控件、等待控件、执行控件动作 | `desktop_observe`、`desktop_wait`、`desktop_element` |
| 键盘输入 | `desktop_key`、`desktop_type` |
| 截图和鼠标操作 | `desktop_screenshot`、`desktop_click`、`desktop_move`、`desktop_drag`、`desktop_scroll` |

## 窗口和人工协助

1. 用 `desktop_run` 启动本机绝对路径指定的 `.exe`。再用 `desktop_windows` 核对进程、窗口和 `windowId`。单实例程序可能把请求转到主桌面。找不到目标就停下核实。
2. 优先用 `desktop_observe` 读取控件，或用 `desktop_wait` 等待匹配并检查 `matched`。`desktop_element` 使用最近一次观察得到的 `snapshotId` 和控件的 `elementId`，只执行控件支持的动作。操作后重新观察。
3. 键鼠操作前用 `desktop_window` 单独请求 `action: "focus"`，确认 `foreground: true`。截图可能含隐私，仅在获准后使用。坐标按子会话原始屏幕像素计算。
4. 需要用户操作时调用 `desktop_request_help`。`reason` 用一句话说明要做的事，最长 200 个字符。查看器会补充接管快捷键。`waiting_for_user` 期间只查询进度或取消任务。恢复 `ready` 后核对 `help`，它可以是 `done`、`timeout` 或 `unavailable`。即使用户已完成，也要重新观察界面。

## 超时、取消和重试

- **排队**　整台电脑同一时刻只有一个桌面。桌面被占用时，`desktop_open` 照常返回 `task_id`，状态为 `queued`，按申请先后依次使用。排队期间请每隔一两分钟查询一次，连续 10 分钟没有查询会以 `idle_timeout` 结束，客户端退出也会离开队列。不再需要时用 `desktop_cancel_task` 退出。最多 16 项任务排队，超出时 `desktop_open` 返回 `busy`。前一项任务清理未确认时，排队的任务会以 `cleanup_required` 为原因结束。自己占用桌面时再次申请，要等自己先释放。
- **设置覆盖**　省略桌面参数即使用用户设置。`width` 和 `height` 必须成对传入，宽度为偶数。`scale` 取受支持的百分比，`audio` 控制声音。`clipboard` 只接受 `false`，智能体不能主动开启共享。参数变化可能注销空闲桌面，修改前请确认其中的工作已保存。
- **等待时间**　`desktop_get_task` 用 `wait_ms`，最多 5 秒。`desktop_exec` 和 `desktop_job` 用 `waitMs`，一次最多等 10 秒。`executionTimeoutMs` 控制命令本身的运行时限，最大 30 分钟。没有运行中的命令、也没有待处理的协助时，连续 10 分钟没有桌面操作会超时。桌面就绪后，查询任务进度不会续期。协助最长等待 15 分钟。
- **只取消一条命令**　用 `desktop_job` 的 `action: "cancel"` 和 `jobId`。忘记编号时可只传 `task_id` 和 `action: "list"`。如释放时收到 `jobs_running`，先处理仍在运行的命令。要终止整项任务，用 `desktop_cancel_task` 后继续查到 `done`。
- **断线或超时**　持有 `task_id` 时，可在同一 Windows 主会话重连查询。已归档的任务状态可查询 24 小时，手动清除历史会提前失效。归档不保存命令输出，请在释放前读完。`busy` 表示排队已满，`duplicate_request` 表示该请求编号已用过，`startup_items_unavailable` 表示用户需要[处理自启动项](guide.md#处理自启动和异常退出)。若没有收到编号，或出现 `operation_uncertain`、`launch_unconfirmed`，先核对任务列表、窗口或命令状态。不要用新编号重复提交结果未知的操作。
- **意外结束**　收到 `stopped_by_user` 时尊重用户的停止操作。遇到 `cleanup_required` 时暂停提交，请用户按[恢复步骤](guide.md#处理自启动和异常退出)核实桌面和自启动项。
