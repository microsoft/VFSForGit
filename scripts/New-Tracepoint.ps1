[CmdletBinding()]
param(
    [string]$CatalogPath,
    [ValidateRange(1, 2147483647)]
    [int]$Count = 1,
    [ValidateRange(1, 2147483647)]
    [int]$MinimumId = 10000
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$CatalogPath) {
    $CatalogPath = Join-Path $root '..\out\tracepoints-Debug-x64.json'
}
if (!(Test-Path -LiteralPath $CatalogPath -PathType Leaf)) {
    throw 'Export the current compiled catalog with scripts\Export-Tracepoints.ps1 before allocating IDs.'
}
$CatalogPath = (Resolve-Path -LiteralPath $CatalogPath).ProviderPath
$parsed = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($CatalogPath))
$sites = @(foreach ($site in $parsed) { $site })
if ($sites.Count -eq 0) {
    throw 'The generated tracepoint catalog is empty.'
}

$next = [long]$MinimumId
foreach ($site in $sites) {
    if ($null -eq $site -or ($site.Id -isnot [int] -and $site.Id -isnot [long]) -or $site.Id -le 0 -or $site.Id -gt [int]::MaxValue) {
        throw 'The generated catalog contains an invalid Int32 tracepoint ID.'
    }
    $next = [Math]::Max($next, [long]$site.Id + 1)
}

foreach ($line in [IO.File]::ReadAllLines((Join-Path $root 'RetiredTracepointIds.txt'))) {
    if (![string]::IsNullOrWhiteSpace($line) -and !$line.StartsWith('#')) {
        $retired = [int]::Parse($line, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture)
        if ($retired -le 0) { throw 'The retired-ID ledger contains a non-positive ID.' }
        $next = [Math]::Max($next, [long]$retired + 1)
    }
}

if ($next + [long]$Count - 1 -gt [int]::MaxValue) {
    throw 'No tracepoint IDs remain in the requested Int32 range.'
}
for ($offset = 0; $offset -lt $Count; ++$offset) {
    ([int]($next + $offset)).ToString([Globalization.CultureInfo]::InvariantCulture)
}
