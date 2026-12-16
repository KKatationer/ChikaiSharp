#requires -Version 7.0
[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $ToolchainBin,
    [switch] $NativeOnly,
    [ValidateSet('Release','Debug')] [string] $Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = $PSScriptRoot
if (!$ToolchainBin) {
    $ToolchainBin = Join-Path $root 'toolchain/ucrt64/bin'
}
$bin = (Resolve-Path $ToolchainBin).Path
$native = Join-Path $root "artifacts/native/ffmpeg-slim/$Configuration"
$runtime = Join-Path $root "artifacts/runtime/ffmpeg-slim/$Configuration"
$project = Join-Path $PSScriptRoot 'src/ChikaiSharp/ChikaiSharp.csproj'
foreach ($tool in 'gcc','g++','cmake','ninja','pkg-config','python','protoc') {
    if (!(Test-Path (Join-Path $bin "$tool.exe"))) { throw "Missing UCRT64 tool: $tool" }
}
foreach ($file in 'native/third-party/nanopb/pb.h','native/third-party/gf-complete/src/gf.c','native/third-party/jerasure/src/galois.c') {
    if (!(Test-Path (Join-Path $root $file))) { throw "Missing native source: $file. See README.md." }
}
$previousPath = $env:Path
$previousPrefix = $env:CHIAKI_TOOLCHAIN_BIN
$previousPkg = $env:PKG_CONFIG_PATH
try {
    $env:Path = "$bin;$previousPath"
    $env:CHIAKI_TOOLCHAIN_BIN = $bin
    $env:PKG_CONFIG_PATH = Join-Path (Split-Path -Parent $bin) 'lib/pkgconfig'
    if ($PSCmdlet.ShouldProcess($native, "Configure CMake from $root/native ($Configuration)")) {
        & cmake -S (Join-Path $root 'native') -B $native -G Ninja "-DCMAKE_BUILD_TYPE=$Configuration" '-DCMAKE_C_COMPILER=gcc' '-DCMAKE_CXX_COMPILER=g++' "-DPython3_EXECUTABLE=$bin/python.exe" "-DCMAKE_INSTALL_PREFIX=$runtime"
    }
    if ($PSCmdlet.ShouldProcess($native, 'Compile chikai with Ninja')) {
        & ninja -C $native -n chikai
        & ninja -C $native chikai
    }
    if ($PSCmdlet.ShouldProcess($runtime, 'Install the Wpf component and its native dependencies')) {
        & cmake --install $native --component Wpf
    }
    # Upgrade old artifact directories as well as fresh ones. Only retire libraries
    # from this project's previous distribution that the new manifest no longer needs.
    $manifest = Join-Path $native 'install_manifest_Wpf.txt'
    if (Test-Path -LiteralPath $manifest) {
        $installed = Get-Content -LiteralPath $manifest | ForEach-Object { Split-Path $_ -Leaf }
        $retired = 'chikaisharp_native.dll','libcurl-4.dll','libevent-7.dll','libjson-c-5.dll','libminiupnpc.dll',
            'libnghttp3-9.dll','libngtcp2_crypto_ossl-0.dll','libngtcp2-16.dll','libopus-0.dll',
            'libplacebo-387.dll','libspeexdsp-1.dll','libssh2-1.dll','libspirv-cross-c-shared.dll'
        $pivot = $Configuration.ToLowerInvariant() + '_win-x64'
        $directories = @($runtime)
        if (!$NativeOnly) {
            $directories += Join-Path $root "artifacts/publish/ChikaiSharp/$pivot"
            $directories += Join-Path $root "artifacts/bin/ChikaiSharp/$pivot"
        }
        foreach ($directory in $directories) {
            foreach ($name in $retired) {
                $path = Join-Path $directory $name
                if ($name -notin $installed -and (Test-Path -LiteralPath $path -PathType Leaf)) {
                    Remove-Item -LiteralPath $path -WhatIf
                    if (!$WhatIfPreference) { Remove-Item -LiteralPath $path }
                }
            }
        }
    }
    if ($NativeOnly) { return }
    $command = if ($Configuration -eq 'Release') { 'publish' } else { 'build' }
    if ($PSCmdlet.ShouldProcess($project, "dotnet $command ($Configuration) under $root/artifacts")) {
        & dotnet $command $project -c $Configuration --nologo -p:NativeRuntimePrepared=true
        if ($LASTEXITCODE -ne 0) { throw "dotnet $command failed with exit code $LASTEXITCODE" }
    } elseif (!$WhatIfPreference) {
        return
    }

    # WPF creates a randomly named temporary project for markup compilation.
    $artifacts = Join-Path $root 'artifacts'
    if (!(Test-Path -LiteralPath $artifacts -PathType Container)) { return }
    if ((Get-Item -LiteralPath $artifacts).Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $targets = [Collections.Generic.List[string]]::new()
    foreach ($kind in 'bin', 'obj') {
        $parent = Join-Path $artifacts $kind
        if (!(Test-Path -LiteralPath $parent -PathType Container)) { continue }
        if ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        $temporary = Get-ChildItem -LiteralPath $parent -Directory -Filter 'ChikaiSharp_*_wpftmp' -Attributes !ReparsePoint
        foreach ($directory in $temporary) {
            if ($directory.Parent.FullName -ne $parent) { throw "Unexpected temporary directory: $directory" }
            $temporaryProject = Join-Path (Split-Path -Parent $project) ($directory.Name + '.csproj')
            if (Test-Path -LiteralPath $temporaryProject) { continue }
            $targets.Add($directory.FullName)
        }
    }
    if ($targets.Count -gt 0) {
        Remove-Item -LiteralPath $targets.ToArray() -Recurse -Force -WhatIf
        if (!$WhatIfPreference) {
            Remove-Item -LiteralPath $targets.ToArray() -Recurse -Force
        }
    }
} finally {
    $env:Path = $previousPath
    $env:CHIAKI_TOOLCHAIN_BIN = $previousPrefix
    $env:PKG_CONFIG_PATH = $previousPkg
}
