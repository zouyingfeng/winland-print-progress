<#
.SYNOPSIS
    把构建好的打印进度插件打成 .lwp 包（zip），输出到 .\dist\print-progress.lwp。

.DESCRIPTION
    等价于 WinLand 仓库里的 tools/pack-plugin.ps1，独立放在插件目录里方便直接使用。
    包内不包含 WinIsland.Core.dll 与 Windows App SDK / WinUI 运行时文件（由宿主提供）。

.EXAMPLE
    pwsh -File .\pack.ps1
    pwsh -File .\pack.ps1 -Configuration Debug
#>
param(
    [string]$Configuration = "Release",
    [string]$OutputDir = (Join-Path $PSScriptRoot "dist")
)

$ErrorActionPreference = "Stop"

$projectDir = (Resolve-Path $PSScriptRoot).Path
$manifestPath = Join-Path $projectDir "plugin.json"
if (-not (Test-Path $manifestPath)) { throw "缺少 plugin.json：$manifestPath" }

$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $manifest.id -or -not $manifest.entry_dll) { throw "plugin.json 必须包含 id 与 entry_dll" }

# 找到包含入口 DLL 的构建输出目录（bin\<Configuration>\<TFM>\win-<arch>）
$configDir = Join-Path $projectDir "bin\$Configuration"
if (-not (Test-Path $configDir)) { throw "未找到构建输出，请先执行 dotnet build -c $Configuration：$configDir" }

$buildDir = Get-ChildItem $configDir -Directory -Recurse |
    Where-Object { $_.Name -like "win-*" -and (Test-Path (Join-Path $_.FullName $manifest.entry_dll)) } |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if (-not $buildDir) { throw "在 $configDir 下没找到包含 $($manifest.entry_dll) 的输出目录，请先 dotnet build -c $Configuration" }
$buildDir = $buildDir.FullName

$staging = Join-Path $projectDir "obj\pack-staging"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Path $staging -Force | Out-Null

# 宿主提供的运行时 / 用不到的工具链，不进插件包
$skipNames = @(
    "WinIsland.Core.dll",
    "Microsoft.WinUI.dll",
    "Microsoft.Windows.SDK.NET.dll",
    "WinRT.Runtime.dll",
    "WebView2Loader.dll",
    "Microsoft.ML.OnnxRuntime.dll",
    "System.Numerics.Tensors.dll",
    "Microsoft.Security.Authentication.OAuth.Projection.dll"
)
$skipPatterns = @(
    "Microsoft.Windows.*.dll",
    "Microsoft.Web.WebView2*.dll",
    "Microsoft.Graphics.*.dll",
    "Microsoft.InteractiveExperiences.*.dll",
    "Microsoft.*.Projection.dll",
    "Microsoft.WindowsAppRuntime*"
)

Get-ChildItem $buildDir -Recurse -File |
    Where-Object { $_.Extension -ne ".pdb" } |
    Where-Object { $skipNames -notcontains $_.Name } |
    Where-Object {
        $skip = $false
        foreach ($p in $skipPatterns) { if ($_.Name -like $p) { $skip = $true } }
        -not $skip
    } |
    ForEach-Object {
        $relative = $_.FullName.Substring($buildDir.Length).TrimStart('\')
        $target = Join-Path $staging $relative
        $parent = Split-Path $target -Parent
        if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Copy-Item $_.FullName $target -Force
    }

Copy-Item $manifestPath (Join-Path $staging "plugin.json") -Force
# 校验包内确实带了入口程序集
if (-not (Test-Path (Join-Path $staging $manifest.entry_dll))) { throw "打包后的目录里没有入口程序集 $($manifest.entry_dll)" }

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$packagePath = Join-Path $OutputDir "$($manifest.id).lwp"
if (Test-Path $packagePath) { Remove-Item $packagePath -Force }

[System.IO.Compression.ZipFile]::CreateFromDirectory($staging, $packagePath)
Remove-Item $staging -Recurse -Force

$size = [math]::Round((Get-Item $packagePath).Length / 1KB, 1)
Write-Output "已生成插件包：$packagePath（$size KB，来自 $buildDir）"
