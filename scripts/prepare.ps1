# Windows x64, PowerShell 7. No global install or PATH changes.
[CmdletBinding()]
param([Alias('YaivCodecs')][string]$ImageCodecs, [switch]$Download)
. (Join-Path $PSScriptRoot 'environment.ps1')

$downloads=Join-Path $cache 'downloads'
$engine=Join-Path $root 'app\engine'
$codecs=Join-Path $root 'app\codecs'
foreach($path in @($downloads,$engine,$codecs)) {
    [void][IO.Directory]::CreateDirectory($path)
}
function Get-VerifiedArchive([string]$Name,[string]$Uri,[string]$Digest) {
    $path=Join-Path $downloads $Name
    if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path).Hash -ne $Digest) {
        if (!$Download) {throw "Missing or incomplete $Name. Use -Download to fetch the pinned release."}
        curl.exe --proto '=https' --proto-redir '=https' --location --fail --show-error --silent --retry 3 --connect-timeout 30 --continue-at - --output $path $Uri
        if ($LASTEXITCODE) {throw "Download failed for $Name"}
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $Digest) {throw "SHA256 mismatch for $Name"}
    return $path
}
$packages=@(
    @('rustc','rustc.tar.xz.resume','50ec6867c2275b94519f8f872dbe2d1c301d8d4cc7b7d13f6d191abec8e01014'),
    @('rust-std','rust-std-ready.tar.xz','fe70e6ce7d0710c359e25762514f1247b66442ceed53d450d3f0287209d5ae95'),
    @('rust-mingw','rust-mingw-ready.tar.xz','3163246e207e93af7b7db0bb7c85cea4ecae91dd4a6914745bcb30ae7774a001'),
    @('cargo','cargo-ready.tar.xz','bfdf8ac36cec7b7481bf05c9168409049dd6b4b892bfb6bd5fe90f19c5cc14a1')
)
if (!(Test-TimeCraftRust)) {
    if ($sharedRust) {throw "Missing or incompatible shared Rust GNU 1.88.0 at $rust"}
    [void][IO.Directory]::CreateDirectory($rust)
    foreach ($pkg in $packages) {
        $name,$archive,$digest=$pkg
        $folder="$name-1.88.0-x86_64-pc-windows-gnu"
        $xz=Get-VerifiedArchive $archive "https://static.rust-lang.org/dist/2025-06-26/$folder.tar.xz" $digest
        $inner=if($name -eq 'rust-std'){'rust-std-x86_64-pc-windows-gnu'}else{$name}
        tar.exe -xf $xz --strip-components 2 -C $rust "$folder/$inner"
        if ($LASTEXITCODE) {throw "Extraction failed for $name"}
    }
    if (!(Test-TimeCraftRust)) {throw "Invalid Rust installation at $rust"}
}
"Rust toolchain: $rust"
if (!(Test-Path -LiteralPath "$engine\rawtherapee-cli.exe")) {
    $zip=Get-VerifiedArchive 'rt-5.13.zip.resume' 'https://github.com/RawTherapee/RawTherapee/releases/download/5.13/RawTherapee_5.13_win64_x86_64_release.zip' 'ba29d23f3f12097c925bdab6d80e831a84ed3a88a81ce94606e4dcc796fa87ee'
    tar.exe -xf $zip --strip-components 1 -C $engine
    if ($LASTEXITCODE) {throw 'RawTherapee extraction failed.'}
}
if ((Get-FileHash -LiteralPath "$engine\rawtherapee-cli.exe").Hash -ne '9172a03896f0200daf621909b024f6cd65a24837cad56d0748730b2fa6d2fb6a') {
    throw 'Unexpected RawTherapee CLI binary.'
}
$expected='aaf32b82756ed6b65d0d7d1b6da66de16160713a60ae135ce875e8654cee8a8b'
if (!(Test-Path -LiteralPath "$codecs\Yaiv.Native.dll")) {
    if (!$ImageCodecs) {throw 'Specify -ImageCodecs pointing to the TimeCraft image decoder directory containing Yaiv.Native.dll, LICENSE and licenses.'}
    if ((Get-FileHash -LiteralPath (Join-Path $ImageCodecs 'Yaiv.Native.dll')).Hash -ne $expected) {throw 'Unexpected TimeCraft image decoder version.'}
    foreach ($name in @('LICENSE','licenses','Yaiv.Native.dll')) {
        Copy-Item -LiteralPath (Join-Path $ImageCodecs $name) -Destination $codecs -Recurse
    }
}
if ((Get-FileHash -LiteralPath "$codecs\Yaiv.Native.dll").Hash -ne $expected) {throw 'Unexpected TimeCraft image decoder version.'}
foreach ($item in @("$engine\LICENSE","$engine\licenses","$codecs\LICENSE","$codecs\licenses")) {
    if (!(Test-Path -LiteralPath $item)) {throw "Missing license material $item"}
}
& "$rust\bin\rustc.exe" --version
& "$rust\bin\cargo.exe" --version
'RT 5.13 + TimeCraft image decoder ready.'
