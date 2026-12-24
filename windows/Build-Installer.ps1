param(
    [Parameter(Mandatory=$true)][string]$InnoCompiler,
    [string]$Destination = (Join-Path $PSScriptRoot 'Builds/Installer-0.9.3'),
    [switch]$UsePublishedPayload,
    [switch]$InstallerTest
)
$ErrorActionPreference = 'Stop'
function Invoke-NuvioInstallerCommand {
    param([string]$Executable, [string[]]$Arguments)
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Сборка установщика завершилась с ошибкой $LASTEXITCODE." }
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$destinationPath = [System.IO.Path]::GetFullPath($Destination)
$payload = Join-Path $destinationPath 'payload'
New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
if (-not $UsePublishedPayload) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'WinUI/Assets/NuvioDrop.ico'))) {
        & (Join-Path $PSScriptRoot 'Installer/Make-Icon.ps1')
    }
    Invoke-NuvioInstallerCommand -Executable 'dotnet.exe' -Arguments @('publish', (Join-Path $PSScriptRoot 'WinUI/NuvioDrop.WinUI.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:NuGetAudit=false', '-o', $payload)
    Invoke-NuvioInstallerCommand -Executable 'dotnet.exe' -Arguments @('publish', (Join-Path $PSScriptRoot 'NuvioDrop.Windows.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:NuGetAudit=false', '-p:Version=0.9.3', '-o', (Join-Path $payload 'Animation'))
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WinUI/Assets/NuvioDrop.ico') -Destination (Join-Path $payload 'Assets/NuvioDrop.ico')
foreach ($required in @('NuvioDrop.exe','NuvioDrop.pri','MainWindow.xbf','coreclr.dll','Assets/NuvioDrop.ico','Animation/NuvioDrop.Windows.exe','Animation/coreclr.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $required))) { throw "В сборке отсутствует $required." }
}
$runtime = Get-Content -Raw -LiteralPath (Join-Path $payload 'NuvioDrop.runtimeconfig.json') | ConvertFrom-Json
if ($runtime.runtimeOptions.frameworks -or $runtime.runtimeOptions.framework) { throw 'Для установщика нужна сборка со встроенной средой .NET.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WinUI/README.md') -Destination (Join-Path $payload 'README.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY.txt') -Destination (Join-Path $payload 'THIRD-PARTY.txt')
$packageRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
foreach ($package in @('microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64','microsoft.aspnetcore.app.runtime.win-x64','microsoft.windowsappsdk','microsoft.windowsappsdk.winui','qrcoder')) {
    $packageFolder = Join-Path $packageRoot $package
    if (-not (Test-Path -LiteralPath $packageFolder)) { continue }
    $packageLicenseFolder = Join-Path $payload "Licenses/$package"
    New-Item -ItemType Directory -Force -Path $packageLicenseFolder | Out-Null
    Get-ChildItem -LiteralPath $packageFolder -Recurse -File | Where-Object { $_.Name -match '^(LICENSE(\.TXT|\.MD)?|THIRD-PARTY-NOTICES\.TXT|ThirdPartyNotices\.txt)$' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $packageLicenseFolder $_.Name) -Force
    }
}
$argsForCompiler = @('/Qp', "/DPayloadDir=$payload", "/DInstallerOutput=$destinationPath")
if ($InstallerTest) { $argsForCompiler += '/DInstallerTest' }
$argsForCompiler += (Join-Path $PSScriptRoot 'Installer/NuvioDrop.iss')
Invoke-NuvioInstallerCommand -Executable $compiler -Arguments $argsForCompiler
Write-Output "Установщик готов в $destinationPath."
