$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
& (Join-Path $root 'Build.ps1')
$output=Join-Path $root '.oil-ui\test-bin'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$exe=Join-Path $output 'UpdateSmoke.exe'
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /codepage:65001 /target:exe /platform:x64 "/out:$exe" /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$root\AppUpdates.cs" "$root\UpdateHttp.cs" "$PSScriptRoot\UpdateSmoke.cs"
if($LASTEXITCODE -ne 0){throw 'Updater test compilation failed.'}
& $exe (Join-Path $root 'Gemini Tunnel Manager.next.exe')
if($LASTEXITCODE -ne 0){throw 'Updater checks failed.'}
