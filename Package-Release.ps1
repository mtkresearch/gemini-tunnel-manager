param([ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version='1.2.0')
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
& (Join-Path $root 'Build.ps1')
$release=[IO.Path]::GetFullPath((Join-Path $root 'Release'))
$stage=[IO.Path]::GetFullPath((Join-Path $release ("stage-"+$Version)))
if(-not $stage.StartsWith($release.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Unsafe staging path.'}
if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Gemini Tunnel Manager.next.exe') -Destination (Join-Path $stage 'Gemini Tunnel Manager.exe')
foreach($file in @('GeminiUpdater.exe','GeminiSshAskPass.exe','Gemini.ico','Seat_Ssh.ps1','seat-servers.example.json','README.md','Install.ps1','Install.cmd')){
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination (Join-Path $stage $file)
}
$start=(Get-Content -LiteralPath (Join-Path $root 'Install.cmd') -Raw).Replace('& $installer"','& $installer -Portable"')
[IO.File]::WriteAllText((Join-Path $stage 'Start.cmd'),$start,[Text.Encoding]::ASCII)
New-Item -ItemType Directory -Path (Join-Path $stage 'ServerPackage') -Force | Out-Null
foreach($file in @('antigravity-server.tar.gz','antigravity-server.tar.gz.sha256','cli_updates.py')){
    Copy-Item -LiteralPath (Join-Path $root "ServerPackage\$file") -Destination (Join-Path $stage "ServerPackage\$file")
}
$entries=@(Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object {
    [pscustomobject]@{path=$_.FullName.Substring($stage.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
})
$manifest=[pscustomobject]@{version=$Version;platform='windows-x64';files=$entries}
[IO.File]::WriteAllText((Join-Path $stage 'release-manifest.json'),($manifest|ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
$zip=Join-Path $release ("Gemini-Tunnel-Manager-v"+$Version+"-win-x64.zip")
if(Test-Path -LiteralPath $zip){Remove-Item -LiteralPath $zip}
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
$hash=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'),($hash+'  '+[IO.Path]::GetFileName($zip)+[Environment]::NewLine),[Text.Encoding]::ASCII)
Write-Host "Packaged $zip"
Write-Host "SHA256 $hash"
