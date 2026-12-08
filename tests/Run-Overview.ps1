#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][string]$World,
    [ValidateSet(16384,32768)][int]$Radius = 16384,
    [ValidateRange(0,32768)][int]$CenterColumns = 0,
    [ValidateRange(1,32768)][int]$WestColumns,
    [int[]]$Area,
    [ValidateRange(0,32768)][int]$CameraOffsetX = 0,
    [ValidateRange(1,1000000)][int]$CameraAltitude,
    [string]$ReferenceSave,
    [ValidateRange(5,600)][int]$MeasureSeconds = 60,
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
$null = New-Item -ItemType Directory -Path $runDir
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
dotnet $audit $check $referencePath $columns @bounds 2>&1 | Tee-Object -FilePath $saveReport
if ($LASTEXITCODE -ne 0) { throw 'Native save check failed before launch.' }
$header = Get-Content -LiteralPath $saveReport -Raw
if ($header -notmatch '\bworld=(\S+)') { throw 'Missing world identifier in the native save check.' }
$worldId = $Matches[1]
$variables = @{
    TERRAVISTA_TEST_RADIUS=$Radius; TERRAVISTA_TEST_COLUMNS=$columns; TERRAVISTA_TEST_WEST=$west
    TERRAVISTA_TEST_WORLD_ID=$worldId; TERRAVISTA_TEST_OFFSET_X=$CameraOffsetX
    TERRAVISTA_TEST_MINUTES=$TimeoutMinutes; TERRAVISTA_TEST_SECONDS=$MeasureSeconds
    TERRAVISTA_OVERVIEW_OUTPUT=$runDir
}
if ($CameraOffsetX -and !$Area) { throw 'A horizontal camera offset requires an explicit sample area.' }
if ($CameraAltitude) { $variables.TERRAVISTA_TEST_ALTITUDE=$CameraAltitude }
if ($Area) { $variables.TERRAVISTA_TEST_X=$Area[0]; $variables.TERRAVISTA_TEST_Z=$Area[1] }
& (Join-Path $PSScriptRoot 'Invoke-Probe.ps1') -ProfilePath $profilePath -GameDir $gameDir -RunnerPath $runnerPath `
    -RunDir $runDir -World $World -Variables $variables -TimeoutMinutes $TimeoutMinutes
if (!(Test-Path -LiteralPath (Join-Path $runDir 'overview.png'))) { throw 'Missing high-altitude screenshot.' }
$cacheRoot = Join-Path $profilePath '.TerraVista'
# Compare observations to the save actually played. Plants, snow and other
# native blocks can change between a pre-launch snapshot and save-and-quit.
$postflight=Join-Path $runDir 'native-cache.txt'
dotnet $audit $check $savePath $columns @bounds $cacheRoot (Join-Path $runDir 'rendered-positions.csv') 2>&1 | Tee-Object -FilePath $postflight
if ($LASTEXITCODE -ne 0 -or (Get-Content -LiteralPath $postflight -Raw) -notmatch ('\bworld='+[regex]::Escape($worldId)+'\b')) {
    $resultPath=Join-Path $runDir 'result.txt'
    $render=(Get-Content -LiteralPath $resultPath -Raw).Trim()
    Set-Content -LiteralPath $resultPath -Value "FAIL native-cache audit (see native-cache.txt)`n$render"
    throw 'The rendered cache did not match the independently decoded game save.'
}
