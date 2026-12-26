# Run only on a test account without an installed copy. Never purge personal data.
[CmdletBinding()]
param([switch]$Signed)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath "$root\src\Directory.Build.props" -Raw)).Project.PropertyGroup.VersionPrefix
$kind = if ($Signed) { 'signed' } else { 'unsigned' }
$suffix = if (!$Signed) { '-unsigned' }
$package = "$root\artifacts\packages\$version\$kind"
$name = "DeskTandem-$version-win-x64-setup$suffix.exe"
$setup = Join-Path $package $name
$hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
if ((Get-Content -LiteralPath "$package\SHA256SUMS.txt") -ne "$hash  $name") { throw 'Bad checksum.' }
$registration = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MIN086.DeskTandem_is1'
$preferences = 'HKCU:\Software\DeskTandem'
if ((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $preferences)) {
    throw 'An installation or saved installer preferences exist. Use a clean test account.'
}
$install = Join-Path "$root\artifacts" ("test install " + [Guid]::NewGuid().ToString('N'))
$command = "$install\DeskTandem\DeskTandem.exe"
$uninstall = "$install\unins000.exe"
$marker = "$install\keep.txt"
$silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
$options = "$silent /NOICONS /DIR=`"$install`""

function Invoke-SetupTest([string]$File, [string]$Options, [switch]$ExpectFailure) {
    $proc = Start-Process -FilePath $File -ArgumentList $Options -WindowStyle Hidden -PassThru -Wait
    if (($proc.ExitCode -eq 0) -eq [bool]$ExpectFailure) { throw "Unexpected exit code $($proc.ExitCode) for $File" }
}

# Another program briefly holds the command open while the uninstaller deletes files.
function Invoke-BusyUninstall {
    $viewer = "$install\DeskTandem.Viewer\anode.exe"
    $held = if (Test-Path -LiteralPath $command) { [IO.File]::OpenRead($command) }
    try {
        $proc = Start-Process -FilePath $uninstall -ArgumentList $silent -WindowStyle Hidden -PassThru
        $null = $proc.Handle
        for ($i = 0; $i -lt 600 -and !$proc.HasExited -and (Test-Path -LiteralPath $viewer); $i++) { Start-Sleep -Milliseconds 50 }
        Start-Sleep -Seconds 1
    } finally { if ($held) { $held.Dispose() } }
    $proc.WaitForExit()
    if ($proc.ExitCode) { throw "Unexpected exit code $($proc.ExitCode) for $uninstall" }
    # The uninstaller deletes itself shortly after it reports success.
    for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $uninstall); $i++) { Start-Sleep -Milliseconds 250 }
}

function Test-Removed {
    $left = @(Get-ChildItem -LiteralPath $install -Recurse -Force -File | Where-Object FullName -ne $marker | ForEach-Object FullName)
    if ($left) { throw "Uninstall left files: $($left -join ', ')" }
    if (Test-Path -LiteralPath $registration) { throw 'Uninstall left its registration.' }
    if ((Get-Content -LiteralPath $marker) -ne 'keep') { throw 'Uninstall did not preserve an unrelated file.' }
}

function Test-Preferences {
    $saved = Get-ItemProperty -LiteralPath $preferences
    if ($saved.InstallDir -ne $install -or $saved.DesktopIcon -ne 0) { throw 'Incorrect installation preferences.' }
}

function Test-Signature([string]$Path) {
    $auth = Get-AuthenticodeSignature -LiteralPath $Path
    if ($Signed) {
        if ($auth.Status -ne 'Valid' -or !$auth.TimeStamperCertificate -or
            $auth.SignerCertificate.Thumbprint -ne $signer) { throw "Invalid signer or timestamp: $Path" }
    } elseif ($auth.Status -ne 'NotSigned') { throw "Unexpected signature: $Path" }
}

function Start-TestServer([string]$File, [string]$Arguments) {
    $info = New-Object Diagnostics.ProcessStartInfo $File, $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    return [Diagnostics.Process]::Start($info)
}

function Test-ChannelLog {
    $channel = 'ad-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $state = Join-Path "$root\artifacts" "test logs $channel"
    $log = Join-Path $state 'anode.log'
    if (Test-Path -LiteralPath $state) { throw 'Unexpected log directory.' }
    $server = Start-TestServer "$install\DeskTandem.Viewer\anode.exe" "--channel $channel --state-dir `"$state`" mcp"
    try {
        $server.StandardInput.Close()
        if (!$server.WaitForExit(15000) -or $server.ExitCode -ne 0 -or
            !(Select-String -LiteralPath $log -SimpleMatch -Quiet -Pattern 'MCP server starting') -or
            (Test-Path -LiteralPath "$env:LOCALAPPDATA\Anode-$channel")) { throw 'Unexpected MCP log location.' }
        Write-Output 'MCP wrote its log only to the designated directory.'
    } finally {
        $server.Dispose()
        if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
        if (Test-Path -LiteralPath $state) { [IO.Directory]::Delete($state) }
    }
}

function Test-ActiveServer {
    $server = Start-TestServer $command 'mcp --desktop --no-prompt'
    try {
        $server.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"installer-test","version":"1"}}}')
        $reply = $server.StandardOutput.ReadLineAsync()
        if (!$reply.Wait(20000) -or ($reply.Result | ConvertFrom-Json).result.serverInfo.version -ne $version) {
            throw 'MCP handshake failed.'
        }
        Invoke-SetupTest $setup $options -ExpectFailure
        Invoke-SetupTest $uninstall $silent -ExpectFailure
        if ($server.HasExited -or !(Test-Path -LiteralPath $command)) { throw 'Server was interrupted.' }
        Write-Output 'Active MCP server blocked upgrade and uninstall.'
    } finally {
        $server.StandardInput.Close()
        if (!$server.WaitForExit(15000)) { throw 'MCP did not exit on EOF.' }
        $server.Dispose()
    }
}

if ($Signed) { $signer = (Get-AuthenticodeSignature -LiteralPath $setup).SignerCertificate.Thumbprint }
Test-Signature $setup
try {
    Invoke-SetupTest $setup $options
    $entry = Get-ItemProperty -LiteralPath $registration
    if ($entry.InstallLocation.TrimEnd('\') -ne $install -or $entry.DisplayVersion -ne $version) { throw 'Installation mismatch.' }
    Test-Preferences
    if (!(Test-Path -LiteralPath "$env:LOCALAPPDATA\DeskTandem" -PathType Container)) { throw 'Missing data directory.' }
    Set-Content -LiteralPath $marker -Value 'keep' -Encoding Ascii
    foreach ($exe in $command,"$install\DeskTandem\DeskTandem.Settings.exe","$install\DeskTandem.Viewer\anode.exe",$uninstall) {
        Test-Signature $exe
    }
    # Version 0.1.0 installed this second copy. The upgrade below must remove it.
    New-Item -ItemType Directory -Path "$install\anode" | Out-Null
    Set-Content -LiteralPath "$install\anode\anode.exe","$install\anode\LICENSE" -Value 'previous' -Encoding Ascii
    if ((& $command --version) -ne $version -or $LASTEXITCODE) { throw 'Incorrect CLI version.' }
    Test-ChannelLog
    Test-ActiveServer
    if (!$Signed) {
        # Mark the old UI binary, then lock a later file against replacement during the upgrade.
        $ui = "$install\DeskTandem\DeskTandem.Settings.exe"
        # A freshly installed executable may still be open for scanning.
        for ($attempt = 0; ; $attempt++) {
            try { [IO.File]::WriteAllText($ui, 'previous'); break }
            catch [IO.IOException] {
                if (($_.Exception.HResult -band 0xffff) -ne 32 -or $attempt -ge 20) { throw }
                Start-Sleep -Milliseconds 250
            }
        }
        $before = (Get-FileHash -LiteralPath $ui).Hash
        $locked = [IO.File]::OpenRead("$install\DeskTandem.Viewer\anode.exe")
        try { Invoke-SetupTest $setup $options -ExpectFailure }
        finally { $locked.Dispose() }
        if ((Get-FileHash -LiteralPath $ui).Hash -ne $before) { throw 'Failed upgrade did not restore the previous UI.' }
        Write-Output 'Failed upgrade restored the previous executable.'
    }
    Invoke-SetupTest $setup "$silent /NOICONS"
    if ((& $command --version) -ne $version -or $LASTEXITCODE) { throw 'Upgrade failed.' }
    if (Test-Path -LiteralPath "$install\anode") { throw 'Upgrade kept the unused upstream copy.' }
    Test-Preferences
    if (!$Signed -and (Get-FileHash -LiteralPath $ui).Hash -eq $before) { throw 'Reinstall did not repair the UI.' }
} finally {
    if (Test-Path -LiteralPath $uninstall) {
        Invoke-BusyUninstall
        Test-Preferences
        Remove-ItemProperty -LiteralPath $preferences -Name 'InstallDir','DesktopIcon'
        $key = Get-Item -LiteralPath $preferences
        if (!$key.ValueCount -and !$key.SubKeyCount) { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey('Software\DeskTandem') }
    }
}
Test-Removed
Remove-Item -LiteralPath $marker
[IO.Directory]::Delete($install)
Write-Output "Verified $name including installation, MCP, upgrade and removal."
