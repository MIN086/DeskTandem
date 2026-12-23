# Build the viewer from Anode v0.11.5. Its command line keeps the upstream doctor and setup. Never patch an installed app.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts'
$commit = '9580cf53371b78c3950ae34f53c18784ed495877'
$expected = 'A5148C1A30DF4347CA7D0A80B5B645928A7A5FF04E2E866F051AEB56DA5995E0'
$zip = Join-Path $out 'anode-src-9580cf5.zip'
$workName = 'viewer-' + [Guid]::NewGuid().ToString('N')
$work = Join-Path $out $workName
$bin = Join-Path $out 'DeskTandem.Viewer'
New-Item -ItemType Directory -Force -Path $out | Out-Null
if ((Get-Item -LiteralPath $out -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected artifacts link.' }
if (!(Test-Path -LiteralPath $zip)) {
    $temp = "$zip.$([Guid]::NewGuid()).part"
    try {
        curl.exe --disable --proto '=https' --proto-redir '=https' --fail --location --silent --show-error --retry 2 --max-time 240 --output $temp "https://codeload.github.com/skulitom/Anode/zip/$commit"
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $temp).Hash -ne $expected) { throw 'Anode source download or verification failed.' }
        [IO.File]::Move($temp, $zip)
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
if ((Get-FileHash -LiteralPath $zip).Hash -ne $expected) { throw 'Unexpected Anode source archive.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Build-Viewer {
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($entry in $archive.Entries) {
            if (!$entry.Name -or !$entry.FullName.StartsWith("Anode-$commit/")) { continue }
            $name = $entry.FullName.Substring("Anode-$commit/".Length)
            if ($name -notmatch '^(src/Anode/|skills/anode-desktop/|assets/anode\.ico$|scripts/connect-agents\.ps1$|LICENSE$)') { continue }
            $path = [IO.Path]::GetFullPath((Join-Path $work $name))
            if (!$path.StartsWith("$work\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected Anode source path.' }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)
        }
    } finally { $archive.Dispose() }

    # Fail on upstream drift instead of silently losing the input or minimize policy.
    $project = Join-Path $work 'src\Anode'
    function Set-ViewerSource([string]$file, [string]$before, [string]$after) {
        $path = Join-Path $project "Daemon\$file.cs"
        $text = [IO.File]::ReadAllText($path)
        if ($text.IndexOf($before) -lt 0 -or $text.IndexOf($before) -ne $text.LastIndexOf($before)) { throw "Unexpected $file.cs" }
        [IO.File]::WriteAllText($path, $text.Replace($before, $after), [Text.UTF8Encoding]::new($false))
    }
    # Accept --state-dir alongside --channel so MCP and CLI errors share the viewer's log.
    Set-ViewerSource '..\Cli\AgentCommands' 'or "--lease" or "--channel")' 'or "--lease" or "--channel" or "--state-dir")'
    Set-ViewerSource '..\Cli\AgentCommands' 'else channel = args[index++];' 'else if (option == "--state-dir") Env.SetStateDirectory(args[index++]); else channel = args[index++];'
    Set-ViewerSource SeatWindow 'sealed class SeatWindow : Form' 'sealed partial class SeatWindow : Form'
    Set-ViewerSource SeatWindow 'ViewOnly = options.StartViewOnly;' 'ConfigureAgentDesk(); ViewOnly = options.StartViewOnly;'
    Set-ViewerSource SeatWindow '_tray.Text = TrayText(null);' '_tray.Text = ManagedViewer ? ProductNames.Name : TrayText(null);'
    Set-ViewerSource SeatWindow '_tray.Text = tooltip.Length' 'if (!ManagedViewer) _tray.Text = tooltip.Length'
    Set-ViewerSource SeatWindow '_viewOnly = value;' 'if (!value && !CanTakeControl()) return; _viewOnly = value;'
    Set-ViewerSource SeatWindow '_state = text;' '_state = text; UpdateAgentDesk();'
    Set-ViewerSource SeatWindow 'if (m.Msg == 0x0112' 'if (!ManagedViewer && m.Msg == 0x0112'
    Set-ViewerSource SeatWindow 'if (m.Msg == Native.WM_HOTKEY' 'if (ReleaseShortcut(m)) return; if (m.Msg == Native.WM_HOTKEY'
    Set-ViewerSource SeatWindow 'KeyDown += OnKeyDown;' 'if (!ManagedViewer) KeyDown += OnKeyDown;'
    Set-ViewerSource SeatWindow 'if (!_reallyClosing && e.CloseReason == CloseReason.UserClosing)' 'if (MinimizeOnClose(e)) return; if (!_reallyClosing && e.CloseReason == CloseReason.UserClosing)'
    Set-ViewerSource AnodeDaemon '["viewerVisible"] = _window?.Visible ?? false,' '["viewerVisible"] = _window?.Visible ?? false, ["agentDeskWindow"] = _window?.WindowStatus,'
    Set-ViewerSource AnodeDaemon '["viewOnly"] = _window?.ViewOnly ?? true,' '["viewOnly"] = _window?.ViewOnly ?? true, ["agentDeskAssist"] = _window?.AssistStatus,'
    Set-ViewerSource RdpViewer 'sealed class RdpViewer : AxHost' 'sealed partial class RdpViewer : AxHost'
    Set-ViewerSource RdpViewer 'Dispatch.TrySet(advanced, "EnableAutoReconnect", true);' 'if (HasLogin) Dispatch.Set(advanced, "EnableAutoReconnect", false); else Dispatch.TrySet(advanced, "EnableAutoReconnect", true);'
    Set-ViewerSource RdpViewer 'Dispatch.TrySet(secured, "KeyboardHookMode", options.CaptureWindowsKeys ? 1 : 2);' 'ConfigureKeyboard(secured, advanced, options.CaptureWindowsKeys);'
    Set-ViewerSource RdpViewer 'public void OnFocusReleased(int direction) { }' 'public void OnFocusReleased(int direction) => _owner.FocusReleased?.Invoke();'
    Set-ViewerSource RdpViewer 'Dispatch.Call(control, "Connect");' 'PrepareLogin(control); Dispatch.Call(control, "Connect");'
    Set-ViewerSource RdpViewer 'base.OnHandleDestroyed(e);' 'DiscardLogin(); base.OnHandleDestroyed(e);'
    Set-ViewerSource RdpViewer 'public void OnLogonError(int errorCode) => _owner.LogonError?.Invoke(errorCode);' 'public void OnLogonError(int errorCode) { _owner.LoginFailed(errorCode, false); _owner.LogonError?.Invoke(errorCode); }'
    Set-ViewerSource RdpViewer "_owner.LoginCompleted = false;`n            _owner.Disconnected?.Invoke(discReason);" '_owner.LoginFailed(discReason, true); _owner.LoginCompleted = false; _owner.DiscardLogin(); _owner.Disconnected?.Invoke(discReason);'
    Set-ViewerSource RdpViewer 'ConfigureCredentialPrompt((IMsRdpCredentialPrompt)control, options.PromptForCredentials);' 'ConfigureCredentialPrompt((IMsRdpCredentialPrompt)control, !HasLogin && options.PromptForCredentials);'
    Set-ViewerSource AnodeDaemon '_hostReady = true;' '_window?.Viewer.ConfirmLogin(id.Value); _hostReady = true;'
    Set-ViewerSource AnodeDaemon '["loginComplete"] = _window?.Viewer.LoginCompleted ?? false,' '["loginComplete"] = _window?.Viewer.LoginCompleted ?? false, ["agentDeskLogin"] = _window?.Viewer.LoginState,'
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk\ProductNames.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk\SavedLogin.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\SavedLogin.Windows.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\LoginWindow.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\RdpViewer.AgentDesk.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\AssistKeys.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\ViewerSummary.cs') -Destination (Join-Path $project 'Daemon')
    Copy-Item -LiteralPath (Join-Path $root 'src\AgentDesk.Viewer\SeatWindow.AgentDesk.cs') -Destination (Join-Path $project 'Daemon')
    $publish = Join-Path $work 'publish'
    dotnet publish (Join-Path $project 'Anode.csproj') -c Release --self-contained true -o $publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'DeskTandem viewer build failed.' }
    Copy-Item -LiteralPath (Join-Path $work 'LICENSE') -Destination $publish
    New-Item -ItemType Directory -Force -Path $bin | Out-Null
    if ((Get-Item -LiteralPath $bin -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected viewer link.' }
    Get-ChildItem -LiteralPath $publish | Copy-Item -Destination $bin -Recurse -Force
}

# SDK-style projects compile every .cs beneath the project. Never reuse an old extraction.
New-Item -ItemType Directory -Path $work | Out-Null
try { Build-Viewer }
finally {
    $dir = Get-Item -LiteralPath $work -Force
    if ($dir.Parent.FullName -ne $out -or $dir.Name -ne $workName -or $dir.FullName -ne $work -or
        ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $work -Recurse -Force -Attributes ReparsePoint)) { throw 'Unexpected viewer source path.' }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
