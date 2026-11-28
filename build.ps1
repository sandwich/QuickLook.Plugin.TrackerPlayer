# Builds QuickLook.Plugin.TrackerPlayer.dll and packages it as a .qlplugin (zip).
# Needs: Roslyn csc (VS Build Tools) and QuickLook.Common.dll (copied from the QuickLook install).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Get-ChildItem "C:\Program Files*\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe" |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) { throw "Roslyn csc.exe not found (install Visual Studio Build Tools)." }

$common = Join-Path $root 'lib\QuickLook.Common.dll'
if (-not (Test-Path $common)) {
    $store = Get-AppxPackage -Name '*QuickLook*' -ErrorAction SilentlyContinue | Select-Object -First 1
    $cands = @()
    if ($store) { $cands += Join-Path $store.InstallLocation 'Package\QuickLook.Common.dll'; $cands += Join-Path $store.InstallLocation 'QuickLook.Common.dll' }
    $ql = Get-Item $cands -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $ql) { $ql = Get-ChildItem "$env:LOCALAPPDATA\Programs\QuickLook\QuickLook.Common.dll", "C:\Program Files\QuickLook\QuickLook.Common.dll" -ErrorAction SilentlyContinue | Select-Object -First 1 }
    if (-not $ql) { throw "QuickLook.Common.dll not found; copy it into lib\" }
    New-Item -ItemType Directory -Force (Join-Path $root 'lib') | Out-Null
    Copy-Item $ql.FullName $common
}

$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$refs = @("$fw\mscorlib.dll", "$fw\System.dll", "$fw\System.Core.dll", "$fw\System.Xaml.dll",
          "$fw\WPF\PresentationCore.dll", "$fw\WPF\PresentationFramework.dll", "$fw\WPF\WindowsBase.dll", $common) |
        ForEach-Object { "/r:$_" }

$out = Join-Path $root 'bin\QuickLook.Plugin.TrackerPlayer'
New-Item -ItemType Directory -Force $out | Out-Null
$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object FullName

& $csc /nologo /noconfig /nostdlib /target:library /optimize+ /langversion:7.3 /platform:anycpu /nowarn:0414,0169 `
    "/out:$out\QuickLook.Plugin.TrackerPlayer.dll" @refs @src
if ($LASTEXITCODE) { throw "plugin build failed" }

# Command-line test harness: renders a module to WAV (shares the engine sources, not the plugin/UI).
$engine = @('Module.cs', 'ClassicLoaders.cs', 'XmItLoaders.cs', 'Renderer.cs') | ForEach-Object { Join-Path $root "src\$_" }
& $csc /nologo /noconfig /nostdlib /target:exe /optimize+ /langversion:7.3 /nowarn:0414,0169 `
    "/out:$root\bin\RenderTest.exe" "/r:$fw\mscorlib.dll" "/r:$fw\System.dll" "/r:$fw\System.Core.dll" `
    @engine (Join-Path $root 'test\RenderTest.cs')
if ($LASTEXITCODE) { throw "test build failed" }

Copy-Item (Join-Path $root 'QuickLook.Plugin.Metadata.config') $out -Force
$pkg = Join-Path $root 'bin\QuickLook.Plugin.TrackerPlayer.qlplugin'
Remove-Item $pkg -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($out, $pkg)
"Built $pkg"
