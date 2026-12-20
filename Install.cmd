@echo off
setlocal
set "GEMINI_INSTALL_ROOT=%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -Command "$root=$env:GEMINI_INSTALL_ROOT; $manifest=Join-Path $root 'release-manifest.json'; $installer=Join-Path $root 'Install.ps1'; if(Test-Path -LiteralPath $manifest){$m=Get-Content -LiteralPath $manifest -Raw|ConvertFrom-Json; $entry=@($m.files|Where-Object path -eq 'Install.ps1'); if($entry.Count -ne 1 -or (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ne $entry[0].sha256){throw 'Installer checksum mismatch'}; Unblock-File -LiteralPath $installer}; & $installer"
set "GEMINI_INSTALL_EXIT=%errorlevel%"
if not "%GEMINI_INSTALL_EXIT%"=="0" pause
exit /b %GEMINI_INSTALL_EXIT%
