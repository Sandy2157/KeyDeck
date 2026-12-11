$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $here)
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null

$cscCandidates = @()
if ($env:CSC) { $cscCandidates += $env:CSC }
if ($env:VSINSTALLDIR) { $cscCandidates += (Join-Path $env:VSINSTALLDIR 'MSBuild\Current\Bin\Roslyn\csc.exe') }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $found = & $vswhere -latest -products * -find 'MSBuild\**\Bin\Roslyn\csc.exe' 2>$null | Select-Object -First 1
    if ($found) { $cscCandidates += $found }
}
$cscCandidates += @(
    'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe'
)
$gc = Get-Command csc.exe -ErrorAction SilentlyContinue
if ($gc) { $cscCandidates += $gc.Source }
$csc = $cscCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $csc) {
    $candidate = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'Roslyn' } | Select-Object -First 1
    if ($candidate) { $csc = $candidate.FullName }
}
if (-not $csc) {
    # Custom MSBuild layouts (e.g. a Build Tools folder at a drive root) are not
    # always registered with vswhere; probe drive roots for common folder names.
    foreach ($drv in (Get-PSDrive -PSProvider FileSystem)) {
        foreach ($folder in @('vs', 'MSBuild', 'BuildTools', 'VisualStudio')) {
            $p = Join-Path (Join-Path $drv.Root $folder) 'MSBuild\Current\Bin\Roslyn\csc.exe'
            if (Test-Path $p) { $csc = $p; break }
        }
        if ($csc) { break }
    }
}
if (-not $csc) {
    throw 'Roslyn csc.exe not found. Install Visual Studio Build Tools, run from a Developer Command Prompt, or set $env:CSC to the Roslyn csc.exe path.'
}

$winmd = $null
$winmdRoots = @()
if ($env:WindowsSdkDir) { $winmdRoots += (Join-Path $env:WindowsSdkDir 'UnionMetadata') }
$winmdRoots += 'C:\Program Files (x86)\Windows Kits\10\UnionMetadata'
$winmdRoots += 'C:\Program Files\Windows Kits\10\UnionMetadata'
foreach ($drv in (Get-PSDrive -PSProvider FileSystem)) {
    $p = Join-Path $drv.Root 'Windows Kits\10\UnionMetadata'
    if (Test-Path $p) { $winmdRoots += $p }
}
foreach ($kitsRoot in $winmdRoots) {
    if (Test-Path $kitsRoot) {
        $candidate = Get-ChildItem $kitsRoot -Recurse -Filter Windows.winmd -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\Facade\\' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($candidate) { $winmd = $candidate.FullName; break }
    }
}
if (-not $winmd) { Write-Warning 'Windows.winmd not found; BLE code may not compile. Install Windows SDK.' }

$sources = Get-ChildItem $here -Recurse -Filter *.cs | ForEach-Object { $_.FullName }
$refs = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Core.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Drawing.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Windows.Forms.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Web.Extensions.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Web.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.InteropServices.WindowsRuntime.dll',
    (Join-Path $here 'lib\QRCoder.dll')
)
if ($winmd) { $refs += $winmd }

function Build-Exe($target, $out, $define) {
    $compilerArgs = @(
        '/nologo', '/langversion:latest', '/optimize+', '/platform:anycpu',
        "/target:$target", "/out:$out", "/win32icon:$here\app.ico", "/win32manifest:$here\app.manifest"
    )
    if ($define) { $compilerArgs += "/define:$define" }
    foreach ($r in $refs) { if (Test-Path $r) { $compilerArgs += "/reference:$r" } }
    $compilerArgs += $sources
    & $csc @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw "build failed: $out" }
    Write-Host "built $out"
}

Build-Exe 'winexe' (Join-Path $dist 'KeyDeck.exe') $null
Build-Exe 'exe' (Join-Path $dist 'KeyDeck.Headless.exe') 'CONSOLE'
Copy-Item (Join-Path $here 'lib\QRCoder.dll') (Join-Path $dist 'QRCoder.dll') -Force
New-Item -ItemType Directory -Force (Join-Path $dist 'web') | Out-Null
$webIndex = Join-Path $root 'web\index.html'
if (-not (Test-Path $webIndex)) { $webIndex = Join-Path $here 'web\index.html' }
Copy-Item $webIndex (Join-Path $dist 'web\index.html') -Force
$assets = Join-Path $root 'assets'
if (Test-Path $assets) {
    New-Item -ItemType Directory -Force (Join-Path $dist 'assets') | Out-Null
    Copy-Item (Join-Path $assets '*.png') (Join-Path $dist 'assets') -Force
}

