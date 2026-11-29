[CmdletBinding()]
param([string]$OutputRoot, [switch]$SkipPublish)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repositoryRoot 'MicuPaint.Wpf\MicuPaint.csproj'
if (-not $OutputRoot) { $OutputRoot = Join-Path $repositoryRoot 'dist' }
$OutputRoot = [System.IO.Path]::GetFullPath($OutputRoot)

[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = [string]$project.Project.PropertyGroup.Version
$packageName = "MicuPaint-$version-win-x64-portable"
$packageDir = Join-Path $OutputRoot $packageName
if ((Test-Path -LiteralPath $packageDir) -and -not $SkipPublish) {
    $packageName += '-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
    $packageDir = Join-Path $OutputRoot $packageName
}
New-Item -ItemType Directory -Path $packageDir -Force | Out-Null
$publishLog = Join-Path $OutputRoot "$packageName-build.log"

if (-not $SkipPublish) {
    & dotnet publish $projectPath -c Release -r win-x64 --self-contained true `
        -p:PublishProfile=PortableWinX64 -p:UseSharedCompilation=false -p:BuildInParallel=false `
        -o $packageDir -v:minimal 2>&1 | Tee-Object -FilePath $publishLog
    if ($LASTEXITCODE -ne 0) { throw "Release publish failed. See $publishLog" }
}
if (-not (Test-Path -LiteralPath (Join-Path $packageDir 'MicuPaint.exe'))) {
    throw 'Published executable was not created.'
}

$instructions = @"
抹茶画图 $version — Windows x64 便携版

运行方法
1. 将 ZIP 完整解压到任意文件夹。
2. 双击 MicuPaint.exe 启动，无需另行安装 .NET。
3. 首次使用时，在“设置”中填写自己的 API 地址、API Key 和模型。

本地数据
设置、历史记录和图片缓存在 %APPDATA%\MicuPaint。
便携包不包含开发电脑的 API Key、个人配置或历史图片。
升级时先关闭旧版本，再启动新版本，即可沿用原有本地数据。

版本说明
优化了启动、页签切换和下拉菜单响应。历史缩略图和 Base64 预览在后台解码。

系统架构：Windows x64。
第三方组件许可见 licenses 文件夹。
"@
Set-Content -LiteralPath (Join-Path $packageDir '使用说明.txt') -Value $instructions -Encoding utf8BOM

$licensesDir = Join-Path $packageDir 'licenses'
New-Item -ItemType Directory -Path $licensesDir -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'MicuPaint.Wpf\ThirdPartyNotices\WPF-UI.txt') -Destination $licensesDir

$assets = Get-Content -LiteralPath (Join-Path $repositoryRoot 'MicuPaint.Wpf\obj\project.assets.json') -Raw | ConvertFrom-Json
$packageRoots = @($assets.packageFolders.PSObject.Properties.Name)
$runtimeDownloads = @($assets.project.frameworks.PSObject.Properties | ForEach-Object { $_.Value.downloadDependencies })
foreach ($runtimeId in @('microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64')) {
    $dependency = @($runtimeDownloads | Where-Object { $_.name -eq $runtimeId })
    if ($dependency.Count -ne 1) { throw "Runtime package missing from restored assets: $runtimeId" }
    $runtimeVersion = [regex]::Match($dependency[0].version, '\d+\.\d+\.\d+').Value
    $runtimeFolder = $null
    foreach ($packageRoot in $packageRoots) {
        $candidate = Join-Path $packageRoot "$runtimeId\$runtimeVersion"
        if (Test-Path -LiteralPath $candidate) { $runtimeFolder = $candidate; break }
    }
    if (-not $runtimeFolder) { throw "Runtime package folder not found: $runtimeId" }
    $destination = Join-Path $licensesDir $runtimeId
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $notices = @(Get-ChildItem -LiteralPath $runtimeFolder -File | Where-Object { $_.Name -in @('LICENSE', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') })
    if (-not ($notices | Where-Object { $_.Name -match '^LICENSE(\.TXT)?$' })) {
        throw "Required runtime license not found: $runtimeFolder"
    }
    foreach ($notice in $notices) {
        Copy-Item -LiteralPath $notice.FullName -Destination $destination
    }
}

$archivePath = Join-Path $OutputRoot "$packageName.zip"
Compress-Archive -LiteralPath $packageDir -DestinationPath $archivePath -CompressionLevel Optimal
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    if (-not ($archive.Entries | Where-Object { $_.FullName -eq "$packageName/MicuPaint.exe" })) {
        throw 'The archive does not contain the executable.'
    }
    $forbidden = @($archive.Entries | Where-Object { $_.FullName -match '(?i)(settings\.json|history\.json|\.pdb|\.cs|\.xaml|\.html)$|(^|/)cache/' })
    if ($forbidden.Count -gt 0) { throw 'The archive contains unexpected development or user data files.' }
}
finally { $archive.Dispose() }

$hash = Get-FileHash -LiteralPath $archivePath -Algorithm SHA256
Set-Content -LiteralPath "$archivePath.sha256" -Value "$($hash.Hash.ToLowerInvariant())  $(Split-Path -Leaf $archivePath)" -Encoding ascii
Get-Item -LiteralPath $archivePath | Select-Object FullName, Length, LastWriteTime
Write-Output "SHA256: $($hash.Hash.ToLowerInvariant())"
