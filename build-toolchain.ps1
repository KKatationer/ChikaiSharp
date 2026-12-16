#requires -Version 7.0
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateRange(1, 256)]
    [int] $Jobs = [Math]::Min([Environment]::ProcessorCount, 16)
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$work = Join-Path $PSScriptRoot 'artifacts/toolchain-build'
$tools = Join-Path $PSScriptRoot 'toolchain'
$msys = Join-Path $work 'msys64'
$bash = Join-Path $msys 'usr/bin/bash.exe'
$ffmpeg = 'ffmpeg-9.1'
$base = 'msys2-base-x86_64-20261120.sfx.exe'

function Get-Archive([string] $Url, [string] $Hash) {
    $path = Join-Path $work ($Url.Split('/')[-1])
    if ((Test-Path -LiteralPath $path) -and (Get-FileHash -LiteralPath $path).Hash -eq $Hash) {
        return $path
    }
    & curl.exe --fail --location --retry 3 --silent --show-error --output "$path.part" $Url
    if ((Get-FileHash -LiteralPath "$path.part").Hash -ne $Hash) {
        throw "SHA-256 mismatch: $Url"
    }
    Move-Item -LiteralPath "$path.part" -Destination $path -Force
    return $path
}

# Keep MSYS shell variables and its PATH local to each child process.
function Invoke-Ucrt([string] $Command, [string[]] $Arguments = @()) {
    $proc = [Diagnostics.ProcessStartInfo]::new($bash)
    $proc.UseShellExecute = $false
    $proc.Environment['MSYSTEM'] = 'UCRT64'
    $proc.Environment['CHERE_INVOKING'] = '1'
    $proc.Environment['MSYS2_PATH_TYPE'] = 'strict'
    foreach ($arg in @('--login', '-c', "set -euo pipefail`n$Command", 'build-toolchain') + $Arguments) {
        $proc.ArgumentList.Add($arg.Replace("`r`n", "`n"))
    }
    $child = [Diagnostics.Process]::Start($proc)
    try {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { throw "MSYS2 command failed (exit $($child.ExitCode)): $Command" }
    } finally {
        $child.Dispose()
    }
}

if ($PSCmdlet.ShouldProcess($work, 'Download and verify MSYS2 and FFmpeg source archives')) {
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    $basePath = Get-Archive "https://repo.msys2.org/distrib/x86_64/$base" '4f6dadfdb2c9be5fc1938e30b635cb72bb4344c35e8b6fd225bc3250fcab5897'
    $sourcePath = Get-Archive "https://ffmpeg.org/releases/$ffmpeg.tar.xz" '1a4d394ae63d190a526cd052eb4415c156b5c5e2df37efab41a7de0b8fde2433'
}
if ($PSCmdlet.ShouldProcess($msys, 'Initialize a private MSYS2 installation and install UCRT64 packages')) {
    if (!(Test-Path -LiteralPath $bash)) {
        & $basePath -y "-o$work"
    }
    Invoke-Ucrt 'true'
    # Use only the two signed repositories used by this build.
    $pacmanConfig = @'
[options]
Architecture = auto
SigLevel = Required
ParallelDownloads = 5
[ucrt64]
Server = https://repo.msys2.org/mingw/ucrt64/
[msys]
Server = https://repo.msys2.org/msys/$arch/
'@
    Set-Content -LiteralPath (Join-Path $msys 'etc/chikai-pacman.conf') -Value $pacmanConfig
    # Pacman can end the first shell after replacing the MSYS runtime.
    # Run the second upgrade in a fresh process.
    Invoke-Ucrt 'exec pacman --config /etc/chikai-pacman.conf -Syu --noconfirm'
    Invoke-Ucrt 'exec pacman --config /etc/chikai-pacman.conf -Syu --noconfirm'
    $packages = @(
        'gcc', 'cmake', 'ninja', 'pkgconf', 'python', 'python-protobuf', 'protobuf',
        'openssl', 'libevent', 'miniupnpc', 'json-c', 'opus', 'speexdsp',
        'sdl2-compat', 'sdl3', 'libplacebo', 'shaderc', 'lcms2', 'libdovi',
        'vulkan-headers', 'vulkan-loader', 'ffnvcodec-headers', 'nasm',
        'nghttp2', 'libpsl', 'libidn2', 'brotli', 'zstd', 'zlib'
    )
    $ucrtPackages = $packages | ForEach-Object { "mingw-w64-ucrt-x86_64-$_" }
    Invoke-Ucrt 'exec pacman --config /etc/chikai-pacman.conf -S --needed --noconfirm make diffutils "$@"' $ucrtPackages
}

if ($PSCmdlet.ShouldProcess((Join-Path $tools 'ffmpeg'), 'Build and install slim FFmpeg 9.1 with all ten hardware decoders')) {
    Invoke-Ucrt @'
work=$(cygpath -au "$1")
archive=$(cygpath -au "$2")
prefix=$(cygpath -am "$3")
cd "$work"
tar -xf "$archive"
test "$(cat ffmpeg-9.1/RELEASE)" = 9.1
mkdir -p ffmpeg-obj
cd ffmpeg-obj
hw=h264_d3d11va,h264_d3d11va2,h264_dxva2,h264_nvdec,h264_vulkan
hw+=,hevc_d3d11va,hevc_d3d11va2,hevc_dxva2,hevc_nvdec,hevc_vulkan
"$work/ffmpeg-9.1/configure" --prefix="$prefix" --arch=x86_64 --target-os=mingw32 \
    --cc=gcc --cxx=g++ --pkg-config=pkg-config --enable-shared --disable-static \
    --disable-debug --disable-doc --disable-programs --disable-avdevice --disable-avfilter \
    --disable-avformat --disable-swresample --disable-network --disable-autodetect \
    --disable-everything --enable-avcodec --enable-avutil --enable-swscale \
    --enable-decoder=h264,hevc --enable-parser=h264,hevc --enable-hwaccel="$hw" \
    --enable-d3d11va --enable-dxva2 --enable-ffnvcodec --enable-nvdec --enable-vulkan
for backend in ${hw//,/ }; do
    grep -qx "#define CONFIG_${backend^^}_HWACCEL 1" config_components.h || { echo "Missing $backend" >&2; exit 1; }
done
make -j"$4"
make install
# libplacebo's inline FFmpeg helpers include AVStream declarations.
install -d "$prefix/include/libavformat"
install -m 644 "$work"/ffmpeg-9.1/libavformat/{avformat,avio,version,version_major}.h "$prefix/include/libavformat/"
'@ @($work, $sourcePath, (Join-Path $tools 'ffmpeg'), "$Jobs")
}

if ($PSCmdlet.ShouldProcess((Join-Path $tools 'ucrt64'), 'Copy UCRT64 compiler, headers, libraries and runtime')) {
    $from = Join-Path $msys 'ucrt64'
    $to = Join-Path $tools 'ucrt64'
    # Robocopy uses success codes 0 through 7.
    & {
        $PSNativeCommandUseErrorActionPreference = $false
        & robocopy.exe $from $to /E /R:2 /W:1 /MT:8 /NFL /NDL /NJH /NP
        if ($LASTEXITCODE -ge 8) { throw "Robocopy failed with exit code $LASTEXITCODE" }
    }
    foreach ($name in 'gcc.exe','g++.exe','cmake.exe','ninja.exe','pkg-config.exe','protoc.exe','python.exe') {
        if (!(Test-Path -LiteralPath (Join-Path $to "bin/$name"))) { throw "Missing $name" }
    }
    Write-Host "Toolchain ready in $tools"
}
