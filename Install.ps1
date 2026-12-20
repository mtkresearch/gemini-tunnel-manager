param(
    [string]$Destination=(Join-Path $env:LOCALAPPDATA 'GeminiTunnelManager'),
    [switch]$Portable,
    [switch]$NoLaunch,
    [switch]$NoShortcut
)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$manifestPath=Join-Path $root 'release-manifest.json'
if(Test-Path -LiteralPath $manifestPath){
    $manifest=Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    foreach($entry in $manifest.files){
        $path=[IO.Path]::GetFullPath((Join-Path $root $entry.path))
        $prefix=[IO.Path]::GetFullPath($root).TrimEnd('\')+'\'
        if(-not $path.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){throw 'Unsafe release manifest path.'}
        if(-not(Test-Path -LiteralPath $path -PathType Leaf)){throw "Release file is missing: $($entry.path)"}
        if((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256){throw "Release checksum mismatch: $($entry.path)"}
    }
    $appSource=Join-Path $root 'Gemini Tunnel Manager.exe'
}else{
    & (Join-Path $root 'Build.ps1')
    $appSource=Join-Path $root 'Gemini Tunnel Manager.next.exe'
}
if($Portable){
    $helper=Join-Path $root 'Seat_Ssh.ps1'
    if(Test-Path -LiteralPath $manifestPath){Unblock-File -LiteralPath $helper}
    if(-not $NoLaunch){Start-Process -FilePath $appSource -WorkingDirectory $root}
    Write-Host "Portable app ready in $root"
    return
}
$sourceApp=Join-Path $root 'Gemini Tunnel Manager.exe'
$sourceRunning=@(Get-Process -Name 'Gemini Tunnel Manager' -ErrorAction SilentlyContinue | Where-Object {$_.Path -eq $sourceApp})
if($sourceRunning){throw 'Quit the source app from its tray before running the installer.'}
$resolved=[IO.Path]::GetFullPath($Destination)
if($resolved.TrimEnd('\') -eq ([IO.Path]::GetFullPath($root)).TrimEnd('\')){throw 'Choose a different installation folder, or use Start.cmd for portable mode.'}
$running=@(Get-Process -Name 'Gemini Tunnel Manager' -ErrorAction SilentlyContinue | Where-Object {$_.Path -eq (Join-Path $resolved 'Gemini Tunnel Manager.exe')})
if($running){throw 'Quit the installed app from its system tray menu before updating.'}
New-Item -ItemType Directory -Path $resolved -Force | Out-Null
Copy-Item -LiteralPath $appSource -Destination (Join-Path $resolved 'Gemini Tunnel Manager.exe') -Force
foreach($file in @('GeminiUpdater.exe','GeminiSshAskPass.exe','Gemini.ico','Seat_Ssh.ps1','seat-servers.example.json','README.md')){
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination (Join-Path $resolved $file) -Force
}
if(Test-Path -LiteralPath $manifestPath){Unblock-File -LiteralPath (Join-Path $resolved 'Seat_Ssh.ps1')}
New-Item -ItemType Directory -Path (Join-Path $resolved 'ServerPackage') -Force | Out-Null
foreach($file in @('antigravity-server.tar.gz','antigravity-server.tar.gz.sha256','cli_updates.py')){
    Copy-Item -LiteralPath (Join-Path $root "ServerPackage\$file") -Destination (Join-Path $resolved "ServerPackage\$file") -Force
}
if(-not(Test-Path -LiteralPath (Join-Path $resolved 'seat-servers.json'))){
    Copy-Item -LiteralPath (Join-Path $root 'seat-servers.example.json') -Destination (Join-Path $resolved 'seat-servers.json')
}
if(-not $NoShortcut){
    $menu=Join-Path ([Environment]::GetFolderPath('Programs')) 'Gemini Tunnel Manager'
    New-Item -ItemType Directory -Path $menu -Force | Out-Null
    $shell=New-Object -ComObject WScript.Shell
    $link=$shell.CreateShortcut((Join-Path $menu 'Gemini Tunnel Manager.lnk'))
    $link.TargetPath=Join-Path $resolved 'Gemini Tunnel Manager.exe'
    $link.WorkingDirectory=$resolved
    $link.IconLocation=Join-Path $resolved 'Gemini Tunnel Manager.exe'
    $link.Save()
}
Write-Host "Installed to $resolved"
if(-not $NoLaunch){Start-Process -FilePath (Join-Path $resolved 'Gemini Tunnel Manager.exe')}
