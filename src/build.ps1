# ==============================================================================
# LAN Fast Share - 原生 EXE 一键构建脚本 (仅开发者编译使用)
# 基于 Windows 出厂自带 .NET Framework 4.x csc.exe，零第三方依赖
# ==============================================================================

$ErrorActionPreference = 'Stop'

$SrcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RootDir = Split-Path -Parent $SrcDir
$CscExe = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$FxDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

if (-not (Test-Path $CscExe)) {
    throw "未找到 .NET Framework 4.x 编译器: $CscExe"
}

$TempDir = Join-Path $env:TEMP ("lan-fast-share-build-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

try {
    Write-Host "[1/4] 正在编译图标生成工具..." -ForegroundColor Cyan
    $IconGenExe = Join-Path $TempDir "IconGenerator.exe"
    & $CscExe /nologo /optimize+ /target:exe /out:$IconGenExe `
        /r:"$FxDir\System.Drawing.dll" `
        (Join-Path $SrcDir "IconGenerator.cs")
    if ($LASTEXITCODE -ne 0) { throw "IconGenerator 编译失败" }

    Write-Host "[2/4] 正在生成专属多尺寸高清图标 (16/32/48/256 px)..." -ForegroundColor Cyan
    $AppIco = Join-Path $TempDir "app.ico"
    $PackerIco = Join-Path $TempDir "packer.ico"
    & $IconGenExe $AppIco "app"
    & $IconGenExe $PackerIco "packer"

    Write-Host "[3/4] 正在编译主程序: 启动局域网快传.exe ..." -ForegroundColor Cyan
    $MainExe = Join-Path $RootDir "启动局域网快传.exe"
    & $CscExe /nologo /optimize+ /codepage:65001 /target:winexe /platform:anycpu `
        /win32icon:$AppIco `
        /out:$MainExe `
        /r:"$FxDir\System.dll" `
        /r:"$FxDir\System.Core.dll" `
        /r:"$FxDir\System.Drawing.dll" `
        /r:"$FxDir\System.Windows.Forms.dll" `
        /r:"$FxDir\System.Web.Extensions.dll" `
        (Join-Path $SrcDir "Program.cs") `
        (Join-Path $SrcDir "MainForm.cs") `
        (Join-Path $SrcDir "ConflictDialog.cs") `
        (Join-Path $SrcDir "NetworkScanner.cs") `
        (Join-Path $SrcDir "QrCodeGenerator.cs") `
        (Join-Path $SrcDir "LanNativeServer.cs") `
        (Join-Path $SrcDir "DownloadProgressServer.cs") `
        (Join-Path $SrcDir "ProcessSupervisor.cs") `
        (Join-Path $SrcDir "InstanceCoordinator.cs") `
        (Join-Path $SrcDir "FirewallHelper.cs")
    if ($LASTEXITCODE -ne 0) { throw "启动局域网快传.exe 编译失败" }

    Write-Host "[4/4] 正在编译独立打包工具: 打包便携发行版.exe ..." -ForegroundColor Cyan
    $PackerExe = Join-Path $RootDir "打包便携发行版.exe"
    & $CscExe /nologo /optimize+ /codepage:65001 /target:winexe /platform:anycpu `
        /win32icon:$PackerIco `
        /out:$PackerExe `
        /r:"$FxDir\System.dll" `
        /r:"$FxDir\System.Core.dll" `
        /r:"$FxDir\System.Drawing.dll" `
        /r:"$FxDir\System.Windows.Forms.dll" `
        /r:"$FxDir\System.IO.Compression.dll" `
        /r:"$FxDir\System.IO.Compression.FileSystem.dll" `
        (Join-Path $SrcDir "PackerProgram.cs")
    if ($LASTEXITCODE -ne 0) { throw "打包便携发行版.exe 编译失败" }

    $mainSize = [math]::Round((Get-Item $MainExe).Length / 1KB, 1)
    $packerSize = [math]::Round((Get-Item $PackerExe).Length / 1KB, 1)
    Write-Host "`n[OK] 构建完成！" -ForegroundColor Green
    Write-Host "  - 启动局域网快传.exe  ($mainSize KB)" -ForegroundColor White
    Write-Host "  - 打包便携发行版.exe  ($packerSize KB)" -ForegroundColor White
} finally {
    if (Test-Path $TempDir) {
        Remove-Item $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
