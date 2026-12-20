param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [switch]$Installer
)

$ErrorActionPreference = "Stop"

$repoRoot = $PSScriptRoot

if ($Installer) {
    $params = @{ Configuration = $Configuration }
    if (-not [string]::IsNullOrWhiteSpace($Version)) { $params.Version = $Version }
    & (Join-Path $repoRoot "installer\build-installer.ps1") @params
    exit $LASTEXITCODE
}

$csproj = Join-Path $repoRoot "OcEditor.Server.csproj"
$publishDir = Join-Path $repoRoot "dist\server"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

$publishArgs = @(
    "publish", $csproj,
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-o", $publishDir
)
if (-not [string]::IsNullOrWhiteSpace($Version)) { $publishArgs += "-p:Version=$Version" }

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "Server: $(Join-Path $publishDir 'oceditor-server.exe')"
