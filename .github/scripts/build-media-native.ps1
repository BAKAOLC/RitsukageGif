param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')]
    [string]$RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$source = Join-Path $root 'native/media'
$build = Join-Path $root "artifacts/native-media/$RuntimeIdentifier"
$platform = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
if (-not $RuntimeIdentifier.StartsWith("$platform-")) { throw 'Native media requires a matching build OS.' }
$arguments = @()
if (-not $IsWindows) { $arguments += '-DCMAKE_BUILD_TYPE=Release' }
if ($IsWindows) {
    $arch = if ($RuntimeIdentifier -eq 'win-arm64') { 'ARM64' } else { 'x64' }
    $arguments += @('-A', $arch)
} elseif ($IsMacOS) {
    $arch = if ($RuntimeIdentifier -eq 'osx-arm64') { 'arm64' } else { 'x86_64' }
    $env:MACOSX_DEPLOYMENT_TARGET = '13.0'
    $arguments += @('-DCMAKE_OSX_DEPLOYMENT_TARGET=13.0', "-DCMAKE_OSX_ARCHITECTURES=$arch")
} else {
    $pkgConfig = Get-Command pkg-config -ErrorAction SilentlyContinue
    if ($pkgConfig) {
        & $pkgConfig --exists 'gstreamer-1.0 >= 1.18' 'gstreamer-app-1.0 >= 1.18' 'gstreamer-video-1.0 >= 1.18'
    }
    if (-not $pkgConfig -or $LASTEXITCODE -ne 0) {
        Write-Warning 'GStreamer development headers unavailable. Skipping native media.'
        exit 0
    }
}
[IO.Directory]::CreateDirectory($build) | Out-Null
$lockPath = Join-Path $build '.build.lock'
$wait = [Diagnostics.Stopwatch]::StartNew()
while ($true) {
    try {
        $buildLock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        break
    }
    catch [IO.IOException] {
        if ($wait.Elapsed.TotalMinutes -ge 10) { throw }
        Start-Sleep -Milliseconds 250
    }
}
try {
    $webm = 'OFF'
    if ($IsWindows -or $IsMacOS) {
        $codecs = Join-Path $build 'codecs'
        $recipe = Join-Path $source 'webm/CMakeLists.txt'
        $ready = Join-Path $codecs 'codecs.ready'
        if ([IO.File]::GetLastWriteTimeUtc($ready) -ge [IO.File]::GetLastWriteTimeUtc($recipe)) {
            $webm = 'ON'
        } else {
            $log = Join-Path $build 'codecs.log'
            Write-Host 'Building VP9 and Opus codecs'
            & cmake -S (Join-Path $source 'webm') -B $codecs @arguments *> $log
            if ($LASTEXITCODE -eq 0) {
                & cmake --build $codecs --config Release --target codecs --parallel 2 *>> $log
                if ($LASTEXITCODE -eq 0) {
                    [IO.File]::WriteAllText($ready, '')
                    $webm = 'ON'
                }
            }
            if ($webm -eq 'OFF') { Write-Warning "WebM codecs unavailable. Building system media support only. See $log" }
        }
    }
    & cmake -S $source -B $build @arguments "-DRG_WEBM=$webm"
    if ($LASTEXITCODE -ne 0) { throw 'Native media configuration failed.' }
    & cmake --build $build --config Release --target RitsukageMedia --parallel 2
    if ($LASTEXITCODE -ne 0) { throw 'Native media compilation failed.' }
}
finally {
    $buildLock.Dispose()
}
