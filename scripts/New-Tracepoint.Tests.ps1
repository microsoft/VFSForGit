BeforeAll {
    $allocatorSource = Join-Path $PSScriptRoot 'New-Tracepoint.ps1'
}

Describe 'Sequential tracepoint allocation' {
    BeforeEach {
        $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $scripts = Join-Path $root 'scripts'
        [void][IO.Directory]::CreateDirectory($scripts)
        $allocator = Join-Path $scripts 'New-Tracepoint.ps1'
        Copy-Item -LiteralPath $allocatorSource -Destination $allocator
        $ledger = Join-Path $root 'RetiredTracepointIds.txt'
        [IO.File]::WriteAllText($ledger, "# Retired IDs`n")
        $catalog = Join-Path $root 'catalog.json'
        [IO.File]::WriteAllText($catalog, '[{"Id":10000}]')
    }

    It 'suggests a consecutive range without changing the catalog or retired ledger' {
        (& $allocator -CatalogPath $catalog -Count 3) | Should -Be @('10001', '10002', '10003')
        [IO.File]::ReadAllText($catalog) | Should -BeExactly '[{"Id":10000}]'
        [IO.File]::ReadAllText($ledger) | Should -BeExactly "# Retired IDs`n"
    }

    It 'reads every entry in a multi-site catalog' {
        [IO.File]::WriteAllText($catalog, '[{"Id":10001},{"Id":10819},{"Id":10000}]')
        (& $allocator -CatalogPath $catalog -Count 2) | Should -Be @('10820', '10821')
    }

    It 'does not reuse retired IDs or gaps' {
        [IO.File]::WriteAllText($ledger, "10002`n10000")
        (& $allocator -CatalogPath $catalog) | Should -BeExactly '10003'
    }

    It 'respects a range coordinated with another PR' {
        (& $allocator -CatalogPath $catalog -MinimumId 11000 -Count 2) | Should -Be @('11000', '11001')
    }

    It 'reports exhaustion without changing the retired ledger' {
        [IO.File]::WriteAllText($ledger, '2147483647')
        { & $allocator -CatalogPath $catalog } | Should -Throw '*No tracepoint IDs remain*'
        [IO.File]::ReadAllText($ledger) | Should -BeExactly '2147483647'
    }

    It 'requires a generated catalog rather than silently assuming an empty active set' {
        { & $allocator -CatalogPath (Join-Path $root 'missing.json') } | Should -Throw '*Export the current compiled catalog*'
    }

    It 'resolves a relative catalog from the PowerShell location, not the BCL directory' {
        $other = Join-Path $root 'other'
        [void][IO.Directory]::CreateDirectory($other)
        [IO.File]::WriteAllText((Join-Path $other 'catalog.json'), '[{"Id":20000}]')
        $previousDirectory = [Environment]::CurrentDirectory
        Push-Location $root
        try {
            [Environment]::CurrentDirectory = $other
            (& $allocator -CatalogPath .\catalog.json) | Should -BeExactly '10001'
        }
        finally {
            [Environment]::CurrentDirectory = $previousDirectory
            Pop-Location
        }
    }

    It 'rejects unusable catalog <Json>' -ForEach @(
        @{ Json = '[]'; Expected = '*catalog is empty*' }
        @{ Json = '[{"Id":2147483648}]'; Expected = '*invalid Int32*' }
        @{ Json = '[{"Id":0}]'; Expected = '*invalid Int32*' }
        @{ Json = '[{"Id":-1}]'; Expected = '*invalid Int32*' }
        @{ Json = '[{"Id":null}]'; Expected = '*invalid Int32*' }
        @{ Json = '[{"Id":"10000"}]'; Expected = '*invalid Int32*' }
    ) {
        [IO.File]::WriteAllText($catalog, $Json)
        { & $allocator -CatalogPath $catalog } | Should -Throw $Expected
    }

    It 'rejects malformed retired entry <Entry>' -ForEach @(@{ Entry = '0' }, @{ Entry = '-1' }, @{ Entry = ' 12' }) {
        [IO.File]::WriteAllText($ledger, $Entry)
        { & $allocator -CatalogPath $catalog } | Should -Throw
    }

    It 'handles the final valid range and rejects one additional ID' {
        [IO.File]::WriteAllText($catalog, '[{"Id":2147483645}]')
        (& $allocator -CatalogPath $catalog -Count 2) | Should -Be @('2147483646', '2147483647')
        { & $allocator -CatalogPath $catalog -Count 3 } | Should -Throw '*No tracepoint IDs remain*'
    }

    It 'does not let a coordinated minimum lower the observed maximum' {
        (& $allocator -CatalogPath $catalog -MinimumId 1) | Should -BeExactly '10001'
    }
}
