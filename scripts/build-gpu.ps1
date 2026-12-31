# Build a separate UI DLL. The rtengine runtime stays in the isolated worker.
. (Join-Path $PSScriptRoot 'environment.ps1')
$bin=Join-Path $ucrt 'bin'
$compiler=Join-Path $bin 'g++.exe'
if (!(Test-Path -LiteralPath $compiler) -or
    (& $compiler -dumpfullversion) -ne '16.2.0' -or (& $compiler -dumpmachine) -ne 'x86_64-w64-mingw32') {
    throw "Expected MinGW UCRT64 GCC 16.2.0 at $ucrt. Check scripts\rtengine.py --prepare."
}
$savePath=$env:Path
$saveTemp=$env:TEMP
$saveTmp=$env:TMP
$saveDir=$env:TMPDIR
Push-Location -LiteralPath $root
try {
    $env:Path="$bin;$env:Path"
    $env:TEMP=$env:TMP=$env:TMPDIR='.cache\temp'
    [void][IO.Directory]::CreateDirectory((Join-Path $cache 'native'))
    $lib=if ($sharedUcrt) { (Join-Path $ucrt 'lib').Replace('\','/') } else { '.cache/native/ucrt64/lib' }
    $gcc="$lib/gcc/x86_64-w64-mingw32/16.2.0"
    $hlsl=Get-Content -Raw -LiteralPath 'native/grade.hlsl' -Encoding UTF8
    $inc='static const char shader[]=R"TC('+ $hlsl + ')TC";'
    Set-Content -LiteralPath '.cache/native/grade.inc' -Value $inc -Encoding utf8NoBOM
    $stackShader=Get-Content -Raw -LiteralPath 'native/stack.hlsl' -Encoding UTF8
    Set-Content -LiteralPath '.cache/native/stack.inc' -Value ('static const char shader[]=R"TC('+ $stackShader + ')TC";') -Encoding utf8NoBOM
    & $compiler -pipe -std=c++17 -O2 -Wall -Wextra -I.cache/native -c native/stack.cc -o .cache/native/stack.o
    if($LASTEXITCODE){throw 'Stack shader bridge compilation failed.'}
    & $compiler -pipe -std=c++17 -O2 -Wall -Wextra -I.cache/native -c native/gpu.cc -o .cache/native/gpu.o
    if($LASTEXITCODE){throw 'GPU compilation failed.'}
    $symbols=& (Join-Path $bin 'nm.exe') .cache/native/gpu.o
    if($LASTEXITCODE -or $symbols -match '__cxa_pure_virtual'){throw 'Check external COM interface linkage.'}
    & $compiler -pipe "-B$gcc/" "-B$lib/" "-L$gcc" "-L$lib" -shared -static -s .cache/native/gpu.o .cache/native/stack.o -o .cache/native/timecraft-gpu.dll -ld3d11 -ldxgi -ld3dcompiler_47 -luuid -ldxguid
    if($LASTEXITCODE){throw 'GPU link failed.'}
    Copy-Item -LiteralPath '.cache/native/timecraft-gpu.dll' -Destination 'app/timecraft-gpu.dll' -Force
}
finally {
    Pop-Location
    $env:Path=$savePath
    $env:TEMP=$saveTemp
    $env:TMP=$saveTmp
    $env:TMPDIR=$saveDir
}
