$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$cache = Join-Path $root '.cache'

# Match rtengine.py. An explicit selection must never trigger a local reinstall.
$devTools = Join-Path (Split-Path -Parent $root) 'DevTools'
if ($env:TIMECRAFT_DEVTOOLS) {
    if (![IO.Path]::IsPathFullyQualified($env:TIMECRAFT_DEVTOOLS)) {
        throw 'TIMECRAFT_DEVTOOLS must be an absolute directory.'
    }
    $devTools = [IO.Path]::GetFullPath($env:TIMECRAFT_DEVTOOLS)
}
$rust = Join-Path $devTools 'Rust\1.88.0-x86_64-pc-windows-gnu'
$ucrt = Join-Path $devTools 'MinGW\16.2.0\ucrt64'
$sharedRust = $env:TIMECRAFT_DEVTOOLS -or (Test-Path -LiteralPath $rust) -or
    (Test-Path -LiteralPath (Join-Path $devTools 'Manifests\Rust-1.88.0.sha256'))
$sharedUcrt = $env:TIMECRAFT_DEVTOOLS -or (Test-Path -LiteralPath $ucrt) -or
    (Test-Path -LiteralPath (Join-Path $devTools 'Manifests\MinGW-16.2.0.sha256'))
if (!$sharedRust) { $rust = Join-Path $cache 'tools\rust' }
if (!$sharedUcrt) { $ucrt = Join-Path $cache 'native\ucrt64' }

function Test-TimeCraftRust {
    $target = Join-Path $rust 'lib\rustlib\x86_64-pc-windows-gnu'
    foreach ($file in @("$rust\bin\rustc.exe","$rust\bin\cargo.exe","$rust\bin\rustdoc.exe","$target\bin\rust-lld.exe")) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { return $false }
    }
    if (!(Test-Path -LiteralPath "$target\lib\self-contained" -PathType Container)) { return $false }
    $version = & "$rust\bin\rustc.exe" -Vv
    if ($LASTEXITCODE -or $version -notcontains 'host: x86_64-pc-windows-gnu' -or
        $version -notcontains 'release: 1.88.0') { return $false }
    $cargoVersion = & "$rust\bin\cargo.exe" --version
    return (!$LASTEXITCODE -and $cargoVersion -like 'cargo 1.88.0 *')
}

$env:DOTNET_CLI_HOME = Join-Path $cache 'dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_PACKAGES = Join-Path $cache 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cache 'http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $cache 'plugins'
$env:NUGET_SCRATCH = Join-Path $cache 'scratches'
$env:CARGO_HOME = Join-Path $cache 'cargo'
$env:CARGO_INCREMENTAL = '0'
$env:CARGO_TARGET_DIR = Join-Path $cache 'build\rust'
$env:TEMP = $env:TMP = Join-Path $cache 'temp'
[void][IO.Directory]::CreateDirectory($env:TEMP)
$env:MSBUILDDISABLENODEREUSE = '1'
