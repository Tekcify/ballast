param(
    [switch]$NoInstall,
    [ValidateSet('x64', 'arm64')]
    [string]$Arch
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not $Arch) {
    $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
}
$rid = "win-$Arch"
$out = Join-Path $PSScriptRoot "..\build\windows\$rid"

dotnet publish src/Ballast/Ballast.csproj -c Release -r $rid -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# ballast, the command-line tool (ballast gate, ballast tune), from linux/src/Ballast.Cli.
# It goes in bin\ because Windows sees ballast.exe and Ballast.exe as the same file.
# A native build is small and starts fast, but it needs the C++ build tools from
# Visual Studio; without them, fall back to a single-file .NET build.
$cliProject = Join-Path $PSScriptRoot '..\linux\src\Ballast.Cli'
$cli = Join-Path $out 'bin'
dotnet publish $cliProject -c Release -r $rid -p:BallastNative=true -o $cli
if ($LASTEXITCODE -ne 0) {
    Write-Host "note: native build of ballast.exe failed (are the Visual Studio C++ tools installed?); building it as a single .NET file instead"
    dotnet publish $cliProject -c Release -r $rid -o $cli
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish of ballast.exe failed" }
}
Get-ChildItem $cli -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item

if ($NoInstall) {
    Write-Host "built $out\Ballast.exe"
    Write-Host "built $cli\ballast.exe"
    return
}

$target = Join-Path $env:LOCALAPPDATA 'Programs\Ballast'
Get-Process Ballast -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($target, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $out 'Ballast.exe') $target -Force

$targetBin = Join-Path $target 'bin'
New-Item -ItemType Directory -Force $targetBin | Out-Null
Copy-Item (Join-Path $cli 'ballast.exe') $targetBin -Force

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'Ballast.lnk'))
$shortcut.TargetPath = Join-Path $target 'Ballast.exe'
$shortcut.Description = 'Memory and storage, sorted'
$shortcut.Save()

Write-Host "installed $target\Ballast.exe"
Write-Host "installed $targetBin\ballast.exe"
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not (($userPath -split ';') -contains $targetBin)) {
    Write-Host "To type just ballast, add it to your PATH once (then open a new terminal):"
    Write-Host "  [Environment]::SetEnvironmentVariable('Path', `"`$([Environment]::GetEnvironmentVariable('Path','User'));$targetBin`", 'User')"
}
Start-Process (Join-Path $target 'Ballast.exe')
