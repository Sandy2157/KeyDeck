$ErrorActionPreference = 'Stop'
$sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
$zip = Join-Path $env:TEMP 'android-cmdline-tools.zip'
$url = 'https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip'

if (-not (Test-Path $sdk)) { New-Item -ItemType Directory -Force $sdk | Out-Null }
Write-Host "Downloading $url"
Invoke-WebRequest -Uri $url -OutFile $zip
Expand-Archive -Path $zip -DestinationPath (Join-Path $sdk 'cmdline-tools-temp') -Force
$latest = Join-Path $sdk 'cmdline-tools\latest'
if (Test-Path $latest) { Remove-Item -Recurse -Force $latest }
New-Item -ItemType Directory -Force (Split-Path -Parent $latest) | Out-Null
Move-Item (Join-Path $sdk 'cmdline-tools-temp\cmdline-tools') $latest
Remove-Item -Recurse -Force (Join-Path $sdk 'cmdline-tools-temp')

$sdkmanager = Join-Path $latest 'bin\sdkmanager.bat'
$yes = ("y`n" * 100)
$yes | & $sdkmanager --sdk_root=$sdk 'platforms;android-34' 'build-tools;36.0.0'
Write-Host ''
Write-Host "Android SDK ready: $sdk"
Write-Host 'Set ANDROID_HOME to this directory, then run build-apk.ps1.'
