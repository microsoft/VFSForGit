[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\..\out\BrokerUpgrade'),
    [switch]$PlanOnly,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = Split-Path $PSScriptRoot -Parent

function Get-NextPackageVersion([version]$Version) {
    $parts = @($Version.Major, $Version.Minor, $Version.Build, $Version.Revision)
    for ($index = 3; $index -ge 0; --$index) {
        if ($parts[$index] -lt 65535) {
            ++$parts[$index]
            return [version]($parts -join '.')
        }
        $parts[$index] = 0
    }
    throw "No PE version remains after $Version."
}

function Assert-DebugFixtureResult([xml]$Result, [string]$Fixture) {
    $suite = $Result.SelectSingleNode("//test-suite[@type='TestFixture' and @fullname='$Fixture']")
    if ([int]$Result.'test-run'.passed -le 0 -or [int]$Result.'test-run'.failed -ne 0 -or
        [int]$Result.'test-run'.skipped -ne 0 -or -not $suite -or $suite.result -ne 'Passed' -or
        $suite.SelectNodes('.//test-case').Count -eq 0) {
        throw "The Debug runner did not execute and pass fixture '$Fixture'."
    }
    foreach ($case in $Result.SelectNodes('//test-case')) {
        if ($case.result -ne 'Passed') { throw "The Debug runner skipped, ignored, or failed '$($case.name)'." }
    }
    if ($Fixture -eq 'GVFS.UnitTests.Service.UpdateSignatureVerifierTests' -and
        -not $suite.SelectSingleNode(".//test-case[@name='ExplicitMachineOptInAcceptsUnsignedFileWithWarning' and @result='Passed']")) {
        throw 'The Debug-only unsigned acceptance sentinel did not execute and pass.'
    }
}

if ($SelfTest) {
    $fixture = 'GVFS.UnitTests.Service.UpdateSignatureVerifierTests'
    $sentinel = 'ExplicitMachineOptInAcceptsUnsignedFileWithWarning'
    $passed = "<test-run passed='1' failed='0' skipped='0'><test-suite type='TestFixture' fullname='$fixture' result='Passed'><test-case name='$sentinel' result='Passed'/></test-suite></test-run>"
    Assert-DebugFixtureResult ([xml]$passed) $fixture
    foreach ($invalid in @(
        $passed.Replace("passed='1'", "passed='0'"),
        $passed.Replace($fixture, 'Other.Fixture'),
        $passed.Replace($sentinel, 'ReleaseOnlyTest'),
        $passed.Replace("<test-case name='$sentinel' result='Passed'/>", ''),
        $passed.Replace("skipped='0'", "skipped='1'"),
        $passed.Replace("name='$sentinel' result='Passed'", "name='$sentinel' result='Skipped' label='Ignored'"),
        $passed.Replace('</test-suite>', "<test-case name='IgnoredChild' result='Skipped' label='Ignored'/></test-suite>")
    )) {
        $rejected = $false
        try { Assert-DebugFixtureResult ([xml]$invalid) $fixture } catch { $rejected = $true }
        if (-not $rejected) { throw 'A negative Debug fixture gate probe passed.' }
    }
    Write-Host 'PASS: Debug fixture identity, nonzero execution, Debug-only sentinel, and zero skipped or ignored children.'
    return
}

$policy = Get-Content (Join-Path $source 'GVFS\GVFS.Service\Updates\PackageAuthorizationPolicy.cs') -Raw
$floorMatch = [regex]::Match($policy, 'CompiledSecurityFloor\s*=>\s*new Version\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)')
if (-not $floorMatch.Success) {
    throw 'Cannot read the compiled security floor. Update the version parser before this test runs.'
}
$floor = [version](($floorMatch.Groups[1..4].Value) -join '.')
[xml]$versionProps = Get-Content (Join-Path $source 'Version.props') -Raw
$baseline = [version]$versionProps.Project.PropertyGroup.GVFSVersion.InnerText
if ($floor -gt $baseline) { $baseline = $floor }
$oldVersion = Get-NextPackageVersion $baseline
$newVersion = Get-NextPackageVersion $oldVersion
$plan = [ordered]@{
    Configuration = 'Debug'
    Architecture = 'x64'
    SecurityFloor = $floor.ToString()
    OldVersion = $oldVersion.ToString()
    NewVersion = $newVersion.ToString()
}
if ($PlanOnly) {
    $plan | ConvertTo-Json
    return
}

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Installer builds for this scenario require a GitHub-hosted x64 Windows runner. Use -PlanOnly for local inspection.'
}

$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $output | Out-Null
$payload = Join-Path $source '..\out\GVFS.Payload\bin\Debug\win-x64'
$executables = @(
    'GVFS.exe', 'GVFS.Mount.exe', 'GVFS.Hooks.exe', 'GVFS.Service.exe',
    'GitHooksLoader.exe', 'GVFS.ReadObjectHook.exe',
    'GVFS.PostIndexChangedHook.exe', 'GVFS.VirtualFileSystemHook.exe'
)
foreach ($version in @($oldVersion, $newVersion)) {
    # Build.bat exports GVFSVERSION. Version.props preserves that environment value.
    & (Join-Path $PSScriptRoot 'Build.bat') Debug $version.ToString() minimal x64
    if ($LASTEXITCODE -ne 0) { throw "The Debug build for $version failed with exit code $LASTEXITCODE." }
    $installer = Join-Path $source "..\out\GVFS.Installers\bin\Debug\win-x64\SetupGVFS.$version.exe"
    foreach ($file in @($installer) + @($executables | ForEach-Object { Join-Path $payload $_ })) {
        $actual = (Get-Item $file).VersionInfo.FileVersionRaw
        if ($actual -ne $version) {
            throw "Incorrect version stamp in '$file': $actual. Expected $version."
        }
    }
    Copy-Item $installer $output
}

$unitResults = Join-Path $output 'unit-results'
New-Item -ItemType Directory -Force -Path $unitResults | Out-Null
$unitRunner = Join-Path $source '..\out\GVFS.UnitTests\bin\Debug\net10.0-windows10.0.17763.0\win-x64\publish\GVFS.UnitTests.exe'
foreach ($fixture in @(
    'GVFS.UnitTests.Service.InstallerVerifierTests',
    'GVFS.UnitTests.Service.UpdatePayloadTests',
    'GVFS.UnitTests.Service.UpdateSignatureVerifierTests'
)) {
    $resultFile = Join-Path $unitResults "$fixture.xml"
    & $unitRunner "--test=$fixture" "--result=$resultFile"
    if ($LASTEXITCODE -ne 0) { throw "The Debug fixture '$fixture' failed with exit code $LASTEXITCODE." }
    [xml]$result = Get-Content $resultFile -Raw
    Assert-DebugFixtureResult $result $fixture
}

$clientDirectory = Join-Path $output 'client'
dotnet publish (Join-Path $PSScriptRoot 'BrokerUpgradeClient\BrokerUpgradeClient.csproj') `
    -c Debug /p:VfsArch=x64 "/p:GVFSVersion=$newVersion" -o $clientDirectory
if ($LASTEXITCODE -ne 0) { throw "The broker client build failed with exit code $LASTEXITCODE." }
$client = Join-Path $clientDirectory 'BrokerUpgradeClient.exe'
if ((Get-Item $client).VersionInfo.FileVersionRaw -ne $newVersion -or
    (Get-Item $client).VersionInfo.ProductName -eq 'VFS for Git') {
    throw 'The negative product fixture does not have the expected version and distinct product identity.'
}
& $client --self-test
if ($LASTEXITCODE -ne 0) { throw 'The broker client protocol tests failed.' }
$plan | ConvertTo-Json | Set-Content (Join-Path $output 'versions.json') -Encoding utf8
