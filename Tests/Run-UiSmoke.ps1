param([string]$OutputDirectory)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
if(-not $OutputDirectory){$OutputDirectory=Join-Path $root '.oil-ui\shots'}
$output=[IO.Path]::GetFullPath($OutputDirectory)
$bin=Join-Path $root '.oil-ui\test-bin'
New-Item -ItemType Directory -Path $bin -Force | Out-Null
New-Item -ItemType Directory -Path $output -Force | Out-Null
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe=Join-Path $bin 'Gemini-UI-Smoke.exe'
& $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /main:GeminiTunnelManager.UiSmoke "/out:$exe" "/win32icon:$root\Gemini.ico" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Management.dll /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$root\GeminiTunnelManager.cs" "$root\TeamFeatures.cs" "$root\MonitorForm.cs" "$root\MonitorTheme.cs" "$root\AppUpdates.cs" "$root\UpdateHttp.cs" "$root\UpdateServices.cs" "$root\UpdatesDialog.cs" "$root\MainForm.Updates.cs" "$root\AssemblyInfo.cs" "$PSScriptRoot\UiSmoke.cs"
if($LASTEXITCODE -ne 0){throw 'UI test compilation failed.'}
# These are real UI tests: native forms appear briefly so PrintWindow can capture them.
# Preview mode never starts SSH, checks Chrome, saves connection settings or creates tray icons.
$process=Start-Process -FilePath $exe -ArgumentList ('"'+$output+'"') -PassThru
if(-not $process.WaitForExit(30000)){$process.Kill();throw 'UI smoke checks timed out.'}
$results=Join-Path $output 'results.txt'
if(Test-Path -LiteralPath $results){Get-Content -LiteralPath $results}
if($process.ExitCode -ne 0){throw 'UI smoke checks failed.'}
