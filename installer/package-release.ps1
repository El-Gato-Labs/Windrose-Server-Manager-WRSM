param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "",
    [string]$OutputRoot = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory
    )

    $resolvedFilePath = Resolve-ProcessFile -FilePath $FilePath
    $process = Start-Process -FilePath $resolvedFilePath -ArgumentList $Arguments -WorkingDirectory $WorkingDirectory -NoNewWindow -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "$resolvedFilePath failed with exit code $($process.ExitCode)."
    }
}

function Resolve-ProcessFile {
    param([string]$FilePath)

    if (Test-Path -LiteralPath $FilePath -PathType Leaf) {
        return (Resolve-Path -LiteralPath $FilePath).Path
    }

    foreach ($candidate in @($FilePath, "$FilePath.cmd", "$FilePath.exe", "$FilePath.bat")) {
        $command = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($command -and -not [string]::IsNullOrWhiteSpace($command.Source)) {
            $extension = [System.IO.Path]::GetExtension($command.Source)
            if ($extension -in @(".exe", ".cmd", ".bat")) {
                return $command.Source
            }
        }
    }

    throw "Could not find an executable command for '$FilePath'."
}

function Resolve-DotNet {
    param([string]$RepoRoot)

    $localDotNet = Join-Path $RepoRoot ".tools\dotnet\dotnet.exe"
    if (Test-Path -LiteralPath $localDotNet -PathType Leaf) {
        return $localDotNet
    }

    return "dotnet"
}

function Resolve-Version {
    param(
        [string]$RequestedVersion,
        [string]$RepoRoot
    )

    if (-not [string]::IsNullOrWhiteSpace($RequestedVersion)) {
        return $RequestedVersion.Trim()
    }

    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($git) {
        try {
            $tag = (& git -C $RepoRoot describe --tags --always --dirty) 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($tag)) {
                return $tag.Trim()
            }
        } catch {
            # Fall through to the timestamped local version below.
        }
    }

    return "local-" + (Get-Date -Format "yyyyMMdd-HHmmss")
}

function Copy-RequiredDirectory {
    param(
        [string]$Source,
        [string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source -PathType Container)) {
        throw "Required release directory '$Source' was not found."
    }

    Copy-Item -LiteralPath $Source -Destination $Destination -Recurse -Force
}

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$dotnet = Resolve-DotNet -RepoRoot $repoRoot
$releaseVersion = Resolve-Version -RequestedVersion $Version -RepoRoot $repoRoot

if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot ".deploy\release"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot $OutputRoot
}

$publishDir = Join-Path $OutputRoot "publish"
$stagingRoot = Join-Path $OutputRoot "WRSM-$releaseVersion-$Runtime"
$zipPath = "$stagingRoot.zip"
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null

if (-not $SkipBuild) {
    Invoke-Checked -FilePath "npm" -Arguments @("ci", "--prefix", "web") -WorkingDirectory $repoRoot
    Invoke-Checked -FilePath "npm" -Arguments @("--prefix", "web", "run", "build") -WorkingDirectory $repoRoot
    Invoke-Checked -FilePath $dotnet -Arguments @(
        "publish",
        "src/WRSM.Server/WRSM.Server.csproj",
        "-c", $Configuration,
        "-r", $Runtime,
        "--self-contained", "true",
        "-p:InformationalVersion=$releaseVersion",
        "-o", $publishDir
    ) -WorkingDirectory $repoRoot
}

$exePath = Join-Path $publishDir "WRSM.Server.exe"
$webIndex = Join-Path $publishDir "web\index.html"
if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    throw "Published WRSM.Server.exe was not found at '$exePath'."
}
if (-not (Test-Path -LiteralPath $webIndex -PathType Leaf)) {
    throw "Published web assets were not found at '$webIndex'. Build the frontend before packaging."
}

if (Test-Path -LiteralPath $stagingRoot) {
    Remove-Item -LiteralPath $stagingRoot -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

New-Item -ItemType Directory -Path $stagingRoot | Out-Null
Get-ChildItem -LiteralPath $publishDir -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $stagingRoot -Recurse -Force
}
Copy-Item -LiteralPath (Join-Path $repoRoot "README.md") -Destination $stagingRoot -Force

$docsTarget = Join-Path $stagingRoot "docs"
New-Item -ItemType Directory -Path $docsTarget | Out-Null
Copy-RequiredDirectory -Source (Join-Path $repoRoot "docs\images") -Destination $docsTarget

$installerTarget = Join-Path $stagingRoot "installer"
New-Item -ItemType Directory -Path $installerTarget | Out-Null
Copy-Item -LiteralPath (Join-Path $repoRoot "installer\install.ps1") -Destination $installerTarget -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "installer\uninstall-notes.md") -Destination $installerTarget -Force

$pluginTarget = Join-Path $stagingRoot "plugin"
New-Item -ItemType Directory -Path $pluginTarget | Out-Null
Copy-RequiredDirectory -Source (Join-Path $repoRoot "plugin\wrsm") -Destination $pluginTarget

foreach ($runtimePath in @("wrsm.json", "wrsm_data")) {
    $candidate = Join-Path $stagingRoot $runtimePath
    if (Test-Path -LiteralPath $candidate) {
        throw "Release package staging contains runtime state '$runtimePath'."
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stagingRoot,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
Write-Host "Created WRSM release package: $zipPath"
