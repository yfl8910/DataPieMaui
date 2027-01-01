# Run from PowerShell 7 with the .NET 11 SDK.
[CmdletBinding()]
param(
    [string]$PreviousPackage,
    [switch]$Offline,
    [switch]$SkipApplication,
    [switch]$Benchmark
)
$ErrorActionPreference = 'Stop'
function Invoke-VerifiedDotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE) $args" }
}

Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $project = 'DataPie.SQLite.Procedures'
    $tests = "$project.Tests"
    $sample = "$project.Sample"
    $version = ([xml](Get-Content "$project/$project.csproj" -Raw)).Project.PropertyGroup.Version
    $feed = Join-Path (Get-Location) 'publish/packages'
    $cache = Join-Path (Get-Location) ("tmp/verify-" + [guid]::NewGuid().ToString('N'))
    $source = 'https://api.nuget.org/v3/index.json'
    if ($Offline) {
        $source = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    }
    $options = @('-c','Release','--no-restore','-m:1','-p:UseSharedCompilation=false')
    Invoke-VerifiedDotnet restore $tests --source $source '-m:1'
    Invoke-VerifiedDotnet build $tests @options
    $exe = "$tests/bin/Release/net11.0/$tests.dll"
    Invoke-VerifiedDotnet $exe
    if ($PreviousPackage) { Invoke-VerifiedDotnet $exe --previous-package $PreviousPackage }
    if ($Benchmark) { Invoke-VerifiedDotnet $exe --benchmark }
    if (!$SkipApplication) {
        Invoke-VerifiedDotnet restore DataPieMaui.Tests --source $source '-m:1'
        Invoke-VerifiedDotnet build DataPieMaui.Tests @options
        Invoke-VerifiedDotnet DataPieMaui.Tests/bin/Release/net11.0/win-x64/DataPieMaui.Tests.dll --render-ui
    }
    Invoke-VerifiedDotnet pack $project @options -o $feed
    $package = Join-Path $feed "$project.$version.nupkg"
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($file in @('README.md','README.en.md','CHANGELOG.md',"lib/net11.0/$project.xml","lib/net11.0/$project.dll")) {
            if (!$archive.GetEntry($file)) { throw "Missing $file" }
        }
        $reader = [IO.StreamReader]::new($archive.GetEntry("$project.nuspec").Open())
        try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
        if ($metadata.version -ne $version -or $metadata.dependencies.group.targetFramework -ne 'net11.0' -or
            $metadata.dependencies.group.dependency) { throw 'Unexpected package metadata' }
    } finally { $archive.Dispose() }
    # The sample restores from a fresh cache. Check the actual DLL, even if a feed contains the same version.
    Invoke-VerifiedDotnet restore $sample --source $feed --source $source --packages $cache '-m:1'
    Invoke-VerifiedDotnet build $sample @options
    $output = "$sample/bin/Release/net11.0"
    if ((Get-FileHash "$output/$project.dll").Hash -ne (Get-FileHash "$tests/bin/Release/net11.0/$project.dll").Hash) {
        throw 'The packaged DLL differs from the tested DLL'
    }
    Invoke-VerifiedDotnet "$output/$sample.dll"
    Write-Output "Verified $package"
} finally { Pop-Location }
