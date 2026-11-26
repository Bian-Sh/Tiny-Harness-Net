[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$localTime = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::UtcNow, 'China Standard Time')
$output = Join-Path $root ('outputs/' + $localTime.ToString('yyyy-MM-dd_HHmmss') + '_TinyHarness_win-x64')
if (Test-Path -LiteralPath $output) { throw "发布目录已存在：$output" }
$project = Join-Path $PSScriptRoot 'TinyHarness.Demo.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained true --output $output --nologo
if ($LASTEXITCODE -ne 0) { throw 'Tiny Harness 发布失败。' }
$executable = Join-Path $output 'TinyHarness.Demo.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '发布目录中缺少主程序。' }
Get-Item -LiteralPath $executable
