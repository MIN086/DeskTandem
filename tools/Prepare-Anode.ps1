# Portable only. Never run the upstream installer, setup or client registration.
$ErrorActionPreference = 'Stop'
$version = 'v0.11.5'
$zipHash = '67a7e9ced06d1b316f5fa53df324bec293b3fb7642fab1ef848416ccedf896a4'
$exeHash = '257414249fb8a82a550978e0732d7565ccdf9febacc01c3b1d15d2798bab5994'
$out = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$zip = Join-Path $out 'anode-windows-x64.zip'
$bin = Join-Path $out 'anode'
$exe = Join-Path $bin 'anode.exe'

New-Item -Type Directory -Path $bin -Force | Out-Null
if (-not (Test-Path -LiteralPath $zip)) {
    $url = "https://github.com/skulitom/Anode/releases/download/$version/anode-windows-x64.zip"
    $temp = "$zip.$([Guid]::NewGuid()).part"
    try {
        curl.exe --disable --proto '=https' --proto-redir '=https' --fail --location --silent --show-error --retry 2 --max-time 240 --output $temp $url
        if ($LASTEXITCODE -ne 0) { throw 'Anode download failed.' }
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $zipHash) { throw 'Anode package checksum mismatch.' }
        [IO.File]::Move($temp, $zip)
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
if ((Get-FileHash -LiteralPath $zip).Hash -ne $zipHash) { throw "Unexpected package at $zip" }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($name in 'LICENSE','anode.exe') {
        $file = Join-Path $bin $name
        if (-not (Test-Path -LiteralPath $file)) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($name), $file)
        }
    }
} finally {
    $archive.Dispose()
}
if ((Get-FileHash -LiteralPath $exe).Hash -ne $exeHash) { throw "Unexpected executable at $exe" }
Write-Output "Anode $version verified at $exe"
