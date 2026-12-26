# 一键编译：用 Windows 自带的 .NET Framework 4.x 编译器（csc），不需要装 Visual Studio 或 .NET SDK
# 用法：右键「使用 PowerShell 运行」，或在终端里执行  .\build.ps1

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw '没找到 csc.exe，需要系统自带 .NET Framework 4.x'
}

$outDir = Join-Path $root 'dist'
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

$sources = @(
    'Program.cs', 'Hid.cs', 'Settings.cs', 'Scanner.cs',
    'Ui.cs', 'SideColorForm.cs', 'SettingsForm.cs', 'TrayContext.cs'
) | ForEach-Object { Join-Path $root "src\$_" }

$exe = Join-Path $outDir 'Neon75-Extreme-Auto-Profile.exe'

& $csc /nologo /target:winexe /codepage:65001 `
    "/win32icon:$(Join-Path $root 'src\app.ico')" `
    "/out:$exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    $sources

if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

Copy-Item (Join-Path $root 'settings.ini.example') $outDir -Force
Copy-Item (Join-Path $root 'README.md') $outDir -Force

$size = [math]::Round((Get-Item $exe).Length / 1KB, 1)
Write-Host "编译完成：dist\Neon75-Extreme-Auto-Profile.exe（$size KB）" -ForegroundColor Green
