# SPDX-License-Identifier: GPL-3.0-only
# Generate the two untracked references used by Ui.csproj from the installed Windows control.
[CmdletBinding()]
param([string]$AximpPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $AximpPath) {
    $sdk = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft SDKs\Windows'
    $tool = Get-ChildItem -Path "$sdk\v*\bin\NETFX*Tools\AxImp.exe" -File |
        Sort-Object -Property FullName -Descending | Select-Object -First 1
    if (-not $tool) { throw 'Install the .NET Framework SDK tools or pass -AximpPath.' }
    $AximpPath = $tool.FullName
}
$control = Join-Path $env:windir 'System32\mstscax.dll'
foreach ($file in @($AximpPath, $control)) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing Windows component $file" }
}
$stage = Join-Path ([IO.Path]::GetTempPath()) ('rdpsync-sdk-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $stage
try {
    Push-Location -LiteralPath $stage
    try {
        & $AximpPath $control /out:AxMSTSCLib.dll
        if ($LASTEXITCODE -ne 0) { throw "Aximp returned $LASTEXITCODE" }
    } finally { Pop-Location }
    $names = @('AxMSTSCLib.dll', 'MSTSCLib.dll')
    foreach ($name in $names) {
        $inputFile = Join-Path $stage $name
        if (-not (Test-Path -LiteralPath $inputFile -PathType Leaf)) { throw "SDK did not generate $name" }
        $null = [Reflection.AssemblyName]::GetAssemblyName($inputFile)
    }
    foreach ($name in $names) {
        Copy-Item -LiteralPath (Join-Path $stage $name) -Destination (Join-Path $PSScriptRoot $name) -Force
    }
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
