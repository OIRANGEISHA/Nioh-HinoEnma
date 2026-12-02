param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'build')
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'launcher'
$output = [IO.Directory]::CreateDirectory((Join-Path $OutputRoot $Configuration)).FullName
$binary = Join-Path $output 'Nioh-HinoEnma-1.0.0-beta.6.3-windows-x64.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$embedded = Join-Path $PSScriptRoot 'data/wing63.bin.gz'
if (!(Test-Path -LiteralPath $embedded -PathType Leaf)) { throw 'Missing embedded wing asset differences.' }
$params = @('/nologo','/target:winexe','/platform:x64','/utf8output','/codepage:65001','/warnaserror+',
    '/reference:System.dll','/reference:System.Core.dll','/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll','/reference:System.Web.Extensions.dll',
    "/resource:$embedded,HinoEnma.Wing63.delta.gz", "/win32manifest:$source/app.manifest", "/out:$binary")
if ($Configuration -eq 'Release') { $params += '/optimize+' }
else { $params += @('/optimize-', '/define:DEBUG;TRACE', '/debug:full') }
$params += @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
& $compiler @params
if ($LASTEXITCODE -ne 0) { throw 'Failed to compile the launcher.' }
$receipt = Join-Path $output 'self-tests.json'
$testProcess = Start-Process -FilePath $binary -ArgumentList '--self-test', ('"' + $receipt + '"') -WindowStyle Hidden -PassThru -Wait
if ($testProcess.ExitCode -ne 0) { throw 'The launcher self-tests failed.' }
$checks = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
if (!$checks.success -or $checks.game_access -or $checks.count -lt 31) { throw 'Unexpected launcher self-test result.' }
$info = (Get-Item -LiteralPath $binary).VersionInfo
if ($info.ProductVersion -ne '1.0.0-beta.6.3' -or $info.FileVersion -ne '1.0.0.86') { throw 'Incorrect executable version.' }
Write-Output "$Configuration  $($checks.count) checks  $binary"
