param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

$packageRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = $packageRoot
$csproj = Join-Path $packageRoot "OcEditor.Server.csproj"
$publishDir = Join-Path $repoRoot "dist\server"
$outputDir = Join-Path $repoRoot "dist\installer"
$iss = Join-Path $PSScriptRoot "oceditor-server.iss"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $match = Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
    if ($match) { $Version = $match.Matches[0].Groups[1].Value.Trim() }
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "0.3.1" }
}

if (-not $SkipPublish) {
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
    dotnet publish $csproj -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    # Also publish the standalone migration tool next to the server executable.
    $migrateProject = Join-Path $packageRoot "migrate\OcEditor.Migrate.csproj"
    dotnet publish $migrateProject -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (migrate) failed with exit code $LASTEXITCODE" }
}

$iscc = $env:INNO_SETUP_ISCC
if ([string]::IsNullOrWhiteSpace($iscc) -or -not (Test-Path $iscc)) {
    $command = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($command) { $iscc = $command.Source }
}
if ([string]::IsNullOrWhiteSpace($iscc) -or -not (Test-Path $iscc)) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        (Join-Path $env:TEMP "InnoSetup6\ISCC.exe")
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { $iscc = $candidate; break }
    }
}
if ([string]::IsNullOrWhiteSpace($iscc) -or -not (Test-Path $iscc)) {
    throw "ISCC.exe not found. Install Inno Setup 6 (choco install innosetup) or set INNO_SETUP_ISCC."
}

New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
& $iscc "/O$outputDir" "/DMyVersion=$Version" "/DSourceDir=$publishDir" $iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE" }

$installer = Join-Path $outputDir "oceditor-server-$Version-win-x64.exe"
if (-not (Test-Path $installer)) { throw "Installer was not produced: $installer" }
$hash = (Get-FileHash -Path $installer -Algorithm SHA256).Hash.ToLowerInvariant()
$hashFile = "$installer.sha256"
"$hash  $(Split-Path -Leaf $installer)" | Set-Content -Path $hashFile -Encoding Ascii

Write-Host "Installer: $installer"
Write-Host "SHA256:    $hash"
