#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidateSet('Walk','Overview','Flight')][string]$Route,
    [Parameter(Mandatory)][string]$OutputRoot,
    [Parameter(Mandatory)][string]$VSRun,
    [string]$GamePath=$env:VINTAGE_STORY,
    [string]$Save,
    [string]$CacheRoot,
    [Nullable[int]]$Seed,
    [int[]]$FlightStart,
    [switch]$StreamingFlight,
    [switch]$RetreatFlight,
    [Nullable[double]]$FlightHeading,
    [ValidateRange(1,1000000)][int]$CameraAltitude,
    [ValidateRange(20,600)][int]$Seconds=60,
    [ValidateRange(1,1440)][int]$TimeoutMinutes=15,
    [ValidateSet(16384,32768)][int]$Radius=32768,
    [ValidateRange(1,3)][int]$Shadows=1,
    [ValidateRange(0,2)][int]$CloudMode=0,
    [ValidateRange(32,1024)][int]$NativeDistance=128,
    [ValidateRange(1,512)][int]$GeometryBudgetMiB,
    [ValidateRange(0,3)][int]$SsaoQuality=0,
    [switch]$RequireStable60,
    [switch]$MaterialAudit,
    [switch]$CaptureTransitions,
    [switch]$TemporalAudit,
    [switch]$LightingAudit,
    [string]$ModPackage
)
$ErrorActionPreference='Stop'
if ($RetreatFlight) { $StreamingFlight=$true }
if ($GeometryBudgetMiB -and $Route -eq 'Overview') { throw '-GeometryBudgetMiB applies to the motion probe.' }
if ($null -ne $FlightHeading -and $Route -ne 'Flight') { throw '-FlightHeading applies only to Flight.' }
if ($null -ne $Seed -and $Route -ne 'Walk') { throw '-Seed applies only to a fresh Walk world.' }
if ($LightingAudit -and $Route -eq 'Overview') { throw '-LightingAudit applies to Flight or Walk.' }
if ($CloudMode -and $Route -eq 'Overview') { throw '-CloudMode applies to Flight or Walk.' }
if($StreamingFlight -and ($Route -ne 'Flight' -or !$FlightStart)) { throw 'StreamingFlight requires Flight and an explicit dry FlightStart.' }
if (($Route -eq 'Walk' -and ($Save -or $CacheRoot)) -or ($Route -ne 'Walk' -and !$Save)) {
    throw 'Walk creates a new survival world. Flight and Overview require -Save.'
}
if (($Route -eq 'Flight' -and !$CacheRoot) -or ($Route -ne 'Flight' -and $FlightStart) -or
    ($FlightStart -and $FlightStart.Count -ne 3)) { throw 'Flight requires -CacheRoot and accepts optional absolute -FlightStart X,Y,Z.' }
if ($CameraAltitude -and $Route -ne 'Overview') { throw '-CameraAltitude applies to the Overview route.' }
$game=(Get-Item -LiteralPath $GamePath).FullName
$runner=(Get-Item -LiteralPath $VSRun).FullName
$root=[IO.Path]::GetFullPath($OutputRoot)
$directory=Join-Path $root ("$Route-" + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
foreach ($folder in 'Mods','ModConfig','Saves') { [void][IO.Directory]::CreateDirectory((Join-Path $directory $folder)) }
$repository=(Get-Item -LiteralPath "$PSScriptRoot/..").FullName
if(!$ModPackage) {
    dotnet build "$repository/TerraVista.csproj" -c Release "-p:GamePath=$game" -v:q --nologo
    if ($LASTEXITCODE) { throw 'Mod build failed.' }
    $ModPackage="$repository/artifacts/terravista_1.0.0-rc.1.zip"
}
Copy-Item -LiteralPath $ModPackage -Destination "$directory/Mods/terravista_1.0.0-rc.1.zip"
$settings=@{
    intSettings=@{viewDistance=$NativeDistance;vsyncMode=0;maxFPS=250;ssaoQuality=$SsaoQuality;shadowMapQuality=$Shadows
        cloudRenderMode=$CloudMode;fieldOfView=70;gameWindowMode=0;screenWidth=1920;screenHeight=1080}
    boolSettings=@{allowSSBOs=$true;wavyWater=$true;wavingStuff=$true;smoothShadows=$true;skipNvidiaProfileCheck=$true}
    floatSettings=@{ssaa=1.0}
}
$settings | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$directory/clientsettings.json"
@{HorizonDistanceBlocks=$Radius;FullWorldLoad=($Route -eq 'Overview');UseServerAssistance=$true;PreloadDistanceBlocks=4096} |
    ConvertTo-Json | Set-Content -LiteralPath "$directory/ModConfig/terravista.json"
@{EnableWorldgenAssistance=$true;GenerateMissingColumns=($Route -eq 'Walk' -or $StreamingFlight);MaxDistanceBlocks=$Radius;ConcurrentColumns=2} |
    ConvertTo-Json | Set-Content -LiteralPath "$directory/ModConfig/terravista-server.json"
if ($Save) {
    dotnet build "$PSScriptRoot/GeometryChecks.csproj" -c Release "-p:GamePath=$game" -v:q --nologo
    if ($LASTEXITCODE) { throw 'Save checker build failed.' }
    $source=(Get-Item -LiteralPath $Save).FullName
    $cacheArgs=if ($CacheRoot) { (Get-Item -LiteralPath $CacheRoot).FullName }
    $snapshotArgs=@('--snapshot-route',$source,$directory)
    if ($cacheArgs) { $snapshotArgs+=$cacheArgs }
    dotnet "$PSScriptRoot/bin/Release/net10.0/GeometryChecks.dll" @snapshotArgs | Tee-Object -FilePath "$directory/input.txt"
    if ($LASTEXITCODE) { throw 'Could not snapshot the specified world and its LOD cache.' }
}
if ($Route -eq 'Overview') {
    $reference=Join-Path $directory 'reference.vcdbs'
    Copy-Item -LiteralPath "$directory/Saves/route.vcdbs" -Destination $reference
    $cameraArgs=@{}
    if ($CameraAltitude) { $cameraArgs.CameraAltitude=$CameraAltitude }
    & "$PSScriptRoot/Run-Overview.ps1" @cameraArgs -Profile $directory -World route -ReferenceSave $reference -GamePath $game `
        -VSRun $runner -Radius $Radius -MeasureSeconds $Seconds -TimeoutMinutes $TimeoutMinutes
    $results=(Get-ChildItem -LiteralPath "$directory/TerraVistaOverview" -Directory | Select-Object -First 1).FullName
} else {
    $variables=@{TERRAVISTA_MOTION_OUTPUT=$directory;TERRAVISTA_MOTION_ROUTE=$Route;TERRAVISTA_TEST_SECONDS=$Seconds}
    if ($null -ne $Seed) { $variables.TERRAVISTA_TEST_SEED=[string]$Seed }
    if($MaterialAudit) { $variables.TERRAVISTA_MATERIAL_AUDIT='1' }
    if($CaptureTransitions) { $variables.TERRAVISTA_CAPTURE_TRANSITIONS='1' }
    if($StreamingFlight) { $variables.TERRAVISTA_STREAMING_FLIGHT='1' }
    if($RetreatFlight) { $variables.TERRAVISTA_RETREAT_FLIGHT='1' }
    if($GeometryBudgetMiB) { $variables.TERRAVISTA_TEST_GEOMETRY_MIB=[string]$GeometryBudgetMiB }
    if($null -ne $FlightHeading) { $variables.TERRAVISTA_FLIGHT_HEADING=$FlightHeading.ToString([Globalization.CultureInfo]::InvariantCulture) }
    if($TemporalAudit) { $variables.TERRAVISTA_TEMPORAL_AUDIT='1' }
    if($LightingAudit) { $variables.TERRAVISTA_LIGHTING_AUDIT='1' }
    if ($FlightStart) { $variables.TERRAVISTA_FLIGHT_START=$FlightStart -join ',' }
    & "$PSScriptRoot/Invoke-Probe.ps1" -ProfilePath $directory -GameDir $game -RunnerPath $runner -World route `
        -RunDir $directory -Variables $variables -TimeoutMinutes $TimeoutMinutes
    if ($null -ne $Seed) {
        $seedRecord=Get-Content -LiteralPath "$directory/world-seed.txt" -Raw
        if ($seedRecord -notmatch "(?:^| )generation_seed=$Seed(?: |$)" -or
            $seedRecord -notmatch 'new_world=True explicit_seed=True') {
            throw "The server did not confirm the requested fresh-world generation seed. See $directory/world-seed.txt"
        }
    }
    $results=$directory
}
if ($RetreatFlight) {
    $retreatResult=Get-Content -LiteralPath "$results/result.txt" -Raw
    if ($retreatResult -notmatch '(?:^|\s)missing_pixels=0(?:\s|$)') {
        throw "Retreat flight contained missing terrain pixels or lacked coverage evidence. See $results/retreat-pixels.csv"
    }
}
$timings=Import-Csv -LiteralPath "$results/timings.csv"
$timings | Format-Table phase,frames,avg_fps,p95_ms,p99_ms,max_ms,over_16_67ms,all_frames_60fps | Out-Host
if ($RequireStable60 -and ($timings | Where-Object { $_.phase -ne 'joining' -and $_.all_frames_60fps -ne 'True' })) {
    throw "A measured gameplay frame exceeded the 60 FPS budget. See $results/timings.csv"
}
