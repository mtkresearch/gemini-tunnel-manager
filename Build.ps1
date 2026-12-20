param([switch]$NoPackage)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
foreach($scriptName in @('Build.ps1','Install.ps1','Seat_Ssh.ps1','Package-Release.ps1')){
    $tokens=$null;$errors=$null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $root $scriptName),[ref]$tokens,[ref]$errors)
    if($errors){throw "PowerShell syntax errors in $scriptName : $errors"}
}
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if(-not(Test-Path -LiteralPath $compiler)){throw 'Install .NET Framework 4.8 developer/runtime tools on this Windows PC.'}
if(-not(Get-Command ssh.exe -ErrorAction SilentlyContinue)){throw 'Enable the Windows OpenSSH Client optional feature.'}
if(-not $NoPackage){
    $package=Join-Path $root 'ServerPackage'
    & tar.exe -czf (Join-Path $package 'antigravity-server.tar.gz') -C $package antigravity server_setup.py server_status.py cli_updates.py
    if($LASTEXITCODE -ne 0){throw 'Server package creation failed.'}
    $hash=(Get-FileHash -LiteralPath (Join-Path $package 'antigravity-server.tar.gz') -Algorithm SHA256).Hash
    [IO.File]::WriteAllText((Join-Path $package 'antigravity-server.tar.gz.sha256'),$hash+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
}
& $compiler /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ /out:"$root\GeminiSshAskPass.exe" /reference:System.Security.dll /reference:System.Web.Extensions.dll "$root\GeminiSshAskPass.cs"
if($LASTEXITCODE -ne 0){throw 'SSH credential helper compilation failed.'}
& $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /out:"$root\Gemini Tunnel Manager.next.exe" /win32icon:"$root\Gemini.ico" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Management.dll /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$root\GeminiTunnelManager.cs" "$root\TeamFeatures.cs" "$root\MonitorForm.cs" "$root\MonitorTheme.cs" "$root\AppUpdates.cs" "$root\UpdateHttp.cs" "$root\UpdateServices.cs" "$root\UpdatesDialog.cs" "$root\MainForm.Updates.cs" "$root\AssemblyInfo.cs"
if($LASTEXITCODE -ne 0){throw 'App compilation failed.'}
& $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /out:"$root\GeminiUpdater.exe" /reference:System.Windows.Forms.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$root\AppUpdates.cs" "$root\UpdateHttp.cs" "$root\GeminiUpdater.cs" "$root\AssemblyInfo.cs"
if($LASTEXITCODE -ne 0){throw 'Updater helper compilation failed.'}
Write-Host 'Built Gemini Tunnel Manager.next.exe and verified server package.'
