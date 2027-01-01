# 一键编译并打包到 dist\
# 用法：右键「使用 PowerShell 运行」，或在终端里执行  .\build.ps1
#
# 需要 .NET SDK（8.0 或更高）。注意：这是**编译**时的要求，
# 编出来的 exe 只依赖 Windows 自带的 .NET Framework 4.8，别人下载不需要装任何东西。
# 之所以不再用 csc 直接编译：封面取色要用 WinRT 投影（读当前播放的歌曲和专辑封面），
# 这部分靠 NuGet 包提供，手写 csc 的 /r: 引用太容易因版本变化而崩。

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'src\Neon75-Extreme-Tool.csproj'
$outDir = Join-Path $root 'dist'

# 找带 SDK 的 dotnet。
# 注意不能用「PATH 里的 dotnet」当默认答案：机器上很可能只装了运行时，
# 那个 dotnet.exe 能跑 --list-runtimes，但 publish 会直接失败。
function Test-HasSdk($exe) {
    try {
        $sdks = & $exe --list-sdks 2>$null
        return ($null -ne $sdks -and @($sdks).Count -gt 0)
    } catch { return $false }
}

$candidates = @(
    "$env:LOCALAPPDATA\Microsoft\dotnet-sdk\dotnet.exe",
    (Get-Command dotnet -ErrorAction SilentlyContinue).Source,
    "$env:ProgramFiles\dotnet\dotnet.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$dotnet = $null
foreach ($c in $candidates) {
    if (Test-HasSdk $c) { $dotnet = $c; break }
}
if (-not $dotnet) {
    throw '没找到带 SDK 的 dotnet（只有运行时装不了这个项目）。装一个 .NET SDK 8.0+ 再运行本脚本：https://dotnet.microsoft.com/download'
}

Write-Host "使用 $dotnet"

& $dotnet publish $proj -c Release -o $outDir
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

# 发布产物里不需要调试符号
Remove-Item (Join-Path $outDir '*.pdb') -ErrorAction SilentlyContinue

Copy-Item (Join-Path $root 'settings.ini.example') $outDir -Force
Copy-Item (Join-Path $root 'README.md') $outDir -Force

$exe = Join-Path $outDir 'Neon75-Extreme-Tool.exe'
$size = [math]::Round((Get-Item $exe).Length / 1KB, 1)
Write-Host "编译完成：dist\Neon75-Extreme-Tool.exe（$size KB）" -ForegroundColor Green
