# 编译 PicoClickFix.exe (使用 Windows 自带的 .NET Framework 4 编译器, 无需安装其它工具)
#   .\build.ps1             编译 (若 PicoClickFix.ico 不存在会先生成)
#   .\build.ps1 -RegenIcon  重新生成图标后编译
param([switch]$RegenIcon)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$common = @('/nologo', '/optimize', '/target:winexe', '/codepage:65001', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll')

if ($RegenIcon -or -not (Test-Path 'PicoClickFix.ico')) {
    $tmp = Join-Path $env:TEMP 'PicoClickFix_iconmaker.exe'
    & $csc @common "/out:$tmp" PicoClickFix.cs
    if ($LASTEXITCODE -ne 0) { throw 'csc 编译失败' }
    $p = Start-Process $tmp -ArgumentList '--make-icon', (Join-Path $PSScriptRoot 'PicoClickFix.ico') -Wait -PassThru
    Remove-Item $tmp -ErrorAction SilentlyContinue
    if ($p.ExitCode -ne 0) { throw '生成图标失败' }
}

if (Get-Process PicoClickFix -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $PSScriptRoot 'PicoClickFix.exe') }) {
    throw 'PicoClickFix.exe 正在运行, 请先从托盘图标右键 "退出" 再编译'
}
& $csc @common '/win32icon:PicoClickFix.ico' '/out:PicoClickFix.exe' PicoClickFix.cs
if ($LASTEXITCODE -ne 0) { throw 'csc 编译失败' }
Write-Host '已生成 PicoClickFix.exe'
