#Requires -Version 5.1
<#
.SYNOPSIS
    Builds EasyPDF.ModelReader.exe, which reads STEP, IGES and BREP files.

.DESCRIPTION
    Two steps. Open CASCADE is built from its source at a pinned commit, only the libraries the
    reader needs and without any third-party library: about five minutes on a fast computer and
    half an hour on a build server, once. The result is kept in %LOCALAPPDATA%\EasyPDF.Build (or
    the folder EASYPDF_OCCT names), under a name made from this recipe, and shared by every
    checkout. Then the reader itself is compiled, which takes seconds.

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

try {
    $source = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\ModelReader\ModelReader.cpp'
    # Referenced files are opened from the model's own folder only. See the patch.
    $patch = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'occt-7.9.3.patch')).Replace("`r", '')
    # Not a default of the parameter: Windows PowerShell does not know $PSScriptRoot there yet.
    if (-not $OutDir) { $OutDir = Join-Path (Split-Path -Parent $source) 'dist' }
    $OutDir = [IO.Path]::GetFullPath($OutDir).TrimEnd('\')

    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $vs = if (Test-Path -LiteralPath $vswhere) { & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1 }
    if (-not $vs) { throw 'The model reader is C++ code. Install Visual Studio or its Build Tools with "Desktop development with C++".' }
    $environment = "call `"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul || exit /b 1"
    $cmake = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake"

    $sha = [Security.Cryptography.SHA256]::Create()
    $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("$commit $recipe $patch"))).Replace('-', '').Substring(0, 12).ToLowerInvariant()
    $cache = if ($env:EASYPDF_OCCT) { $env:EASYPDF_OCCT } else { Join-Path $env:LOCALAPPDATA 'EasyPDF.Build' }
    $occt = Join-Path $cache "occt-7.9.3-$key"

    # 1. Open CASCADE --------------------------------------------------------------------
    if (-not (Test-Path -LiteralPath "$occt\complete.txt")) {
        # One build at a time, whichever checkouts ask for it.
        $mutex = New-Object Threading.Mutex($false, "Local\EasyPDF.Build.$key")
        try { [void]$mutex.WaitOne() } catch [Threading.AbandonedMutexException] { }
        try {
            if (-not (Test-Path -LiteralPath "$occt\complete.txt")) {
                Write-Host "Building Open CASCADE 7.9.3 into $occt. This is done once and takes a while."
                $work = "$occt.work"
                foreach ($old in $work, $occt) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force } }
                New-Item -ItemType Directory -Path $work -Force | Out-Null
                Invoke-Batch @"
git -c advice.detachedHead=false clone -q --depth 1 --branch $tag https://github.com/Open-Cascade-SAS/OCCT.git "$work\src" || exit /b 1
"@ 'Fetching the source of Open CASCADE'
                $head = (& git -C "$work\src" rev-parse HEAD).Trim()
                if ($head -ne $commit) { throw "$tag of Open CASCADE is $head, not the pinned $commit." }
                [IO.File]::WriteAllText("$work\easypdf.patch", $patch, (New-Object Text.UTF8Encoding($false)))
                Invoke-Batch @"
git -C "$work\src" apply --ignore-whitespace "$work\easypdf.patch" || exit /b 1
"@ 'Patching Open CASCADE'
                Invoke-Batch @"
$environment
set "PATH=%PATH%;$cmake\CMake\bin;$cmake\Ninja"
cmake -G Ninja -S "$work\src" -B "$work\out" $recipe -DINSTALL_DIR="$work\install" >"$work\configure.log" 2>&1 || (type "$work\configure.log" & exit /b 1)
ninja -C "$work\out" install >"$work\build.log" 2>&1 || (powershell -NoProfile -Command "Get-Content -LiteralPath '$work\build.log' -Tail 60" & exit /b 1)
"@ 'Building Open CASCADE'
                New-Item -ItemType Directory -Path $occt -Force | Out-Null
                $kernel = Get-ChildItem -LiteralPath "$work\install" -Recurse -Filter TKernel.dll | Select-Object -First 1
                $import = Get-ChildItem -LiteralPath "$work\install" -Recurse -Filter TKernel.lib | Select-Object -First 1
                $header = Get-ChildItem -LiteralPath "$work\install" -Recurse -Filter Standard_Version.hxx | Select-Object -First 1
                Copy-Item -LiteralPath $kernel.DirectoryName -Destination "$occt\bin" -Recurse
                Copy-Item -LiteralPath $import.DirectoryName -Destination "$occt\lib" -Recurse
                Copy-Item -LiteralPath $header.DirectoryName -Destination "$occt\inc" -Recurse
                Copy-Item -LiteralPath "$work\src\LICENSE_LGPL_21.txt", "$work\src\OCCT_LGPL_EXCEPTION.txt" -Destination $occt
                [IO.File]::WriteAllText("$occt\complete.txt", "Open CASCADE $tag $commit`r`n$recipe`r`n")
                Remove-Item -LiteralPath $work -Recurse -Force
            }
        } finally {
            $mutex.ReleaseMutex()
            $mutex.Dispose()
        }
    }

    # 2. The reader ----------------------------------------------------------------------
    $objects = Join-Path (Split-Path -Parent $source) 'obj'
    foreach ($folder in $OutDir, $objects) {
        if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
    }
    $exe = "$OutDir\EasyPDF.ModelReader.exe"
    $library = "$objects\ModelReader.lib"
    # /EHa: Open CASCADE turns access violations into exceptions. The stack is for deeply nested shapes.
    Invoke-Batch @"
$environment
cl /nologo /std:c++17 /utf-8 /O2 /MD /EHa /W3 /DWNT /DUNICODE /D_UNICODE /D_CRT_SECURE_NO_WARNINGS /external:I "$occt\inc" /external:W0 /Fo"$objects\\" /Fe"$exe" "$source" /link /STACK:67108864 /MANIFEST:EMBED /IMPLIB:"$library" /MANIFESTINPUT:"$([IO.Path]::ChangeExtension($source, '.manifest'))" "$occt\lib\TK*.lib" || exit /b 1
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
    # Open CASCADE's licence asks for its source and what was changed in it.
    $sources = @"
Open CASCADE Technology 7.9.3, LGPL 2.1 with the Open CASCADE exception:
LICENSE_LGPL_21.txt and OCCT_LGPL_EXCEPTION.txt.
https://github.com/Open-Cascade-SAS/OCCT/tree/$commit
The TK*.dll files here are built from it, separate and replaceable, by build/model-reader.ps1 of
https://github.com/bendikme/EasyPDF after this change:

$patch
"@
    [IO.File]::WriteAllText("$OutDir\sources.txt", $sources, (New-Object Text.UTF8Encoding($false)))
    $size = (Get-ChildItem -LiteralPath $OutDir -File | Measure-Object Length -Sum).Sum
    Write-Host "Model reader: $OutDir ($([math]::Round($size / 1MB, 1)) MB)"
} catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
