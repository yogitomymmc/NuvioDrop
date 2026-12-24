param(
    [Parameter(Mandatory=$true)][string]$InnoCompiler,
    [string]$Destination = (Join-Path $PSScriptRoot 'Builds/Installer-0.9.3'),
    [switch]$UsePublishedPayload,
    [switch]$InstallerTest
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Build-Installer.ps1') -InnoCompiler $InnoCompiler -Destination $Destination -UsePublishedPayload:$UsePublishedPayload -InstallerTest:$InstallerTest
$destinationPath = [System.IO.Path]::GetFullPath($Destination)
$engineName = if ($InstallerTest) { 'NuvioDrop-Setup-Test.exe' } else { 'NuvioDrop-Setup-0.9.3-x64.exe' }
$backend = Join-Path $destinationPath $engineName
$hash = (Get-FileHash -LiteralPath $backend -Algorithm SHA256).Hash
$frontend = Join-Path $destinationPath 'Custom'
$testValue = $InstallerTest.IsPresent.ToString().ToLowerInvariant()
& dotnet.exe publish (Join-Path $PSScriptRoot 'SetupUI/NuvioDrop.Setup.csproj') -c Release -r win-x64 --self-contained true "-p:BackendInstaller=$backend" "-p:BackendSHA256=$hash" "-p:InstallerTest=$testValue" '-p:NuGetAudit=false' -o $frontend
if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать интерфейс установщика.' }
$outputName = if ($InstallerTest) { 'NuvioDrop-Setup-Custom-Test.exe' } else { 'NuvioDrop-Setup-0.9.3-Custom-x64.exe' }
Copy-Item -LiteralPath (Join-Path $frontend 'NuvioDrop-Setup.exe') -Destination (Join-Path $destinationPath $outputName)
Write-Output "Кастомный установщик готов. $(Join-Path $destinationPath $outputName)"
