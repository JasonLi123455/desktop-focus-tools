$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$framework = Split-Path $compiler
$wpf = Join-Path $framework 'WPF'
$winmd = Join-Path $env:WINDIR 'System32\WinMetadata'
$refs = @(
    (Join-Path $framework 'System.Drawing.dll'),
    (Join-Path $framework 'System.Windows.Forms.dll'),
    (Join-Path $framework 'System.Runtime.WindowsRuntime.dll'),
    (Join-Path $framework 'System.Runtime.dll'),
    (Join-Path $wpf 'WindowsBase.dll'),
    (Join-Path $wpf 'UIAutomationClient.dll'),
    (Join-Path $wpf 'UIAutomationTypes.dll')
) + (Get-ChildItem -LiteralPath $winmd -Filter '*.winmd' | ForEach-Object FullName)
$source = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | ForEach-Object FullName
$outdir = Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Force -Path $outdir | Out-Null
$referenceArgs = $refs | ForEach-Object { '/reference:' + $_ }
& $compiler /nologo /target:winexe /platform:x64 /codepage:65001 ('/out:' + (Join-Path $outdir 'WechatFocusGuard.exe')) $referenceArgs $source
if ($LASTEXITCODE -ne 0) { throw "Build failed: $LASTEXITCODE" }
Write-Host "Build complete: $outdir\WechatFocusGuard.exe"
