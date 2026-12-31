#requires -Version 7.2
# Invoke with pwsh -NoProfile -File. All environment changes are process-local.
[CmdletBinding()]
param(
    [switch] $Offline,
    [switch] $Test,
    [switch] $CheckOnly,
    [ValidateRange(1, 12)] [int] $Jobs = 3
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw '需要 Windows x64 和 PowerShell 7.2 或更高版本。'
}
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$toolRoot = if ($env:AI_STUDIO_DEVTOOLS) { $env:AI_STUDIO_DEVTOOLS } else { Join-Path (Split-Path $project -Parent) 'DevTools' }
if (-not [IO.Path]::IsPathFullyQualified($toolRoot)) { throw 'AI_STUDIO_DEVTOOLS 应为绝对路径。' }
$toolRoot = (Resolve-Path -LiteralPath $toolRoot).Path
$rust = Join-Path $toolRoot 'Rust\1.101.0-x86_64-pc-windows-msvc'
$cargo = Join-Path $rust 'bin\cargo.exe'
$manifest = Join-Path $PSScriptRoot 'Cargo.toml'
$cacheRoot = Join-Path $project '.cache'
$cache = Join-Path $cacheRoot 'gpui-078'
$limit = 8000000000L

function Measure-PreviewCacheBytes([string] $Path) {
    if (-not [IO.Directory]::Exists($Path)) { return 0L }
    $options = [IO.EnumerationOptions]::new()
    $options.RecurseSubdirectories = $true
    $options.IgnoreInaccessible = $false
    $options.AttributesToSkip = [IO.FileAttributes]::ReparsePoint
    $sum = 0L
    foreach ($file in [IO.DirectoryInfo]::new($Path).EnumerateFiles('*', $options)) {
        $sum += $file.Length
    }
    return $sum
}

foreach ($item in @($cargo, "$rust\bin\rustc.exe", "$toolRoot\Scripts\Use-MSVC.ps1", "$toolRoot\Toolchains.json")) {
    if (-not [IO.File]::Exists($item)) { throw "缺少共享工具 $item" }
}
foreach ($dir in @($cacheRoot, $cache, "$cache\cargo", "$cache\target", "$cache\temp")) {
    if ((Test-Path -LiteralPath $dir) -and ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "缓存目录不能是联接或符号链接 $dir"
    }
}
$used = Measure-PreviewCacheBytes $cacheRoot
$own = Measure-PreviewCacheBytes $cache
$free = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($cacheRoot)).AvailableFreeSpace
$warm = Test-Path -LiteralPath "$cache\target\release\timecraft-gpui.exe" -PathType Leaf
$reserve = if ($CheckOnly) { 5000000L } elseif ($warm) { 160000000L } else { [Math]::Max(240000000L, 2950000000L - $own) }
Write-Output "项目开发缓存 $used / $limit B，原型 $own B，磁盘可用 $free B"
if ($used + $reserve -gt $limit -or $free -lt $reserve) { throw "可用空间不足，预计还需 $reserve B。没有删除旧缓存。" }

$env:CARGO_HOME = "$cache\cargo"
$env:CARGO_TARGET_DIR = "$cache\target"
$env:CARGO_INCREMENTAL = '0'
$env:TEMP = $env:TMP = "$cache\temp"
foreach ($dir in @($env:CARGO_HOME, $env:CARGO_TARGET_DIR, $env:TEMP)) { [void][IO.Directory]::CreateDirectory($dir) }
. "$toolRoot\Scripts\Use-MSVC.ps1" | Out-Null
$env:PATH = "$rust\bin;$env:PATH"
$env:RUSTC = "$rust\bin\rustc.exe"
$env:RUSTDOC = "$rust\bin\rustdoc.exe"
$env:GPUI_FXC_PATH = (Get-Command fxc.exe -CommandType Application | Select-Object -First 1).Source
$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER = (Get-Command link.exe -CommandType Application | Select-Object -First 1).Source
$target = & $env:RUSTC -vV
if ($target -notcontains 'host: x86_64-pc-windows-msvc' -or $target -notcontains 'release: 1.101.0') {
    throw '共享 Rust 版本或目标与原型不匹配。'
}
Write-Output "$($target[0]) / $(& $cargo -V)"
$common = @('--manifest-path', $manifest, '--locked')
if ($Offline) { $common += '--offline' }
if ($CheckOnly) {
    & $cargo tree @common --depth 1
    if ($LASTEXITCODE) { throw '依赖锁文件或工具链检查失败。' }
    return
}

function Invoke-PreviewBuild([string] $Command) {
    $start = [Diagnostics.ProcessStartInfo]::new($cargo)
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($arg in (@($Command, '--release', '--jobs', $Jobs) + $common)) { $start.ArgumentList.Add([string]$arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        while (-not $process.WaitForExit(5000)) {
            # Leave headroom for the linker and other already-running project work.
            $current = $used - $own + (Measure-PreviewCacheBytes $cache)
            if ($current -gt $limit - 100000000L) {
                if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
                throw '已暂停原型构建，避免超过项目开发缓存预算。'
            }
        }
        if ($process.ExitCode -ne 0) { throw "cargo $Command 失败，退出码 $($process.ExitCode)" }
    } finally { $process.Dispose() }
}
Invoke-PreviewBuild 'build'
if ($Test) { Invoke-PreviewBuild 'test' }
$after = Measure-PreviewCacheBytes $cacheRoot
Write-Output "项目开发缓存 $after / $limit B"
if ($after -gt $limit) { throw '项目开发缓存超限。' }
Write-Output (Join-Path $env:CARGO_TARGET_DIR 'release\timecraft-gpui.exe')
