#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][string]$World,
    [ValidateSet(16384,32768)][int]$Radius = 16384,
    [ValidateRange(9,781)][int]$CenterColumns = 781,
    [ValidateRange(9,779)][int]$WestColumns,
    [int[]]$Area,
    [ValidateRange(0,32768)][int]$CameraOffsetX = 0,
    [string]$ReferenceSave,
    [ValidateRange(1,1440)][int]$TimeoutMinutes = 120,
    [string]$GamePath = $env:VINTAGE_STORY,
    [string]$VSRun = (Join-Path $PSScriptRoot '../../MVL/VSRun/bin/Release/net11.0/VSRun.dll')
)
$ErrorActionPreference = 'Stop'
$profilePath = (Get-Item -LiteralPath $Profile).FullName
$gameDir = (Get-Item -LiteralPath $GamePath).FullName
$runnerPath = (Get-Item -LiteralPath $VSRun).FullName
$savePath = Join-Path $profilePath "Saves/$World.vcdbs"
if (!(Test-Path -LiteralPath $savePath -PathType Leaf)) { throw "Missing test save $savePath" }
$referencePath = if ($ReferenceSave) { (Get-Item -LiteralPath $ReferenceSave).FullName } else { $savePath }
$runDir = Join-Path $profilePath ("TerraVistaOverview/" + [DateTime]::Now.ToString("yyyyMMdd-HHmmss-fff"))
$mods = Join-Path $runDir 'Mods'
$probe = Join-Path $mods 'OverviewProbe'
$null = New-Item -ItemType Directory -Path $probe
$checks = Join-Path $PSScriptRoot 'GeometryChecks.csproj'
dotnet build $checks -c Release "-p:GamePath=$gameDir" -v:q --nologo
if ($LASTEXITCODE -ne 0) { throw 'Could not build the native save checker.' }
$audit = Join-Path $PSScriptRoot 'bin/Release/net10.0/GeometryChecks.dll'
$west = $PSBoundParameters.ContainsKey('WestColumns')
if ($PSBoundParameters.ContainsKey('Area') -and
    ($Area.Count -ne 3 -or $west -or $PSBoundParameters.ContainsKey('CenterColumns'))) {
    throw 'Use -Area X,Z,Width on its own to select a square in an existing save.'
}
$check = if ($west) { '--check-west' } else { '--check-save' }
$columns = if ($west) { $WestColumns } else { $CenterColumns }
$bounds = @()
if ($Area) {
    $check = '--check-area'
    $columns = $Area[2]
    $bounds = $Area[0..1]
}
$saveReport = Join-Path $runDir 'native-save.txt'
dotnet $audit $check $referencePath $columns @bounds | Tee-Object -FilePath $saveReport
if ($LASTEXITCODE -ne 0) { throw 'Native save check failed before launch.' }
$header = Get-Content -LiteralPath $saveReport -Raw
if ($header -notmatch '\bworld=(\S+)') { throw 'Missing world identifier in the native save check.' }
$worldId = $Matches[1]
dotnet build (Join-Path $PSScriptRoot 'OverviewProbe/OverviewProbe.csproj') -c Release "-p:GamePath=$gameDir" -v:q --nologo
if ($LASTEXITCODE -ne 0) { throw 'Could not build the overview test mod.' }
$probeBuild = Join-Path $PSScriptRoot 'OverviewProbe/bin/Release/net10.0'
foreach ($name in 'OverviewProbe.dll','modinfo.json') { Copy-Item -LiteralPath (Join-Path $probeBuild $name) -Destination $probe }

# VSRun targets its own .NET version and the graphical client also uses WindowsDesktop.
$runnerConfig = Get-Content -LiteralPath ([IO.Path]::ChangeExtension($runnerPath,'runtimeconfig.json')) -Raw | ConvertFrom-Json
$gameConfig = Get-Content -LiteralPath (Join-Path $gameDir 'Vintagestory.runtimeconfig.json') -Raw | ConvertFrom-Json
$runtime = $runnerConfig.runtimeOptions
$core = @($runtime.framework) + @($runtime.frameworks) | Where-Object name -eq 'Microsoft.NETCore.App' | Select-Object -First 1
$gameConfig.runtimeOptions.tfm = $runtime.tfm
foreach ($framework in $gameConfig.runtimeOptions.frameworks) { $framework.version = $core.version }
$configPath = Join-Path $runDir 'desktop.runtimeconfig.json'
$gameConfig | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $configPath

$start = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application).Source)
$start.WorkingDirectory = $gameDir
$start.UseShellExecute = $false
$start.WindowStyle = 'Hidden'
$start.RedirectStandardOutput = $start.RedirectStandardError = $true
$start.Environment['DOTNET_STARTUP_HOOKS'] = $runnerPath
$start.Environment['VINTAGE_STORY_PATH'] = $gameDir
$start.Environment['TERRAVISTA_TEST_RADIUS'] = [string]$Radius
$start.Environment['TERRAVISTA_TEST_COLUMNS'] = [string]$columns
$start.Environment['TERRAVISTA_TEST_WEST'] = [string]$west
$start.Environment['TERRAVISTA_TEST_WORLD_ID'] = $worldId
if ($CameraOffsetX -and !$Area) { throw 'A horizontal camera offset requires an explicit sample area.' }
$start.Environment['TERRAVISTA_TEST_OFFSET_X'] = [string]$CameraOffsetX
if ($Area) {
    $start.Environment['TERRAVISTA_TEST_X'] = [string]$Area[0]
    $start.Environment['TERRAVISTA_TEST_Z'] = [string]$Area[1]
} else {
    [void]$start.Environment.Remove('TERRAVISTA_TEST_X')
    [void]$start.Environment.Remove('TERRAVISTA_TEST_Z')
}
$start.Environment['TERRAVISTA_TEST_MINUTES'] = [string]$TimeoutMinutes
$start.Environment['TERRAVISTA_OVERVIEW_OUTPUT'] = $runDir
$start.Environment['RUN_CONFIG'] = @{
    VintageStoryPath=$gameDir
    VintageStoryDataPath=$profilePath
    AssemblyPath='Vintagestory.dll'
    ExecutableType='StartGame'
    Account=@{ PlayerName='TerraVistaTest'; Offline=$true }
} | ConvertTo-Json -Compress -Depth 3
foreach ($arg in 'exec','--runtimeconfig',$configPath,'--depsfile',(Join-Path $gameDir 'Vintagestory.deps.json'),
    $runnerPath,'--dataPath',$profilePath,'--addModPath',$mods,'--openWorld',$World) { $start.ArgumentList.Add($arg) }

$log = [IO.File]::Open((Join-Path $runDir 'client.log'), 'CreateNew', 'Write', 'Read')
$errors = [IO.File]::Open((Join-Path $runDir 'client-errors.log'), 'CreateNew', 'Write', 'Read')
$game = [Diagnostics.Process]::new()
$game.StartInfo = $start
$result = Join-Path $runDir 'result.txt'
try {
    [void]$game.Start()
    $stdout = $game.StandardOutput.BaseStream.CopyToAsync($log)
    $stderr = $game.StandardError.BaseStream.CopyToAsync($errors)
    Write-Output "MVL overview test at $runDir"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$game.HasExited -and !(Test-Path -LiteralPath $result) -and $clock.Elapsed.TotalMinutes -lt ($TimeoutMinutes+2)) {
        Start-Sleep -Milliseconds 500
    }
    if (!(Test-Path -LiteralPath $result)) { throw "Overview test ended without a measurement. See $runDir" }
    $report = (Get-Content -LiteralPath $result -Raw).Trim()
    if (!$report.StartsWith('PASS ')) { throw $report }
    if (!(Test-Path -LiteralPath (Join-Path $runDir 'overview.png'))) { throw 'Missing high-altitude screenshot.' }
    Write-Output $report
} finally {
    if ($stdout) {
        if (!$game.WaitForExit(4000)) { [void]$game.CloseMainWindow() }
        if (!$game.WaitForExit(20000)) { $game.Kill(); $game.WaitForExit() }
        [void]$stdout.GetAwaiter().GetResult()
        [void]$stderr.GetAwaiter().GetResult()
    }
    $game.Dispose()
    $log.Dispose()
    $errors.Dispose()
}
$cacheRoot = Join-Path $profilePath 'Cache/TerraVista'
dotnet $audit $check $referencePath $columns @bounds $cacheRoot (Join-Path $runDir 'rendered-positions.csv') | Tee-Object -FilePath (Join-Path $runDir 'native-cache.txt')
if ($LASTEXITCODE -ne 0) { throw 'The rendered cache did not match the native save.' }
