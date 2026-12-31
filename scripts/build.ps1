# PowerShell 7 x64. Local build by default, -Restore explicitly enables NuGet restore.
[CmdletBinding()]
param([string]$MSBuild, [switch]$Restore, [switch]$RebuildEngine, [string]$Python='python.exe')
. (Join-Path $PSScriptRoot 'environment.ps1')

if (!$MSBuild) {
    $vswhere=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $MSBuild=& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' | Select-Object -First 1
    }
}
if (!$MSBuild -or !(Test-Path -LiteralPath $MSBuild -PathType Leaf)) {throw 'Pass -MSBuild with the full path of x64 MSBuild.exe.'}
$publish=Join-Path $root 'app'
$manifest=Join-Path $root 'core\Cargo.toml'
$project=Join-Path $root 'src\TimeCraft.csproj'
$gnu=Join-Path $rust 'bin'
$engine=Join-Path $publish 'engine\camconst.json'
$decoder=Join-Path $publish 'codecs\Yaiv.Native.dll'
if (!(Test-Path -LiteralPath $engine) -or !(Test-Path -LiteralPath $decoder) -or !(Test-TimeCraftRust)) {
    throw "Check $rust and the local engines with scripts\prepare.ps1 first."
}
if ((Get-FileHash -LiteralPath $decoder).Hash -ne 'aaf32b82756ed6b65d0d7d1b6da66de16160713a60ae135ce875e8654cee8a8b') {
    throw 'Unexpected TimeCraft image decoder version.'
}
"Rust toolchain: $rust"
"MinGW toolchain: $ucrt"
if ($RebuildEngine) {
    & $Python -B (Join-Path $PSScriptRoot 'rtengine.py') --deploy
    if ($LASTEXITCODE) {throw 'rtengine build failed.'}
}
if (!(Test-Path -LiteralPath (Join-Path $publish 'native\timecraft-rt.dll'))) {
    throw 'Prepare with rtengine.py --download, then build.ps1 -RebuildEngine.'
}
$previousRustc,$previousRustdoc,$previousFlags=$env:RUSTC,$env:RUSTDOC,$env:RUSTFLAGS
try {
    $env:RUSTC="$gnu\rustc.exe"
    $env:RUSTDOC="$gnu\rustdoc.exe"
    $env:RUSTFLAGS='-C linker=rust-lld.exe -C linker-flavor=ld.lld -C link-self-contained=yes'
    & "$gnu\cargo.exe" test --locked --offline --manifest-path $manifest
    if ($LASTEXITCODE) { throw 'Rust tests failed.' }
    & "$gnu\cargo.exe" build --locked --offline --release --manifest-path $manifest
    if ($LASTEXITCODE) { throw 'Rust build failed.' }
} finally {
    $env:RUSTC,$env:RUSTDOC,$env:RUSTFLAGS=$previousRustc,$previousRustdoc,$previousFlags
}
& (Join-Path $PSScriptRoot 'build-gpu.ps1')
if ($Restore -or !(Test-Path -LiteralPath (Join-Path $cache 'build\obj\TimeCraft\project.assets.json'))) {
    if (!$Restore) { throw 'NuGet assets missing. Run build.ps1 -Restore once.' }
    dotnet restore $project -p:Platform=x64 --locked-mode --source https://api.nuget.org/v3/index.json --verbosity minimal
    if ($LASTEXITCODE) { throw 'NuGet restore failed.' }
}
& $MSBuild $project -t:Publish -p:Configuration=Release -p:Platform=x64 -p:UseSharedCompilation=false "-p:PublishDir=$publish" -nologo -v:minimal -nr:false
if ($LASTEXITCODE) { throw 'WinUI build failed.' }

# Unpackaged WinUI needs compiled resources alongside the executable.
$outdir=Join-Path $cache 'build\bin\TimeCraft\x64\Release\net9.0-windows10.0.19041.0\win-x64'
foreach ($file in @('TimeCraft.pri','MainWindow.xbf','App.xbf')) {
    Copy-Item -LiteralPath (Join-Path $outdir $file) -Destination $publish -Force
}
Copy-Item -LiteralPath (Join-Path $cache 'build\rust\release\timecraft-core.exe') -Destination $publish -Force
Copy-Item -LiteralPath (Join-Path $cache 'build\rust\release\timecraft_timeline.dll') -Destination $publish -Force
Get-Item -LiteralPath (Join-Path $publish 'TimeCraft.exe') | Select-Object FullName,LastWriteTime
