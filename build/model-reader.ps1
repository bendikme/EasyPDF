#Requires -Version 5.1
<#
.SYNOPSIS
    Builds EasyPDF.ModelReader.exe, which reads STEP, IGES, BREP and IFC files.

.DESCRIPTION
    Three steps. Open CASCADE is built from its source at a pinned commit, only the libraries the
    reader needs and without any third-party library: about five minutes on a fast computer and
    half an hour on a build server, once. Then web-ifc and meshoptimizer for IFC, in a minute. The
    results are kept in %LOCALAPPDATA%\EasyPDF.Build (or the folder EASYPDF_OCCT names), under names
    made from these recipes, and shared by every checkout. Then the reader itself is compiled,
    which takes seconds.

    The project runs this by itself when the reader's source changes. Needs Visual Studio or its
    Build Tools with the C++ x64 compiler and "C++ CMake tools for Windows".

.EXAMPLE
    .\build\model-reader.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'

# Open CASCADE Technology 7.9.3.
$tag = 'V7_9_3'
$commit = 'a016080bf6738d6aeae020badee4e888ad1540a5'
$recipe = @(
    '-DCMAKE_BUILD_TYPE=Release', '-DCMAKE_POLICY_VERSION_MINIMUM=3.5', '-DBUILD_LIBRARY_TYPE=Shared',
    '-DBUILD_MODULE_FoundationClasses=OFF', '-DBUILD_MODULE_ModelingData=OFF', '-DBUILD_MODULE_ModelingAlgorithms=OFF',
    '-DBUILD_MODULE_Visualization=OFF', '-DBUILD_MODULE_ApplicationFramework=OFF', '-DBUILD_MODULE_DataExchange=OFF',
    '-DBUILD_MODULE_DETools=OFF', '-DBUILD_MODULE_Draw=OFF',
    '-DBUILD_ADDITIONAL_TOOLKITS="TKDESTEP;TKDEIGES;TKMesh;TKXCAF"',
    '-DUSE_FREETYPE=OFF', '-DUSE_FREEIMAGE=OFF', '-DUSE_FFMPEG=OFF', '-DUSE_OPENVR=OFF', '-DUSE_TBB=OFF', '-DUSE_VTK=OFF',
    '-DUSE_TK=OFF', '-DUSE_OPENGL=OFF', '-DUSE_GLES2=OFF', '-DUSE_D3D=OFF', '-DUSE_RAPIDJSON=OFF', '-DUSE_DRACO=OFF',
    '-DBUILD_DOC_Overview=OFF', '-DBUILD_USE_PCH=OFF'
) -join ' '

# web-ifc 0.0.81, the version src\ModelPreview has for browsers, and meshoptimizer 1.3.
$ifcTag = '0.81'
$ifcCommit = '43189a7d65cd6e471d3fb674939dd1844ee46ac6'
$meshTag = 'v1.3'
$meshCommit = '9e1f07b159d3cb777f1c67ed31fc11fd117986f4'

# The output of cmd is text, not errors: only its exit code says whether it worked.
function Invoke-Batch([string]$lines, [string]$what) {
    $file = Join-Path ([IO.Path]::GetTempPath()) "easypdf-$PID-$([Guid]::NewGuid().ToString('N')).cmd"
    [IO.File]::WriteAllText($file, "@echo off`r`n" + ($lines -replace '\r?\n', "`r`n") + "`r`n", (New-Object Text.UTF8Encoding($false)))
    try {
        & $env:ComSpec /d /c "`"$file`""
        if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE. See the output above." }
    } finally {
        Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
    }
}

# Fetches a tag of a repository, which has to be the commit pinned here.
function Get-Source([string]$url, [string]$tag, [string]$commit, [string]$to) {
    Invoke-Batch "git -c advice.detachedHead=false clone -q --depth 1 --branch $tag $url `"$to`" || exit /b 1" "Fetching $url"
    $head = (& git -C $to rev-parse HEAD).Trim()
    if ($head -ne $commit) { throw "$tag of $url is $head, not the pinned $commit." }
}

# The folder a library was built into, built now when there is none for this identity: all that decides
# what comes out. ($build sees the names in here before the script's own, so none may be the same.)
function Get-Library([string]$name, [string]$identity, [scriptblock]$build) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identity))).Replace('-', '').Substring(0, 12).ToLowerInvariant()
    $cache = if ($env:EASYPDF_OCCT) { $env:EASYPDF_OCCT } else { Join-Path $env:LOCALAPPDATA 'EasyPDF.Build' }
    $folder = Join-Path $cache "$name-$key"
    if (Test-Path -LiteralPath "$folder\complete.txt") { return $folder }
    # One build at a time, whichever checkouts ask for it.
    $mutex = New-Object Threading.Mutex($false, "Local\EasyPDF.Build.$key")
    try { [void]$mutex.WaitOne() } catch [Threading.AbandonedMutexException] { }
    try {
        if (-not (Test-Path -LiteralPath "$folder\complete.txt")) {
            Write-Host "Building $name into $folder. This is done once and takes a while."
            $work = "$folder.work"
            foreach ($old in $work, $folder) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force } }
            New-Item -ItemType Directory -Path $work, $folder -Force | Out-Null
            & $build $work $folder | Out-Host
            [IO.File]::WriteAllText("$folder\complete.txt", "$name`r`n$identity`r`n")
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    } finally {
        $mutex.ReleaseMutex()
        $mutex.Dispose()
    }
    return $folder
}

try {
    $source = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\ModelReader\ModelReader.cpp'
    # Referenced files are opened from the model's own folder only. See the patch.
    $patch = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'occt-7.9.3.patch')).Replace("`r", '')
    # What web-ifc keeps between calls, each thread keeps for itself: browsers have one, this has many.
    $ifcPatch = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'web-ifc-0.0.81.patch')).Replace("`r", '')
    # Not a default of the parameter: Windows PowerShell does not know $PSScriptRoot there yet.
    if (-not $OutDir) { $OutDir = Join-Path (Split-Path -Parent $source) 'dist' }
    $OutDir = [IO.Path]::GetFullPath($OutDir).TrimEnd('\')

    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $vs = if (Test-Path -LiteralPath $vswhere) { & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1 }
    if (-not $vs) { throw 'The model reader is C++ code. Install Visual Studio or its Build Tools with "Desktop development with C++".' }
    $environment = "call `"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul || exit /b 1"
    $cmake = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake"

    # Runs CMake and Ninja, and shows what they said only when they fail.
    function Invoke-CMake([string]$work, [string]$from, [string]$options, [string]$target, [string]$what) {
        Invoke-Batch @"
$environment
set "PATH=%PATH%;$cmake\CMake\bin;$cmake\Ninja"
cmake -G Ninja -S "$from" -B "$work\out" $options >"$work\configure.log" 2>&1 || (type "$work\configure.log" & exit /b 1)
ninja -C "$work\out" $target >"$work\build.log" 2>&1 || (powershell -NoProfile -Command "Get-Content -LiteralPath '$work\build.log' -Tail 60" & exit /b 1)
"@ $what
    }

    # 1. Open CASCADE --------------------------------------------------------------------
    $occt = Get-Library 'occt-7.9.3' "$commit $recipe $patch" {
        param($work, $to)
        Get-Source 'https://github.com/Open-Cascade-SAS/OCCT.git' $tag $commit "$work\src"
        [IO.File]::WriteAllText("$work\easypdf.patch", $patch, (New-Object Text.UTF8Encoding($false)))
        Invoke-Batch "git -C `"$work\src`" apply --ignore-whitespace `"$work\easypdf.patch`" || exit /b 1" 'Patching Open CASCADE'
        Invoke-CMake $work "$work\src" "$recipe -DINSTALL_DIR=`"$work\install`"" 'install' 'Building Open CASCADE'
        foreach ($part in @('bin', 'TKernel.dll'), @('lib', 'TKernel.lib'), @('inc', 'Standard_Version.hxx')) {
            $found = Get-ChildItem -LiteralPath "$work\install" -Recurse -Filter $part[1] | Select-Object -First 1
            Copy-Item -LiteralPath $found.DirectoryName -Destination "$to\$($part[0])" -Recurse
        }
        Copy-Item -LiteralPath "$work\src\LICENSE_LGPL_21.txt", "$work\src\OCCT_LGPL_EXCEPTION.txt" -Destination $to
    }

    # 2. web-ifc and meshoptimizer --------------------------------------------------------
    $ifc = Get-Library 'web-ifc-0.0.81' "$ifcCommit $meshCommit $ifcPatch 2" {
        param($work, $to)
        Get-Source 'https://github.com/ThatOpen/engine_web-ifc.git' $ifcTag $ifcCommit "$work\src"
        Get-Source 'https://github.com/zeux/meshoptimizer.git' $meshTag $meshCommit "$work\mesh"
        [IO.File]::WriteAllText("$work\easypdf.patch", $ifcPatch, (New-Object Text.UTF8Encoding($false)))
        Invoke-Batch "git -C `"$work\src`" apply --ignore-whitespace `"$work\easypdf.patch`" || exit /b 1" 'Patching web-ifc'
        # What web-ifc is made with it fetches itself, at the commits its own build file pins.
        Invoke-CMake $work "$work\src\src\cpp" '-DCMAKE_BUILD_TYPE=Release' 'web-ifc-library' 'Building web-ifc'
        Invoke-Batch @"
$environment
cd /d "$work\mesh" || exit /b 1
cl /nologo /c /O2 /MD /EHsc /MP src\simplifier.cpp src\indexgenerator.cpp src\allocator.cpp src\spatialorder.cpp || exit /b 1
lib /nologo /out:meshoptimizer.lib *.obj || exit /b 1
"@ 'Building meshoptimizer'
        New-Item -ItemType Directory -Path "$to\inc", "$to\lib", "$to\licenses" -Force | Out-Null
        Copy-Item -LiteralPath "$work\out\web-ifc-library.lib", "$work\mesh\meshoptimizer.lib" -Destination "$to\lib"
        Copy-Item -LiteralPath "$work\mesh\src\meshoptimizer.h" -Destination "$to\inc"
        Copy-Item -LiteralPath "$work\src\src\cpp\web-ifc" -Destination "$to\inc\web-ifc" -Recurse
        foreach ($folder in @('glm-src', 'glm'), @('earcut-src', 'include\mapbox'), @('spdlog-src', 'include\spdlog'), @('unordered_dense-src', 'include\ankerl'), @('tinynurbs-src', 'include\tinynurbs')) {
            Copy-Item -LiteralPath "$work\out\_deps\$($folder[0])\$($folder[1])" -Destination "$to\inc" -Recurse
        }
        Copy-Item -LiteralPath "$work\src\LICENSE.md" -Destination "$to\licenses\web-ifc.txt"
        Copy-Item -LiteralPath "$work\mesh\LICENSE.md" -Destination "$to\licenses\meshoptimizer.txt"
        foreach ($folder in Get-ChildItem -LiteralPath "$work\out\_deps" -Directory -Filter '*-src' | Where-Object Name -ne 'tinycpptest-src') {
            $license = Get-ChildItem -LiteralPath $folder.FullName -File | Where-Object Name -match '^(LICEN[SC]E|COPYING)' | Sort-Object Name
            if (-not $license) { $license = Get-ChildItem -LiteralPath $folder.FullName -File -Recurse -Depth 1 | Where-Object Name -match '^(LICEN[SC]E|COPYING)' }
            if (-not $license) { throw "$($folder.Name) has no licence file." }
            foreach ($file in $license) { Copy-Item -LiteralPath $file.FullName -Destination "$to\licenses\$($folder.Name -replace '-src$', '')-$($file.BaseName).txt" }
        }
    }

    # 3. The reader ----------------------------------------------------------------------
    $objects = Join-Path (Split-Path -Parent $source) 'obj'
    foreach ($folder in $OutDir, $objects) {
        if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
    }
    $exe = "$OutDir\EasyPDF.ModelReader.exe"
    $library = "$objects\ModelReader.lib"
    $here = Split-Path -Parent $source
    # /EHa: Open CASCADE turns access violations into exceptions. The stack is for deeply nested shapes.
    Invoke-Batch @"
$environment
cl /nologo /MP /std:c++20 /utf-8 /O2 /MD /EHa /W3 /DWNT /DUNICODE /D_UNICODE /D_CRT_SECURE_NO_WARNINGS /external:I "$occt\inc" /external:I "$ifc\inc" /external:I "$ifc\inc\glm" /external:W0 /Fo"$objects\\" /Fe"$exe" "$here\ModelReader.cpp" "$here\Output.cpp" "$here\Cad.cpp" "$here\Ifc.cpp" /link /STACK:67108864 /MANIFEST:EMBED /IMPLIB:"$library" /MANIFESTINPUT:"$here\ModelReader.manifest" "$occt\lib\TK*.lib" "$ifc\lib\*.lib" || exit /b 1
"@ 'Compiling the model reader'

    # What it loads, and what that loads: Open CASCADE's libraries, and the C++ runtime beside
    # them, which not every computer has.
    $tools = Get-ChildItem "$vs\VC\Tools\MSVC\*\bin\Hostx64\x64\dumpbin.exe" | Sort-Object FullName | Select-Object -Last 1
    $runtime = Get-ChildItem "$vs\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT" -Directory | Where-Object { Test-Path "$($_.FullName)\msvcp140.dll" } | Sort-Object FullName | Select-Object -Last 1
    if (-not $runtime) { throw 'The C++ runtime to ship with the model reader was not found in Visual Studio.' }
    $left = New-Object 'Collections.Generic.Queue[string]'
    $seen = @{}
    $left.Enqueue($exe)
    while ($left.Count) {
        foreach ($line in & $tools.FullName /nologo /dependents $left.Dequeue()) {
            if ($line -notmatch '^\s+(\S+\.dll)\s*$' -or $seen[$Matches[1]]) { continue }
            $name = $Matches[1]
            $seen[$name] = $true
            $from = "$occt\bin\$name", "$($runtime.FullName)\$name" | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            if ($from) {
                Copy-Item -LiteralPath $from -Destination $OutDir
                $left.Enqueue($from)
            } elseif ($name -notmatch '^(api-ms-win-|KERNEL32|USER32|ADVAPI32|GDI32|SHELL32|WSOCK32|WS2_32|WINMM|PSAPI|OPENGL32|WINDOWSCODECS|OLE32|ntdll)') {
                throw "The model reader needs $name, which is neither Open CASCADE's nor part of Windows."
            }
        }
    }
    Copy-Item -LiteralPath "$occt\LICENSE_LGPL_21.txt", "$occt\OCCT_LGPL_EXCEPTION.txt" -Destination $OutDir
    $notices = foreach ($file in Get-ChildItem -LiteralPath "$ifc\licenses" -File) { "==== $($file.BaseName) ====`r`n"; [IO.File]::ReadAllText($file.FullName) }
    [IO.File]::WriteAllText("$OutDir\license.web-ifc.txt", ($notices -join "`r`n"), (New-Object Text.UTF8Encoding($false)))
    # Open CASCADE's licence asks for its source and what was changed in it.
    $sources = @"
Open CASCADE Technology 7.9.3, LGPL 2.1 with the Open CASCADE exception:
LICENSE_LGPL_21.txt and OCCT_LGPL_EXCEPTION.txt.
https://github.com/Open-Cascade-SAS/OCCT/tree/$commit
The TK*.dll files here are built from it, separate and replaceable, by build/model-reader.ps1 of
https://github.com/bendikme/EasyPDF after this change:

$patch

In EasyPDF.ModelReader.exe, with their licences in license.web-ifc.txt:
web-ifc 0.0.81, MPL 2.0: https://github.com/ThatOpen/engine_web-ifc/tree/$ifcCommit
with what its src/cpp/CMakeLists.txt fetches: CDT (MPL 2.0), GLM, earcut, fast_float, spdlog,
stduuid, tinynurbs and unordered_dense, after this change:

$ifcPatch
meshoptimizer 1.3, MIT: https://github.com/zeux/meshoptimizer/tree/$meshCommit
"@
    [IO.File]::WriteAllText("$OutDir\sources.txt", $sources, (New-Object Text.UTF8Encoding($false)))
    $size = (Get-ChildItem -LiteralPath $OutDir -File | Measure-Object Length -Sum).Sum
    Write-Host "Model reader: $OutDir ($([math]::Round($size / 1MB, 1)) MB)"
} catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
