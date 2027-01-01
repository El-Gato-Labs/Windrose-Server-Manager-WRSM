param(
    [string]$GameDir = "",
    [int]$Port = 0,
    [string]$ServerSource = ""
)

$ErrorActionPreference = "Stop"

function Resolve-GameDir {
    param([string]$InputDir)

    if (-not [string]::IsNullOrWhiteSpace($InputDir)) {
        if (-not (Test-Path -LiteralPath $InputDir -PathType Container)) {
            throw "GameDir '$InputDir' does not exist. Pass an existing Windrose server root."
        }

        return (Resolve-Path -LiteralPath $InputDir).Path
    }

    $current = (Get-Location).Path
    $currentWindrosePlusMod = Join-Path $current "R5\Binaries\Win64\ue4ss\Mods\WindrosePlus"
    if (Test-Path -LiteralPath $currentWindrosePlusMod -PathType Container) {
        return $current
    }

    throw "GameDir is required. Run installer from the Windrose server root containing R5\Binaries\Win64\ue4ss\Mods\WindrosePlus or pass -GameDir <path>."
}

function Ensure-Directory {
    param([string]$Path)

    [System.IO.Directory]::CreateDirectory($Path) | Out-Null
}

function Add-MissingConfigProperty {
    param(
        [Parameter(Mandatory = $true)]$Target,
        [Parameter(Mandatory = $true)][string]$Name,
        $Value
    )

    if (-not ($Target.PSObject.Properties.Name -contains $Name)) {
        $Target | Add-Member -MemberType NoteProperty -Name $Name -Value $Value
    }
}

function Find-SteamCmdPath {
    $explicitPath = [Environment]::GetEnvironmentVariable("STEAMCMD_PATH")
    if (-not [string]::IsNullOrWhiteSpace($explicitPath) -and (Test-Path -LiteralPath $explicitPath -PathType Leaf)) {
        return (Resolve-Path -LiteralPath $explicitPath).Path
    }

    $command = Get-Command steamcmd.exe -ErrorAction SilentlyContinue
    if ($command -and -not [string]::IsNullOrWhiteSpace($command.Source) -and (Test-Path -LiteralPath $command.Source -PathType Leaf)) {
        return $command.Source
    }

    $candidateRoots = @(
        $env:SystemDrive,
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles),
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86),
        [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique

    foreach ($root in $candidateRoots) {
        foreach ($relativePath in @("steamcmd\steamcmd.exe", "SteamCMD\steamcmd.exe")) {
            $candidate = Join-Path $root $relativePath
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                return (Resolve-Path -LiteralPath $candidate).Path
            }
        }
    }

    return ""
}

function New-WrsmPort {
    for ($attempt = 0; $attempt -lt 64; $attempt++) {
        $candidate = Get-Random -Minimum 18000 -Maximum 19000
        if (Test-WrsmPortAvailable -Port $candidate) {
            return $candidate
        }
    }

    throw "Could not find an available WRSM port in 18000-18999."
}

function Test-WrsmPortAvailable {
    param([int]$Port)

    $listener = $null
    try {
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
        $listener.Start()
        return $true
    } catch {
        return $false
    } finally {
        if ($null -ne $listener) {
            $listener.Stop()
        }
    }
}

# The dashboard launcher the WindrosePlus installer generates, or "" when there is none yet. WRSM looks again later.
function Find-WindrosePlusLauncher {
    param([string]$GameDirectory)

    foreach ($relativePath in @(
        "windrose_plus\start_dashboard.bat",
        "windrose_plus\server\start_windrose_plus.bat",
        "WindrosePlus\start_windrose_plus.bat")) {
        $candidate = Join-Path $GameDirectory $relativePath
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }
    }

    return ""
}

function New-WrsmOperationsConfigDefaults {
    param([string]$GameDirectory)

    return [ordered]@{
        gameDirectory = $GameDirectory
        gameLauncher = (Join-Path $GameDirectory "R5\Binaries\Win64\WindroseServer-Win64-Shipping.exe")
        windrosePlusLauncher = (Find-WindrosePlusLauncher -GameDirectory $GameDirectory)
        steamCmdPath = Find-SteamCmdPath
        steamAppId = "4129620"
        gameProcessNames = @("WindroseServer", "WindroseServer-Win64-Shipping")
        windrosePlusProcessNames = @()
        watchdog = [ordered]@{
            enabled = $true
            intervalSeconds = 15
        }
    }
}

function Ensure-WrsmOperationsConfig {
    param(
        [Parameter(Mandatory = $true)]$Config,
        [Parameter(Mandatory = $true)]$OperationsDefaults
    )

    if (-not ($Config.PSObject.Properties.Name -contains "operations")) {
        $Config | Add-Member -MemberType NoteProperty -Name "operations" -Value ([pscustomobject]$OperationsDefaults)
        return
    }

    if ($null -eq $Config.operations) {
        $Config.operations = [pscustomobject]$OperationsDefaults
        return
    }

    Add-MissingConfigProperty -Target $Config.operations -Name "gameDirectory" -Value $OperationsDefaults.gameDirectory
    Add-MissingConfigProperty -Target $Config.operations -Name "gameLauncher" -Value $OperationsDefaults.gameLauncher
    Add-MissingConfigProperty -Target $Config.operations -Name "windrosePlusLauncher" -Value $OperationsDefaults.windrosePlusLauncher
    Add-MissingConfigProperty -Target $Config.operations -Name "steamCmdPath" -Value $OperationsDefaults.steamCmdPath
    Add-MissingConfigProperty -Target $Config.operations -Name "steamAppId" -Value $OperationsDefaults.steamAppId
    Add-MissingConfigProperty -Target $Config.operations -Name "gameProcessNames" -Value $OperationsDefaults.gameProcessNames
    Add-MissingConfigProperty -Target $Config.operations -Name "windrosePlusProcessNames" -Value $OperationsDefaults.windrosePlusProcessNames

    if (-not ($Config.operations.PSObject.Properties.Name -contains "watchdog")) {
        $Config.operations | Add-Member -MemberType NoteProperty -Name "watchdog" -Value ([pscustomobject]$OperationsDefaults.watchdog)
        return
    }

    if ($null -eq $Config.operations.watchdog) {
        $Config.operations.watchdog = [pscustomobject]$OperationsDefaults.watchdog
        return
    }

    Add-MissingConfigProperty -Target $Config.operations.watchdog -Name "enabled" -Value $OperationsDefaults.watchdog.enabled
    Add-MissingConfigProperty -Target $Config.operations.watchdog -Name "intervalSeconds" -Value $OperationsDefaults.watchdog.intervalSeconds
}

function Get-NormalizedFullPath {
    param([string]$Path)

    return [System.IO.Path]::GetFullPath($Path).TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar)
}

function Test-PathIsSameOrInside {
    param(
        [string]$Candidate,
        [string]$Container
    )

    $candidatePath = Get-NormalizedFullPath -Path $Candidate
    $containerPath = Get-NormalizedFullPath -Path $Container

    if ([string]::Equals($candidatePath, $containerPath, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }

    return $candidatePath.StartsWith(
        $containerPath + [System.IO.Path]::DirectorySeparatorChar,
        [System.StringComparison]::OrdinalIgnoreCase)
}

function Test-PathHasReparsePoint {
    param([string]$Path)

    $directory = [System.IO.DirectoryInfo]::new((Get-NormalizedFullPath -Path $Path))
    while ($null -ne $directory) {
        if ($directory.Exists -and (($directory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)) {
            return $true
        }

        $directory = $directory.Parent
    }

    return $false
}

function Copy-DirectoryContents {
    param(
        [string]$Source,
        [string]$Destination,
        [string[]]$ExcludeNames = @(),
        [switch]$ApplyExclusions
    )

    Ensure-Directory -Path $Destination

    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        if ($ApplyExclusions -and ($ExcludeNames -contains $item.Name)) {
            continue
        }

        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to copy reparse point '$($item.FullName)'."
        }

        $target = Join-Path $Destination $item.Name
        if ($item.PSIsContainer) {
            Copy-DirectoryContents -Source $item.FullName -Destination $target
        } else {
            [System.IO.File]::Copy($item.FullName, $target, $true)
        }
    }
}

function Ensure-WrsmModRegistry {
    param(
        [Parameter(Mandatory = $true)][string]$ModsDirectory,
        [Parameter(Mandatory = $true)][string]$ModName
    )

    Ensure-Directory -Path $ModsDirectory
    $registryPath = Join-Path $ModsDirectory "mods_registry.json"
    $registered = @()

    if (Test-Path -LiteralPath $registryPath -PathType Leaf) {
        try {
            $data = Get-Content -Raw -LiteralPath $registryPath | ConvertFrom-Json
            if ($data -is [System.Array]) {
                $registered = @($data | ForEach-Object { [string]$_ })
            }
        } catch {
            Write-Warning "Could not read $registryPath. Recreating it with WRSM registered."
        }
    }

    if ($registered -notcontains $ModName) {
        $registered = @($registered + $ModName)
        $json = ConvertTo-Json -InputObject @($registered) -Depth 4
        [System.IO.File]::WriteAllText($registryPath, $json, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Registered WindrosePlus mod '$ModName' in $registryPath"
    }
}

if ($Port -lt 0 -or $Port -gt 65535) {
    throw "Port must be between 1 and 65535, or 0 for automatic selection."
}

$resolvedGameDir = Resolve-GameDir -InputDir $GameDir
$windrosePlusDir = Join-Path $resolvedGameDir "R5\Binaries\Win64\ue4ss\Mods\WindrosePlus"
$modsDir = Join-Path $windrosePlusDir "Mods"
$pluginTarget = Join-Path $modsDir "wrsm"
$serverTarget = Join-Path $resolvedGameDir "wrsm"
$configPath = Join-Path $serverTarget "wrsm.json"
$windrosePlusConfigPath = Join-Path $resolvedGameDir "windrose_plus.json"
$pluginSource = Join-Path $PSScriptRoot "..\plugin\wrsm"
$packageServerSource = Join-Path $PSScriptRoot ".."
$defaultServerSource = Join-Path $PSScriptRoot "..\src\WRSM.Server\bin\Release\net8.0\win-x64\publish"
$operationsDefaults = New-WrsmOperationsConfigDefaults -GameDirectory $resolvedGameDir

if ([string]::IsNullOrWhiteSpace($ServerSource) -and
    (Test-Path -LiteralPath (Join-Path $packageServerSource "WRSM.Server.exe") -PathType Leaf)) {
    $ServerSource = (Resolve-Path -LiteralPath $packageServerSource).Path
} elseif ([string]::IsNullOrWhiteSpace($ServerSource) -and
    (Test-Path -LiteralPath $defaultServerSource -PathType Container)) {
    $ServerSource = $defaultServerSource
}

if ($Port -eq 0 -and (Test-Path -LiteralPath $configPath -PathType Leaf)) {
    try {
        $preservedConfig = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
        $preservedPort = [int]$preservedConfig.server.port
        if ($preservedPort -ge 1 -and $preservedPort -le 65535) {
            $Port = $preservedPort
        }
    } catch {
        Write-Warning "Could not read existing WRSM port from $configPath. A new port will be chosen if config creation is needed."
    }
}

if ($Port -eq 0) {
    $Port = New-WrsmPort
}

if (-not (Test-Path -LiteralPath $windrosePlusDir -PathType Container)) {
    throw "WindrosePlus was not found at '$windrosePlusDir'. Install WindrosePlus before WRSM."
}

if (-not (Test-Path -LiteralPath $pluginSource -PathType Container)) {
    throw "WRSM plugin source was not found at '$pluginSource'. Run this installer from the WRSM repository layout."
}

$windrosePlusRconPassword = ""
if (Test-Path -LiteralPath $windrosePlusConfigPath -PathType Leaf) {
    try {
        $windrosePlusConfig = Get-Content -Raw -LiteralPath $windrosePlusConfigPath | ConvertFrom-Json
        if ($windrosePlusConfig.rcon -and $windrosePlusConfig.rcon.password -and $windrosePlusConfig.rcon.password -ne "changeme") {
            $windrosePlusRconPassword = [string]$windrosePlusConfig.rcon.password
        }
    } catch {
        Write-Warning "Could not read WindrosePlus RCON password from $windrosePlusConfigPath. WRSM will still install, but console actions may need wrsm.json updated manually."
    }
}

Ensure-Directory -Path $pluginTarget
Ensure-Directory -Path $serverTarget

Copy-DirectoryContents -Source $pluginSource -Destination $pluginTarget
Ensure-WrsmModRegistry -ModsDirectory $modsDir -ModName "wrsm"

if (-not [string]::IsNullOrWhiteSpace($ServerSource)) {
    if (-not (Test-Path -LiteralPath $ServerSource -PathType Container)) {
        throw "ServerSource '$ServerSource' does not exist. Pass a published WRSM server directory or omit -ServerSource."
    }

    if ((Test-PathIsSameOrInside -Candidate $serverTarget -Container $ServerSource) -or
        (Test-PathIsSameOrInside -Candidate $ServerSource -Container $serverTarget)) {
        throw "ServerSource '$ServerSource' must be outside the WRSM install directory '$serverTarget'."
    }

    if ((Test-PathHasReparsePoint -Path $ServerSource) -or (Test-PathHasReparsePoint -Path $serverTarget)) {
        throw "ServerSource '$ServerSource' and WRSM install directory '$serverTarget' must not use symlinks or junctions."
    }

    Copy-DirectoryContents -Source $ServerSource -Destination $serverTarget -ExcludeNames @("wrsm.json", "wrsm_data") -ApplyExclusions
    Write-Host "Installed WRSM server files from $ServerSource to $serverTarget"
} else {
    Write-Warning "Only plugin/config directories were prepared. Publish or copy WRSM server files into $serverTarget before starting WRSM."
}

if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
    $config = [ordered]@{
        server = [ordered]@{
            port = $Port
            bindAddress = "127.0.0.1"
        }
        auth = [ordered]@{
            enabled = $false
        }
        windrosePlus = [ordered]@{
            baseUrl = "http://localhost:8780"
            rconPassword = $windrosePlusRconPassword
        }
        operations = $operationsDefaults
    }

    $config | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $configPath -Encoding UTF8
    Write-Host "Created $configPath"
} else {
    Write-Host "Preserved existing $configPath"
    try {
        $existingConfig = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
        $beforeConfigJson = $existingConfig | ConvertTo-Json -Depth 20

        if (-not $existingConfig.auth) {
            $existingConfig | Add-Member -MemberType NoteProperty -Name "auth" -Value ([pscustomobject]@{})
        }
        Add-MissingConfigProperty -Target $existingConfig.auth -Name "enabled" -Value $false
        Ensure-WrsmOperationsConfig -Config $existingConfig -OperationsDefaults $operationsDefaults

        if ($windrosePlusRconPassword) {
            if (-not $existingConfig.windrosePlus) {
                $existingConfig | Add-Member -MemberType NoteProperty -Name "windrosePlus" -Value ([pscustomobject]@{})
            }
            if (-not ($existingConfig.windrosePlus.PSObject.Properties.Name -contains "rconPassword")) {
                $existingConfig.windrosePlus | Add-Member -MemberType NoteProperty -Name "rconPassword" -Value ""
            }
            if ([string]::IsNullOrWhiteSpace([string]$existingConfig.windrosePlus.rconPassword)) {
                $existingConfig.windrosePlus.rconPassword = $windrosePlusRconPassword
                Write-Host "Updated WRSM config with WindrosePlus RCON password from $windrosePlusConfigPath"
            }
        }

        $afterConfigJson = $existingConfig | ConvertTo-Json -Depth 20
        if ($beforeConfigJson -ne $afterConfigJson) {
            $existingConfig | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $configPath -Encoding UTF8
        }
    } catch {
        Write-Warning "Could not update $configPath with WRSM operations defaults. Admin operations or console actions may need wrsm.json updated manually."
    }
}

Write-Host "Installed WRSM plugin to $pluginTarget"
Write-Host "WRSM URL: http://127.0.0.1:$Port/wrsm/"
Write-Host "No WRSM login is required by default. Open the URL on this Windows host and use Servers to select, adopt, or install a server."
