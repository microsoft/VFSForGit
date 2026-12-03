BeforeAll {
    $repoRoot = Split-Path $PSScriptRoot -Parent
    $targetsPath = [System.Security.SecurityElement]::Escape((Join-Path $repoRoot 'Directory.Build.targets'))
    $fixtureRoot = Join-Path $TestDrive 'compiler-warning-policy'
    [void][System.IO.Directory]::CreateDirectory($fixtureRoot)
    $projectPath = Join-Path $fixtureRoot 'WarningPolicy.csproj'

    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
  </PropertyGroup>
  <Import Project="__TARGETS_PATH__" />
  <Target Name="VerifyRestoredPolicy" AfterTargets="Build">
    <Error Condition="'$(TreatWarningsAsErrors)' != 'false'" Text="The compiler warning policy leaked past compilation." />
    <Warning Code="POLICY0001" Text="Non-compiler warning remains a warning." />
  </Target>
</Project>
'@.Replace('__TARGETS_PATH__', $targetsPath) | Set-Content -LiteralPath $projectPath

    @'
#if COMPILER_WARNING
#warning Intentional compiler-warning test.
#endif
public static class WarningPolicyCanary
{
#if ANALYZER_WARNING
    public static void Read(System.IO.Stream stream)
    {
        stream.Read(new byte[4], 0, 4);
    }
#endif
}
'@ | Set-Content -LiteralPath (Join-Path $fixtureRoot 'Warning.cs')

    Push-Location $repoRoot
    try {
        $restoreOutput = dotnet restore $projectPath --configfile (Join-Path $repoRoot 'nuget.config') --nologo 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Warning-policy fixture restore failed: $($restoreOutput -join [Environment]::NewLine)"
        }
    } finally {
        Pop-Location
    }

    function Invoke-CompilerWarningBuild {
        param(
            [bool]$Enabled,
            [string]$Constant
        )

        $previousExitCode = $LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference = $false
        Push-Location $repoRoot
        try {
            $output = dotnet build $projectPath --no-restore --nologo -t:Rebuild -v:quiet `
                "-p:TreatCompilerWarningsAsErrors=$Enabled" "-p:DefineConstants=$Constant" 2>&1
            $exitCode = $LASTEXITCODE
        } finally {
            Pop-Location
            # Expected compiler failures must not change the workflow shell's exit code.
            $global:LASTEXITCODE = $previousExitCode
        }

        return [pscustomobject]@{
            ExitCode = $exitCode
            Output = $output -join [Environment]::NewLine
        }
    }
}

Describe 'C# compiler and analyzer warning policy' {
    It 'Applies gate <Enabled> to <Diagnostic>' -ForEach @(
        @{ Enabled = $false; Constant = 'COMPILER_WARNING'; Diagnostic = 'CS1030' }
        @{ Enabled = $true; Constant = 'COMPILER_WARNING'; Diagnostic = 'CS1030' }
        @{ Enabled = $false; Constant = 'ANALYZER_WARNING'; Diagnostic = 'CA2022' }
        @{ Enabled = $true; Constant = 'ANALYZER_WARNING'; Diagnostic = 'CA2022' }
    ) {
        $result = Invoke-CompilerWarningBuild -Enabled $Enabled -Constant $Constant
        if ($Enabled) {
            $result.ExitCode | Should -Not -Be 0
            $result.Output | Should -Match "error ${Diagnostic}:"
        } else {
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match "warning ${Diagnostic}:"
        }
    }

    It 'Restores the original policy and permits non-compiler warnings' {
        $result = Invoke-CompilerWarningBuild -Enabled $true
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'warning POLICY0001:'
    }
}
