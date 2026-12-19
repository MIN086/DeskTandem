# 打包与发布

普通用户从 [Releases](https://github.com/MIN086/DeskTandem/releases) 下载安装包。[升级和卸载](guide.md#升级和卸载)介绍哪些数据会保留。

## 验证下载

在下载目录中打开 PowerShell。将示例中的 `0.1.0` 换成所下载的版本号，将安装包和同一版本的 `SHA256SUMS.txt` 放在一起。

```powershell
$file = 'DeskTandem-0.1.0-win-x64-setup.exe'
$hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
if ((Get-Content -LiteralPath .\SHA256SUMS.txt) -ne "$hash  $file") { throw 'Checksum mismatch' }
$signature = Get-AuthenticodeSignature -LiteralPath $file
$signature.Status
$signature.SignerCertificate.Subject
$signature.TimeStamperCertificate.Subject
```

确认校验值一致，签名状态为 `Valid`，签名者与发布说明相符并且存在时间戳。任一检查失败时请先停止安装。校验值可以发现下载损坏，核实来源还要看签名和发布页面。

## 生成未签名测试包

[构建工作流](../.github/workflows/build.yml)在主分支推送、拉取请求、`v*` 标签和手动运行时触发。Windows 作业只需仓库读取权限，在临时环境安装校验过的 Inno Setup，运行项目检查、打包和安装测试。成功后在 Actions 保留 `DeskTandem-win-x64-unsigned` 产物 14 天。GitHub 不接触签名服务，也不会创建 Release。

本机需要 Windows x64、Windows PowerShell 5.1、.NET 10 SDK、Inno Setup 6.7.3 及[源码构建依赖](../README.md#从源码开始)。打包时自动下载并校验[同版本的简体中文语言文件](https://github.com/jrsoftware/issrc/blob/4adf37ed7f3fd2bd11c6836ba056e3de170fbabf/Files/Languages/Unofficial/ChineseSimplified.isl)。在项目根目录运行以下命令。若编译器安装在其他目录，给第一条命令追加 `-Compiler "路径\ISCC.exe"`。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Package.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Test-Package.ps1
```

- [版本文件](../src/Directory.Build.props)中的 `VersionPrefix` 统一管理程序、MCP、安装包和标签版本。生成 `artifacts\packages\版本号\unsigned` 下的 `*-setup-unsigned.exe` 和 `SHA256SUMS.txt`。
- [安装测试](../tools/Test-Package.ps1)需要没有安装版、已保存的安装偏好、活动桌面或 MCP 连接的测试账户。它在随机路径安装，核对 MCP 握手与日志位置、运行期间拒绝升级与卸载、升级沿用原路径、静默卸载保留偏好和无关文件，最后移除测试写入的安装偏好。未签名包还会模拟升级中断，检查旧程序恢复。测试不申请 Windows 子会话。
- 发布前另用测试账户手动验证开始菜单、键盘和读屏操作、首次登录和实际任务。自选目录并勾选桌面快捷方式，卸载时确认删除数据提示直接聚焦“否”，按 Esc 应取消卸载。保留数据后重装应预填上次选择，清除数据后重装应恢复默认值。跨版本升级请从上个正式版开始。

## 签名候选版

在受信任的本机核对清洁工作区和待发布的提交。只使用团队授权的签名工具。它应放在仓库外，接受一个文件路径，在原处签名并添加时间戳，失败返回非零退出码。下面路径仅为示例。签名过程会把程序交给该工具处理。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Package.ps1 -SignTool 'C:\Tools\Sign.ps1'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Test-Package.ps1 -Signed
```

[打包脚本](../tools/Package.ps1)从源码重建，签署命令行、主窗口和自行编译的查看器。[安装脚本](../tools/DeskTandem.iss)通过同一工具签署卸载程序和安装包。上游原版 `anode\anode.exe` 保持原始字节。签名验证通过后计算最终安装包的 SHA-256。安装测试会再次核对这五个文件的签名者和时间戳。

交付目录为 `artifacts\packages\版本号\signed`，仅交付 `DeskTandem-版本号-win-x64-setup.exe` 和 `SHA256SUMS.txt`。签名工具、授权材料和服务配置都留在本机。

## 创建草稿与对外发布

1. 核对发行版本、变更内容和测试结果。明确决定发布后，将对应 `v版本号` 标签推送到 GitHub，确认标签构建成功。标签推送本身不会对外发布安装包。
2. 若要沿用已验证的候选包，确认本地 HEAD、候选包的构建提交、版本和远端标签一致。重新运行 `Test-Package.ps1 -Signed`，核对签名者。进入 `signed` 目录，在已登录的 GitHub CLI 里运行下例，把版本号替换为实际版本。

   ```powershell
   gh release create v0.1.0 .\DeskTandem-0.1.0-win-x64-setup.exe .\SHA256SUMS.txt --repo MIN086/DeskTandem --draft --verify-tag --generate-notes --title "DeskTandem 0.1.0"
   ```

   若从已打标签的源码一次完成签名、安装验证和草稿上传，给 `Package.ps1 -SignTool …` 追加 `-Draft`。这会重新构建并签名。脚本会检查远端标签指向当前提交，缺少标签会停止。
3. 在 GitHub 手动核对草稿中的两个附件、签名者、升级注意事项和已知限制。确认无误后再发布。上传失败先检查已有草稿，避免重复签名或覆盖已发布的文件。
