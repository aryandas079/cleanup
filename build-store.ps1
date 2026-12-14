# Builds the Microsoft Store upload: MSIX packages for x64 and ARM64, bundled into one .msixupload.
# Run from the repository root. The Store signs the package, so no certificate is needed here.
param([string[]]$Platforms = @('x64', 'arm64'))
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (!$msbuild) { throw 'MSBuild was not found. Install Visual Studio with the Windows App SDK workload.' }

[xml]$manifest = Get-Content Package.appxmanifest
$version = $manifest.Package.Identity.Version
$out = Join-Path $PSScriptRoot 'artifacts\store'
# Always build from clean: an interrupted build can leave damaged files that an incremental build keeps.
foreach ($folder in $out, 'artifacts\build', 'obj\store-x64', 'obj\store-arm64') {
    if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
}
$bundleInput = New-Item -ItemType Directory -Force (Join-Path $out 'bundle-input')

foreach ($platform in $Platforms) {
    $rid = "win-$platform"
    & $msbuild CrispHaze.csproj /restore /v:m /nologo /p:Configuration=Release /p:Platform=$platform /p:RuntimeIdentifier=$rid `
        /p:StorePackage=true "/p:AppxPackageDir=$out\$platform\" /p:OutDir=artifacts\build\$platform\ /p:IntermediateOutputPath=obj\store-$platform\
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $platform" }
    $package = Get-ChildItem "$out\$platform" -Recurse -Filter *.msix | Where-Object Name -notmatch 'Microsoft\.' | Select-Object -First 1
    if (!$package) { throw "No .msix was produced for $platform" }
    $config = Get-Content "artifacts\build\$platform\CrispHaze.runtimeconfig.json" -Raw | ConvertFrom-Json
    if (!$config.runtimeOptions) { throw "The $platform build has a damaged CrispHaze.runtimeconfig.json" }
    Copy-Item $package.FullName (Join-Path $bundleInput "CrispHaze_${version}_$platform.msix")
}

$packages = (dotnet nuget locals global-packages --list) -replace '^.*global-packages:\s*', ''
$makeappx = Get-ChildItem (Join-Path $packages 'microsoft.windows.sdk.buildtools') -Recurse -Filter makeappx.exe |
    Where-Object FullName -match '\\x64\\' | Sort-Object FullName -Descending | Select-Object -First 1
if (!$makeappx) { throw 'makeappx.exe was not found in the NuGet packages.' }
$bundle = Join-Path $out "CrispHaze_$version.msixbundle"
& $makeappx.FullName bundle /o /bv $version /d $bundleInput.FullName /p $bundle
if ($LASTEXITCODE -ne 0) { throw 'Bundling failed' }

# An .msixupload is a zip holding the bundle.
$zip = Join-Path $out "CrispHaze_$version.zip"
Compress-Archive -Path $bundle -DestinationPath $zip -Force
$upload = [IO.Path]::ChangeExtension($zip, '.msixupload')
Move-Item $zip $upload -Force
"Upload this file in Partner Center: $upload"
