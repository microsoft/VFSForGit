[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64',
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$out = [IO.Path]::GetFullPath((Join-Path $root '..\out'))
$toolProject = Join-Path $root 'GVFS\GVFS.TracepointCatalog\GVFS.TracepointCatalog.csproj'
dotnet build $toolProject -c $Configuration --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'The tracepoint catalog tool build failed.' }

if (!$OutputPath) {
    $OutputPath = Join-Path $out "tracepoints-$Configuration-$Arch.json"
}

# Read compiler metadata, not trimmed/AOT publish output. Build every producer first.
$projects = 'GVFS.Common', 'GVFS.Platform.Windows', 'GVFS.Virtualization', 'GVFS', 'GVFS.Mount', 'GVFS.Hooks', 'GVFS.Service', 'FastFetch', 'GVFS.PerfProfiling', 'GVFS.UnitTests', 'GVFS.CommandLine.Tests', 'GVFS.FunctionalTests'
$assemblies = foreach ($project in $projects) {
    $assembly = Join-Path $out "$project\bin\$Configuration\net10.0-windows10.0.17763.0\win-$Arch\$project.dll"
    if (!(Test-Path -LiteralPath $assembly -PathType Leaf)) {
        throw "Build $project before catalog export. Missing assembly: $assembly"
    }
    $assembly
}

$tool = Join-Path $out "GVFS.TracepointCatalog\bin\$Configuration\net10.0\GVFS.TracepointCatalog.dll"
dotnet $tool $OutputPath @assemblies
if ($LASTEXITCODE -ne 0) { throw 'Tracepoint catalog validation failed.' }
