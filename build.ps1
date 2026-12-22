$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here 'source'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "找不到 .NET Framework 4.x 的 csc.exe：$csc" }

Push-Location $src
try {
    if (-not (Test-Path 'app.ico')) { throw '缺少 source\app.ico；可用 Pillow 运行 source\make_icon.py 重新生成。' }
    & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
        /out:"$here\荣耀分享助手.exe" `
        /win32icon:app.ico /win32manifest:app.manifest `
        /resource:bridge.js,HonorShare.bridge.js `
        /reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll `
        Program.cs
    if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
    Write-Output "Built: $(Join-Path $here '荣耀分享助手.exe')"
} finally {
    Pop-Location
}
