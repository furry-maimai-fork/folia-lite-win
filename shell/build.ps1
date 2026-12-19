$ErrorActionPreference = 'Stop'
# Repo root = parent of this script folder; works from any checkout path.
$root = Split-Path -Parent $PSScriptRoot
$csc = 'D:\VS2022\MSBuild\Current\Bin\Roslyn\csc.exe'
if (!(Test-Path -LiteralPath $csc)) {
    $cmd = Get-Command csc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $csc = $cmd.Source }
}
if (!(Test-Path -LiteralPath $csc)) { throw 'Roslyn csc.exe not found: install VS2022/.NET SDK or add csc.exe to PATH.' }
$pkgRoot = Join-Path $root 'shell\packages\webview2'
if (!(Test-Path -LiteralPath (Join-Path $pkgRoot 'lib\net462\Microsoft.Web.WebView2.Core.dll'))) {
    $pkgZip = Get-ChildItem -LiteralPath (Join-Path $root 'shell\packages') -Filter 'webview2-*.zip' -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
    if (!$pkgZip) { throw 'WebView2 SDK missing: run node fetch-webview2.mjs first.' }
    Write-Output ('extracting ' + $pkgZip.Name)
    Expand-Archive -LiteralPath $pkgZip.FullName -DestinationPath $pkgRoot -Force
}
$pkg = Join-Path $pkgRoot 'lib\net462'
$native = Join-Path $pkgRoot 'build\native\x64'
$distDir = Join-Path $root 'dist'
$out = Join-Path $distDir 'Folia-Lite'
$setupOut = Join-Path $distDir 'Folia-Lite-Setup'

New-Item -ItemType Directory -Force $distDir | Out-Null
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
if (Test-Path $setupOut) { Remove-Item $setupOut -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
New-Item -ItemType Directory -Force $setupOut | Out-Null
# Remove legacy split-package files from earlier builds.
Get-ChildItem -LiteralPath $distDir -Filter 'Folia-Lite-Win-Setup-v*.exe*' -ErrorAction SilentlyContinue | Remove-Item -Force
$legacyZip = Join-Path $distDir 'Folia-Lite-Setup.zip'
if (Test-Path -LiteralPath $legacyZip) { Remove-Item -LiteralPath $legacyZip -Force }

$sources = Get-ChildItem -Path (Join-Path $root 'shell\native') -Filter '*.cs' | ForEach-Object { $_.FullName }
$sources += (Join-Path $root 'shell\Program.cs')

$refs = @(
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    '/r:System.Web.Extensions.dll', '/r:System.Net.Http.dll', '/r:System.IO.Compression.dll',
    '/r:System.IO.Compression.FileSystem.dll', '/r:System.Security.dll', '/r:System.Xml.dll',
    '/r:System.Net.WebSockets.dll',
    ('/r:' + (Join-Path $pkg 'Microsoft.Web.WebView2.Core.dll')),
    ('/r:' + (Join-Path $pkg 'Microsoft.Web.WebView2.WinForms.dll'))
)

$cscArgs = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:latest', '/optimize+', '/codepage:65001',
    ('/win32icon:' + (Join-Path $root 'shell\app.ico')),
    ('/out:' + (Join-Path $out 'Folia-Lite.exe'))) + $refs + $sources
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw ('shell csc failed: ' + $LASTEXITCODE) }

Copy-Item (Join-Path $pkg 'Microsoft.Web.WebView2.Core.dll') $out -Force
Copy-Item (Join-Path $pkg 'Microsoft.Web.WebView2.WinForms.dll') $out -Force
Copy-Item (Join-Path $native 'WebView2Loader.dll') $out -Force
Copy-Item (Join-Path $root 'shell\app.ico') $out -Force
Copy-Item (Join-Path $root 'shell\shim.js') $out -Force
if (Test-Path (Join-Path $out 'webdist')) { Remove-Item (Join-Path $out 'webdist') -Recurse -Force }
Copy-Item (Join-Path $root 'webdist') $out -Recurse -Force
if (Test-Path (Join-Path $out 'playerCap')) { Remove-Item (Join-Path $out 'playerCap') -Recurse -Force }
Copy-Item (Join-Path $root 'third_party\PlayerCap') (Join-Path $out 'playerCap') -Recurse -Force
if (Test-Path (Join-Path $out 'server')) { Remove-Item (Join-Path $out 'server') -Recurse -Force }
if (Test-Path (Join-Path $out 'ps')) { Remove-Item (Join-Path $out 'ps') -Recurse -Force }
Copy-Item (Join-Path $root 'server\ps') (Join-Path $out 'ps') -Recurse -Force
if (Test-Path (Join-Path $out 'runtime')) { Remove-Item (Join-Path $out 'runtime') -Recurse -Force }

$appSize = [math]::Round(((Get-ChildItem -Recurse -File $out | Measure-Object Length -Sum).Sum / 1MB), 1)
'built: native app ' + $appSize + ' MB'

# Single-file installer: zip the payload, then embed it as a resource in Setup.exe.
$payloadZip = Join-Path $setupOut 'payload.zip'
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $payloadZip -CompressionLevel Optimal

$versionMatch = [regex]::Match((Get-Content -LiteralPath (Join-Path $root 'shell\Setup.cs') -Raw -Encoding UTF8), 'Version\s*=\s*"([0-9]+(?:\.[0-9]+)+)"')
$version = if ($versionMatch.Success) { $versionMatch.Groups[1].Value } else { '0.0.0' }
$installerPath = Join-Path $distDir ('Folia-Lite-Win-Setup-v' + $version + '.exe')

$setupArgs = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:latest', '/optimize+', '/codepage:65001',
    ('/win32icon:' + (Join-Path $root 'shell\app.ico')),
    ('/out:' + $installerPath),
    ('/resource:' + $payloadZip + ',FoliaLite.Payload.zip'),
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    '/r:System.IO.Compression.dll',
    (Join-Path $root 'shell\Setup.cs'))
& $csc @setupArgs
if ($LASTEXITCODE -ne 0) { throw ('setup csc failed: ' + $LASTEXITCODE) }

$installerSize = [math]::Round((Get-Item -LiteralPath $installerPath).Length / 1MB, 1)
Write-Output ('installer=' + $installerPath)
'packaged: single-file installer ' + $installerSize + ' MB'
$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLower()
$name = [IO.Path]::GetFileName($installerPath)
Set-Content -LiteralPath ($installerPath + '.sha256') -Value ($hash + '  ' + $name) -Encoding ASCII
if (Test-Path $setupOut) { Remove-Item $setupOut -Recurse -Force }
