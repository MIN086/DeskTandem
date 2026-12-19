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
if (Test-Path -LiteralPath $registration) { throw 'An installation already exists. Use a clean test account.' }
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

function Test-Signature([string]$Path) {
    $auth = Get-AuthenticodeSignature -LiteralPath $Path
    if ($Signed) {
        if ($auth.Status -ne 'Valid' -or !$auth.TimeStamperCertificate -or
            $auth.SignerCertificate.Thumbprint -ne $signer) { throw "Invalid signer or timestamp: $Path" }
    } elseif ($auth.Status -ne 'NotSigned') { throw "Unexpected signature: $Path" }
}

function Test-ActiveServer {
    $info = New-Object Diagnostics.ProcessStartInfo $command, 'mcp --desktop --no-prompt'
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $server = [Diagnostics.Process]::Start($info)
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
    Set-Content -LiteralPath $marker -Value 'keep' -Encoding Ascii
    foreach ($exe in $command,"$install\DeskTandem\DeskTandem.Settings.exe","$install\DeskTandem.Viewer\anode.exe",$uninstall) {
        Test-Signature $exe
    }
    if ((Get-FileHash -LiteralPath "$install\anode\anode.exe").Hash -ne (Get-FileHash -LiteralPath "$root\artifacts\anode\anode.exe").Hash) {
        throw 'Upstream CLI changed.'
    }
    if ((& $command --version) -ne $version -or $LASTEXITCODE) { throw 'Incorrect CLI version.' }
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
    Invoke-SetupTest $setup $options
    if ((& $command --version) -ne $version -or $LASTEXITCODE) { throw 'Upgrade failed.' }
    if (!$Signed -and (Get-FileHash -LiteralPath $ui).Hash -eq $before) { throw 'Reinstall did not repair the UI.' }
} finally {
    if (Test-Path -LiteralPath $uninstall) { Invoke-SetupTest $uninstall $silent }
}
if ((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $command) -or
    (Get-Content -LiteralPath $marker) -ne 'keep') { throw 'Uninstall did not preserve the correct files.' }
Remove-Item -LiteralPath $marker
[IO.Directory]::Delete($install)
Write-Output "Verified $name including installation, MCP, upgrade and removal."
