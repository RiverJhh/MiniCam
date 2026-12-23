$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$releases = Join-Path $root "releases"
$standaloneDir = Join-Path $releases "MiniCam-Standalone"
$liteDir = Join-Path $releases "MiniCam-Lite"

Stop-Process -Name MiniCam -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

if (Test-Path $standaloneDir) { Remove-Item -Recurse -Force $standaloneDir }
if (Test-Path $liteDir) { Remove-Item -Recurse -Force $liteDir }

Write-Host "=== Building Standalone (Self-Contained .NET 9) ==="
dotnet publish "$root\MiniCam.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $standaloneDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== Building Lite (Framework-Dependent, requires .NET 9 Desktop Runtime) ==="
dotnet publish "$root\MiniCam.csproj" -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $liteDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== Release Artifacts ==="
Get-ChildItem $releases -Recurse -File | Select-Object FullName, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
