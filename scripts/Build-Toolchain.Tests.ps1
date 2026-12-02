$rootCases = foreach ($entryPoint in @('MSBuild', 'Build.bat')) {
    foreach ($case in @(
        @{ Name = 'installed tool with conflicting root'; Installed = $true; RootDefined = $true; PathOnly = $false },
        @{ Name = 'installed tool without inherited root'; Installed = $true; RootDefined = $false; PathOnly = $false },
        @{ Name = 'standalone tool with external root'; Installed = $false; RootDefined = $true; PathOnly = $false }
    )) {
        @{ EntryPoint = $entryPoint; Name = $case.Name; Installed = $case.Installed; RootDefined = $case.RootDefined; PathOnly = $case.PathOnly }
    }
}
$rootCases += @{ EntryPoint = 'MSBuild'; Name = 'standalone PATH tool with external root'; Installed = $false; RootDefined = $true; PathOnly = $true }

BeforeAll {
    $repo = Split-Path $PSScriptRoot -Parent
    $targets = [Security.SecurityElement]::Escape((Join-Path $repo 'Directory.Build.targets'))
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source

    function Invoke-ProbeProcess {
        param([string]$FileName, [string[]]$Arguments, [hashtable]$Environment = @{})

        $start = [Diagnostics.ProcessStartInfo]::new($FileName)
        $start.WorkingDirectory = $repo
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($argument in $Arguments) {
            $start.ArgumentList.Add($argument)
        }
        foreach ($key in $Environment.Keys) {
            if ($null -eq $Environment[$key]) {
                [void]$start.Environment.Remove($key)
            } else {
                $start.Environment[$key] = $Environment[$key]
            }
        }

        $process = [Diagnostics.Process]::Start($start)
        try {
            $process.StandardInput.Close()
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            if (-not $process.WaitForExit(60000)) {
                $process.Kill($true)
                $process.WaitForExit()
                throw "Build probe timed out: $FileName"
            }
            $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
            if ($process.ExitCode -ne 0) {
                throw "Build probe failed ($($process.ExitCode)): $output"
            }
            return $output
        } finally {
            $process.Dispose()
        }
    }

    $stub = Join-Path $TestDrive 'stub'
    [void](New-Item -ItemType Directory -Path $stub)
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>vcpkg</AssemblyName>
  </PropertyGroup>
</Project>
'@ | Set-Content (Join-Path $stub 'vcpkg.csproj')
    @'
using System;
using System.IO;
using System.Text.Json;

File.AppendAllText(
    Environment.GetEnvironmentVariable("VFS_TEST_VCPKG_LOG"),
    JsonSerializer.Serialize(new { Arguments = args, Root = Environment.GetEnvironmentVariable("VCPKG_ROOT") }) + Environment.NewLine);
'@ | Set-Content (Join-Path $stub 'Program.cs')
    '<configuration><packageSources><clear /></packageSources></configuration>' |
        Set-Content (Join-Path $stub 'NuGet.Config')
    $stubOutput = Join-Path $stub 'bin'
    $null = Invoke-ProbeProcess $dotnet @('build', (Join-Path $stub 'vcpkg.csproj'), '-o', $stubOutput, '--nologo', '-v:quiet',
        '--configfile', (Join-Path $stub 'NuGet.Config'))

    function New-VcpkgFixture {
        param([bool]$Installed, [bool]$RootDefined)

        $directory = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $tool = Join-Path $directory 'tool with spaces'
        [void](New-Item -ItemType Directory -Path $tool -Force)
        Copy-Item (Join-Path $stubOutput '*') $tool
        if ($Installed) {
            New-Item -ItemType File -Path (Join-Path $tool '.vcpkg-root') | Out-Null
        }
        $externalRoot = Join-Path $directory 'external root'
        [void](New-Item -ItemType Directory -Path $externalRoot)
        New-Item -ItemType File -Path (Join-Path $externalRoot '.vcpkg-root') | Out-Null
        $log = Join-Path $directory 'calls.jsonl'
        return @{
            Directory = $directory
            Tool = $tool
            Log = $log
            Environment = @{
                VCPKG_ROOT = $(if ($RootDefined) { $externalRoot } else { $null })
                VCPKG_INSTALLATION_ROOT = $tool
                VFS_TEST_VCPKG_LOG = $log
                PATH = "$tool;$env:PATH"
            }
        }
    }
}

Describe 'vcpkg root selection' {
    It '<EntryPoint>: <Name>' -ForEach $rootCases {
        param($EntryPoint, $Name, $Installed, $RootDefined, $PathOnly)

        $fixture = New-VcpkgFixture $Installed $RootDefined
        $directory = $fixture.Directory
        if ($EntryPoint -eq 'MSBuild') {
            foreach ($path in @('dynamic\x64-windows-dynamic\bin\git2.dll', 'static\x64-windows-static-aot\lib\git2.lib')) {
                $marker = Join-Path "$directory\out\vcpkg_installed" $path
                [void](New-Item -ItemType Directory -Path (Split-Path $marker) -Force)
                New-Item -ItemType File -Path $marker | Out-Null
            }
            '{"name":"root-probe","version-string":"0.0"}' | Set-Content "$directory\vcpkg.json"
            $escapedDirectory = [Security.SecurityElement]::Escape($directory)
            @"
<Project>
  <PropertyGroup>
    <RepoSrcPath>$escapedDirectory\</RepoSrcPath>
    <RepoOutPath>$escapedDirectory\out\</RepoOutPath>
    <VfsArch>x64</VfsArch>
  </PropertyGroup>
  <Import Project="$targets" />
</Project>
"@ | Set-Content "$directory\GVFS.Common.csproj"
            $arguments = @('msbuild', "$directory\GVFS.Common.csproj", '-t:_RestoreVcpkgDependencies', '-v:quiet')
            if ($PathOnly) {
                $fixture.Environment.VCPKG_INSTALLATION_ROOT = $null
                $arguments += '-p:_VcpkgExe=vcpkg'
            }
            $null = Invoke-ProbeProcess $dotnet $arguments $fixture.Environment
        } else {
            $build = Get-Content (Join-Path $PSScriptRoot 'Build.bat') -Raw
            $label = [regex]::Match($build, '(?m)^:FOUND_VCPKG\r?$')
            $label.Success | Should -BeTrue
            $first = $label.Index
            $last = $build.IndexOf(':VCPKG_DONE', $first)
            $first | Should -BeGreaterOrEqual 0
            $last | Should -BeGreaterThan $first
            $block = $build.Substring($first, $last - $first)
            @"
@echo off
setlocal
set "VCPKG_EXEC=$($fixture.Tool)\vcpkg.exe"
set "VFS_OUTDIR=$directory\out"
set "VFS_SRCDIR=$repo"
set "ARCH=x64"
$block
exit /b 0
:ERROR
exit /b 1
"@ | Set-Content "$directory\probe.cmd"
            $null = Invoke-ProbeProcess $env:ComSpec @('/d', '/c', "$directory\probe.cmd") $fixture.Environment
        }

        $calls = @(Get-Content $fixture.Log | ForEach-Object { $_ | ConvertFrom-Json })
        $calls.Count | Should -Be 2
        for ($i = 0; $i -lt $calls.Count; $i++) {
            $calls[$i].Root | Should -Be $fixture.Environment.VCPKG_ROOT
            $rootArguments = @($calls[$i].Arguments | Where-Object { $_.StartsWith('--vcpkg-root=') })
            if ($Installed) {
                $rootArguments.Count | Should -Be 1
                [IO.Path]::GetFullPath($rootArguments[0].Substring('--vcpkg-root='.Length)).TrimEnd('\') |
                    Should -Be $fixture.Tool
            } else {
                $rootArguments.Count | Should -Be 0
            }
            $tripletIndex = [Array]::IndexOf($calls[$i].Arguments, '--triplet')
            $tripletIndex | Should -BeGreaterOrEqual 0
            $calls[$i].Arguments[$tripletIndex + 1] |
                Should -Be @('x64-windows-static-aot', 'x64-windows-dynamic')[$i]
        }
    }
}

Describe 'optional ATL library search path' {
    It '<Platform>: installed=<Installed>' -ForEach @(
        @{ Platform = 'x64'; Installed = $true },
        @{ Platform = 'x64'; Installed = $false },
        @{ Platform = 'ARM64'; Installed = $true },
        @{ Platform = 'ARM64'; Installed = $false }
    ) {
        param($Platform, $Installed)

        $directory = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        [void](New-Item -ItemType Directory -Path $directory)
        $atl = "$directory\tool\atlmfc\lib\$Platform"
        if ($Installed) {
            [void](New-Item -ItemType Directory -Path $atl -Force)
        }
        $escapedDirectory = [Security.SecurityElement]::Escape($directory)
        @"
<Project>
  <PropertyGroup>
    <Platform>$Platform</Platform>
    <VCToolsInstallDir>$escapedDirectory\tool\</VCToolsInstallDir>
    <LibraryPath>$escapedDirectory\first;$escapedDirectory\tool\atlmfc\lib\$Platform;$escapedDirectory\unrelated-missing</LibraryPath>
  </PropertyGroup>
  <Import Project="$targets" />
  <Target Name="Probe" DependsOnTargets="_RemoveMissingAtlLibraryPath">
    <WriteLinesToFile File="$escapedDirectory\paths.txt" Lines="`$(LibraryPath)" Overwrite="true" />
  </Target>
</Project>
"@ | Set-Content "$directory\probe.vcxproj"
        $null = Invoke-ProbeProcess $dotnet @('msbuild', "$directory\probe.vcxproj", '-t:Probe', '-v:quiet')
        $expected = @("$directory\first")
        if ($Installed) {
            $expected += $atl
        }
        $expected += "$directory\unrelated-missing"
        @(Get-Content "$directory\paths.txt") | Should -Be $expected
    }
}
