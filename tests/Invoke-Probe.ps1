#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$ProfilePath,
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][string]$RunnerPath,
    [Parameter(Mandatory)][string]$RunDir,
    [Parameter(Mandatory)][string]$World,
    [Parameter(Mandatory)][hashtable]$Variables,
    [int]$TimeoutMinutes = 10
)
$ErrorActionPreference = 'Stop'
dotnet build (Join-Path $PSScriptRoot 'OverviewProbe/OverviewProbe.csproj') -c Release "-p:GamePath=$gameDir" -v:q --nologo
if ($LASTEXITCODE -ne 0) { throw 'Could not build the overview test mod.' }
$probeBuild = Join-Path $PSScriptRoot 'OverviewProbe/bin/Release/net10.0'
$mods = Join-Path $runDir 'ProbeMods'
$probe = Join-Path $mods 'OverviewProbe'
$null = New-Item -ItemType Directory -Path $probe
foreach ($name in 'OverviewProbe.dll','modinfo.json') { Copy-Item -LiteralPath (Join-Path $probeBuild $name) -Destination $probe }

# VSRun targets its own .NET version and the graphical client also uses WindowsDesktop.
$runnerConfig = Get-Content -LiteralPath ([IO.Path]::ChangeExtension($runnerPath,'runtimeconfig.json')) -Raw | ConvertFrom-Json
$gameConfig = Get-Content -LiteralPath (Join-Path $gameDir 'Vintagestory.runtimeconfig.json') -Raw | ConvertFrom-Json
$runtime = $runnerConfig.runtimeOptions
$core = @($runtime.framework) + @($runtime.frameworks) | Where-Object name -eq 'Microsoft.NETCore.App' | Select-Object -First 1
$gameCore = $gameConfig.runtimeOptions.frameworks | Where-Object name -eq 'Microsoft.NETCore.App' | Select-Object -First 1
if (([version]$core.version).Major -ne ([version]$gameCore.version).Major) {
    throw "The probe runner targets .NET $($core.version), but this game targets .NET $($gameCore.version). Supply a runner built for the game's runtime to keep GC and frame-time measurements comparable."
}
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
foreach ($key in @($start.Environment.Keys)) {
    if ($key.StartsWith('TERRAVISTA_')) { [void]$start.Environment.Remove($key) }
}
foreach ($key in $Variables.Keys) { $start.Environment[$key] = [string]$Variables[$key] }
$start.Environment['RUN_CONFIG'] = @{
    VintageStoryPath=$gameDir
    VintageStoryDataPath=$profilePath
    AssemblyPath='Vintagestory.dll'
    ExecutableType='StartGame'
    Account=@{ PlayerName='TerraVistaTest'; Offline=$true }
} | ConvertTo-Json -Compress -Depth 3
foreach ($arg in 'exec','--runtimeconfig',$configPath,'--depsfile',(Join-Path $gameDir 'Vintagestory.deps.json'),
    $runnerPath,'--dataPath',$profilePath,'--addModPath',$mods,'--playStyle','preset-surviveandbuild','--openWorld',$World) { $start.ArgumentList.Add($arg) }

$log = [IO.File]::Open((Join-Path $runDir 'client.log'), 'CreateNew', 'Write', 'Read')
$errors = [IO.File]::Open((Join-Path $runDir 'client-errors.log'), 'CreateNew', 'Write', 'Read')
$game = [Diagnostics.Process]::new()
$game.StartInfo = $start
$result = Join-Path $runDir 'result.txt'
try {
    [void]$game.Start()
    [IO.File]::WriteAllText((Join-Path $runDir 'process-id.txt'),[string]$game.Id)
    $stdout = $game.StandardOutput.BaseStream.CopyToAsync($log)
    $stderr = $game.StandardError.BaseStream.CopyToAsync($errors)
    Write-Output "Vintage Story benchmark at $runDir"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$game.HasExited -and !(Test-Path -LiteralPath $result) -and $clock.Elapsed.TotalMinutes -lt ($TimeoutMinutes+2)) {
        Start-Sleep -Milliseconds 500
    }
    if (!(Test-Path -LiteralPath $result)) { throw "Benchmark ended without a measurement. See $runDir" }
    $report = (Get-Content -LiteralPath $result -Raw).Trim()
    if ($report -eq 'complete') {
        foreach ($name in 'bench.txt','frames.csv','coverage.csv','surface.png') {
            if (!(Test-Path -LiteralPath (Join-Path $runDir $name))) { throw "Incomplete rotation capture. Missing $name in $runDir" }
        }
    } elseif (!$report.StartsWith('PASS ')) { throw "$report (see $runDir)" }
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
