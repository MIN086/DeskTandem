# Signing is opt-in. The external PowerShell script takes one file and signs it in place.
[CmdletBinding()]
param(
    [string]$Compiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    [string]$SignTool,
    [switch]$Draft
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts'
$version = ([xml](Get-Content -LiteralPath "$root\src\Directory.Build.props" -Raw)).Project.PropertyGroup.VersionPrefix
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }
if (!(Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw 'Install Inno Setup 6 or specify -Compiler.' }
$tag = "v$version"
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -cne $tag) { throw "Expected tag $tag" }
$repo = 'MIN086/DeskTandem'
$name = "DeskTandem-$version-win-x64-setup"
$kind = 'unsigned'
if ($Draft -and !$SignTool) { throw 'A draft requires -SignTool.' }
if ($SignTool) {
    if ($env:GITHUB_ACTIONS) { throw 'Sign only on a trusted local computer.' }
    $SignTool = (Get-Item -LiteralPath $SignTool).FullName
    if ($SignTool -notlike '*.ps1' -or $SignTool.Contains('$') -or
        $SignTool.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Use an external signing script.' }
    $changes = git -C $root status --porcelain
    if ($LASTEXITCODE -or $changes) { throw 'Sign only a clean checkout.' }
    $kind = 'signed'
    if ($Draft) {
        $head = git -C $root rev-parse HEAD
        if ($LASTEXITCODE) { throw 'Cannot read HEAD.' }
        $remote = gh api "repos/$repo/commits/refs/tags/$tag" --jq .sha
        if ($LASTEXITCODE -or $remote -cne $head) { throw "The existing remote tag $tag must point at HEAD." }
    }
} else {
    $name += '-unsigned'
}

function Get-VerifiedSigner([string]$Path) {
    $auth = Get-AuthenticodeSignature -LiteralPath $Path
    if ($auth.Status -ne 'Valid' -or !$auth.TimeStamperCertificate) { throw "Invalid or untimestamped signature: $Path" }
    $auth.SignerCertificate.Thumbprint
}

function Copy-RuntimeNotices([string]$Destination) {
    $assets = Get-Content -LiteralPath "$root\src\AgentDesk.Settings\obj\project.assets.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $deps = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies
    foreach ($framework in 'NETCore','WindowsDesktop') {
        $id = "Microsoft.$framework.App.Runtime.win-x64"
        $ver = ($deps | Where-Object name -eq $id).version.TrimStart('[').Split(',')[0]
        $source = $assets.packageFolders.PSObject.Properties.Name | ForEach-Object { Join-Path $_ "$id\$ver" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$source) { throw "Runtime license missing for $id $ver" }
        foreach ($file in Get-ChildItem -LiteralPath $source -File) {
            if ($file.Name -in 'LICENSE','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
                Copy-Item -LiteralPath $file.FullName -Destination "$Destination\$framework-$($file.Name)"
            }
        }
    }
    foreach ($file in 'NETCore-LICENSE.TXT','NETCore-THIRD-PARTY-NOTICES.TXT','WindowsDesktop-LICENSE') {
        if (!(Test-Path -LiteralPath "$Destination\$file")) { throw "Missing runtime notice: $file" }
    }
}

$workName = 'package-' + [Guid]::NewGuid().ToString('N')
$work = Join-Path $out $workName
$destination = Join-Path $out "packages\$version\$kind"
$licenses = Join-Path $work 'licenses'
Push-Location -LiteralPath $root
try {
    dotnet run -c Release --project tests\SettingsChecks\SettingsChecks.csproj
    if ($LASTEXITCODE) { throw 'SettingsChecks failed.' }
    & "$PSScriptRoot\Prepare-Anode.ps1"
    & "$PSScriptRoot\Build-Viewer.ps1"
    New-Item -ItemType Directory -Path $licenses | Out-Null
    # Inno Setup 6.7.3 ships this translation in the source tree only.
    $translation = "$work\ChineseSimplified.isl"
    $url = 'https://raw.githubusercontent.com/jrsoftware/issrc/4adf37ed7f3fd2bd11c6836ba056e3de170fbabf/Files/Languages/Unofficial/ChineseSimplified.isl'
    curl.exe --disable --proto '=https' --proto-redir '=https' --fail --location --silent --show-error --retry 2 --max-time 90 --output $translation $url
    if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $translation).Hash -ne '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278') {
        throw 'Inno Setup translation download or verification failed.'
    }
    foreach ($project in 'AgentDesk','AgentDesk.Settings') {
        dotnet publish "src\$project\$project.csproj" -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
            -p:DebugSymbols=false -o "$work\DeskTandem" --nologo
        if ($LASTEXITCODE) { throw "$project publish failed." }
    }
    foreach ($folder in 'anode','DeskTandem.Viewer') {
        New-Item -ItemType Directory -Path "$work\$folder" | Out-Null
        Copy-Item -LiteralPath "$out\$folder\anode.exe","$out\$folder\LICENSE" -Destination "$work\$folder"
    }
    Copy-Item -LiteralPath 'LICENSE','THIRD-PARTY-NOTICES.md','licenses\Apache-2.0.txt' -Destination $licenses
    Copy-RuntimeNotices $licenses

    $options = @('/Q', "/DProductVersion=$version", "/DPayload=$work", "/O$work", "/F$name")
    if ($SignTool) {
        $signer = $null
        foreach ($file in 'DeskTandem\DeskTandem.exe','DeskTandem\DeskTandem.Settings.exe','DeskTandem.Viewer\anode.exe') {
            $target = Join-Path $work $file
            & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $SignTool $target
            if ($LASTEXITCODE) { throw "Signing failed: $file" }
            $thumbprint = Get-VerifiedSigner $target
            if ($signer -and $signer -ne $thumbprint) { throw 'Unexpected change of signer.' }
            $signer = $thumbprint
        }
        $ps = Join-Path ([Environment]::GetFolderPath('Windows')) 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $options += '/DSignedBuild'
        $options += '/Slocal=$q' + $ps + '$q -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $q' + $SignTool + '$q $f'
    }
    & $Compiler @options "$PSScriptRoot\DeskTandem.iss"
    if ($LASTEXITCODE) { throw 'Installer compilation failed.' }
    $exe = "$work\$name.exe"
    if ($SignTool -and (Get-VerifiedSigner $exe) -ne $signer) { throw 'Unexpected setup signer.' }
    $digest = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$work\SHA256SUMS.txt" -Value "$digest  $name.exe" -Encoding Ascii
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -LiteralPath $exe,"$work\SHA256SUMS.txt" -Destination $destination -Force
    Write-Output "Built $destination\$name.exe"
    if ($Draft) {
        & "$PSScriptRoot\Test-Package.ps1" -Signed
        gh release create $tag $exe "$work\SHA256SUMS.txt" --repo $repo --draft --verify-tag --generate-notes --title "DeskTandem $version"
        if ($LASTEXITCODE) { throw 'Cannot create the draft. Check GitHub before retrying.' }
    }
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $work) {
        $dir = Get-Item -LiteralPath $work -Force
        if ($dir.Parent.FullName -ne $out -or $dir.Name -ne $workName -or $dir.FullName -ne $work -or
            ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-ChildItem -LiteralPath $work -Recurse -Force -Attributes ReparsePoint)) { throw 'Unexpected staging path.' }
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
