param(
    [Parameter(Mandatory)]
    [string]$PackagePath
)

$ErrorActionPreference = 'Stop'
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).Path)
try {
    $spec = $zip.Entries | Where-Object Name -Like '*.nuspec'
    $reader = [IO.StreamReader]::new($spec.Open())
    try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }

    $metadata = $xml.package.metadata
    if ($metadata.id -ne 'Maomi.MQ.Instrumentation') { throw 'Unexpected package ID' }
    $groups = $metadata.dependencies.group
    $expected = 'net8.0', 'net9.0', 'net10.0', 'net11.0'
    if (!$groups -or (Compare-Object $expected $groups.targetFramework)) {
        throw "Unexpected dependency groups: $($groups.targetFramework -join ', ')"
    }
    foreach ($group in $groups) {
        $framework = $group.targetFramework
        if (($group.dependency.id -join ',') -ne 'OpenTelemetry.Api') {
            throw "Unexpected dependencies for $framework => $($group.dependency.id -join ', ')"
        }
        if (!$zip.GetEntry("lib/$framework/Maomi.MQ.Instrumentation.dll")) {
            throw "Missing instrumentation assembly for $framework"
        }
    }
    if (!$zip.GetEntry('USAGE.md') -or !$zip.GetEntry('README.md')) { throw 'Missing package documentation' }
    Write-Output "Verified $($metadata.id) $($metadata.version) ($($groups.targetFramework -join ', '))"
} finally {
    $zip.Dispose()
}
