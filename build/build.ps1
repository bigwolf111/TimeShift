# TimeShift build script (ASCII only so Windows PowerShell 5.1 parses it correctly).
#   powershell -NoProfile -ExecutionPolicy Bypass -File build\build.ps1
# Outputs in dist\:
#   TimeShift32.exe / TimeShift64.exe           main GUI
#   TimeShift.Core.dll                          core library
#   TimeShiftHook32.dll / TimeShiftHook64.dll   injected hook modules
#   TimeShiftInjector32.exe / TimeShiftInjector64.exe  same-bitness injector helpers
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'build\out'
$dist = Join-Path $root 'dist'

function Find-MSBuild {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $p = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
        if ($p -and (Test-Path $p)) { return $p }
    }
    $candidates = @(
        (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe')
    )
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    throw 'MSBuild.exe not found. Install Visual Studio 2022 or Build Tools.'
}

$msbuild = Find-MSBuild
Write-Host "MSBuild: $msbuild"

function Invoke-MSBuild {
    param([string]$Project, [string]$Platform, [string]$Configuration = 'Release')
    Write-Host "==> Build $Project ($Configuration|$Platform)"
    $buildArgs = @($Project, '-nologo', '-v:minimal', '-restore', '-m',
                   "-p:Configuration=$Configuration", "-p:Platform=$Platform")
    & $msbuild @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $Project ($Configuration|$Platform)" }
}

# 1. Native hook DLLs (Win32 and x64)
$hookProj = Join-Path $root 'src\TimeShift.Hook\TimeShift.Hook.vcxproj'
Invoke-MSBuild $hookProj 'Win32'
Invoke-MSBuild $hookProj 'x64'

# 2. C# projects
$appProj = Join-Path $root 'src\TimeShift.App\TimeShift.App.csproj'
$injProj = Join-Path $root 'src\TimeShift.Injector\TimeShift.Injector.csproj'
$probeProj = Join-Path $root 'tests\TimeProbe\TimeProbe.csproj'
$runnerProj = Join-Path $root 'tests\TimeShift.TestRunner\TimeShift.TestRunner.csproj'
foreach ($p in @('x86', 'x64')) {
    Invoke-MSBuild $appProj $p
    Invoke-MSBuild $injProj $p
    Invoke-MSBuild $probeProj $p
    Invoke-MSBuild $runnerProj $p
}

# 3. Assemble dist
New-Item -ItemType Directory -Force -Path $dist | Out-Null
Get-ChildItem $dist -File | Remove-Item -Force

Copy-Item (Join-Path $out 'Hook\Win32\Release\TimeShiftHook32.dll') (Join-Path $dist 'TimeShiftHook32.dll')
Copy-Item (Join-Path $out 'Hook\x64\Release\TimeShiftHook64.dll') (Join-Path $dist 'TimeShiftHook64.dll')
$src = Join-Path $root 'src'
Copy-Item (Join-Path $src 'TimeShift.App\bin\x86\Release\net48\TimeShift.exe') (Join-Path $dist 'TimeShift32.exe')
Copy-Item (Join-Path $src 'TimeShift.App\bin\x64\Release\net48\TimeShift.exe') (Join-Path $dist 'TimeShift64.exe')
Copy-Item (Join-Path $src 'TimeShift.App\bin\x64\Release\net48\TimeShift.Core.dll') (Join-Path $dist 'TimeShift.Core.dll')
Copy-Item (Join-Path $src 'TimeShift.Injector\bin\x86\Release\net48\TimeShiftInjector.exe') (Join-Path $dist 'TimeShiftInjector32.exe')
Copy-Item (Join-Path $src 'TimeShift.Injector\bin\x64\Release\net48\TimeShiftInjector.exe') (Join-Path $dist 'TimeShiftInjector64.exe')

Write-Host ''
Write-Host 'Build finished. dist:'
Get-ChildItem $dist | Format-Table Name, Length -AutoSize | Out-String | Write-Host
