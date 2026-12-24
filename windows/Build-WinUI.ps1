param([string]$Destination = (Join-Path $PSScriptRoot 'Builds/WinUI-0.9.3'))
$ErrorActionPreference = 'Stop'
function Invoke-NuvioDotnet {
    param([string[]]$Arguments)
    & dotnet.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Сборка NuvioDrop завершилась с ошибкой $LASTEXITCODE." }
}
$destinationPath = [System.IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
Invoke-NuvioDotnet -Arguments @('publish', (Join-Path $PSScriptRoot 'WinUI/NuvioDrop.WinUI.csproj'), '-c', 'Release', '-p:NuGetAudit=false', '-o', $destinationPath)
Invoke-NuvioDotnet -Arguments @('publish', (Join-Path $PSScriptRoot 'NuvioDrop.Windows.csproj'), '-c', 'Release', '-p:NuGetAudit=false', '-p:Version=0.9.3', '-o', (Join-Path $destinationPath 'Animation'))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WinUI/README.md') -Destination (Join-Path $destinationPath 'README.md')
Write-Output "Сборка готова. Запустите $(Join-Path $destinationPath 'NuvioDrop.exe')."
