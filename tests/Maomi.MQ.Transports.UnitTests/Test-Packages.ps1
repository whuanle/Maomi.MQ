param(
    [Parameter(Mandatory)][string]$Feed,
    [Parameter(Mandatory)][string]$Version,
    [string]$DependencySource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
$Feed = (Resolve-Path -LiteralPath $Feed).Path
$work = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ("maomi-packages-" + [guid]::NewGuid().ToString('N')))
Write-Host "Smoke test projects and logs in $work"

function Test-MaomiPackages {
    param([string]$Name, [string[]]$Packages, [string]$Source, [string[]]$Forbidden = @(), [switch]$ExpectConflict)

    $directory = New-Item -ItemType Directory (Join-Path $work $Name)
    $references = foreach ($id in $Packages) {
        $package, $release = $id.Split('@')
        if (!$release) {
            $release = $Version
            if (!(Test-Path -LiteralPath "$Feed/$package.$release.nupkg")) { throw "Missing $package $release" }
        }
        "<PackageReference Include=""$package"" Version=""[$release]"" />"
    }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net8.0;net9.0;net10.0;net11.0</TargetFrameworks>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    $($references -join [Environment]::NewLine)
  </ItemGroup>
</Project>
"@ | Set-Content "$directory/Probe.csproj"
    $Source | Set-Content "$directory/Probe.cs"
    $log = "$directory/build.log"
    dotnet build "$directory/Probe.csproj" -c Release --source $Feed --source $DependencySource -p:NuGetAudit=false *> $log
    if ($ExpectConflict) {
        if (!$LASTEXITCODE -or !(Select-String -LiteralPath $log -SimpleMatch 'MAOMIMQ001' -Quiet)) {
            throw "Expected MAOMIMQ001 in $log"
        }
    } elseif ($LASTEXITCODE) {
        Get-Content $log -Tail 10
        throw "Failed $Name"
    } else {
        $assets = Get-Content "$directory/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
        foreach ($target in $assets.targets.Keys) {
            foreach ($lib in $assets.targets[$target].Keys) {
                $id = $lib.Split('/')[0]
                foreach ($pattern in $Forbidden) {
                    if ($id -like $pattern) { throw "$Name on $target unexpectedly pulled $lib" }
                }
            }
        }
    }
    Write-Host "Passed $Name"
}

$rabbit = 'Maomi.MQ.RabbitMQ'
$kafka = 'Maomi.MQ.Kafka'
$pulsar = 'Maomi.MQ.Pulsar'
$otel = 'Maomi.MQ.Instrumentation'
$codec = 'Maomi.MQ.Message.MessagePack'
$noRabbit = @('RabbitMQ.Client', 'Maomi.MQ.Core', 'Maomi.MQ.Rabbit*', 'Maomi.MQ.Transaction*', 'Paramore.Fences')
$independent = $noRabbit + @('Maomi.MQ.Primitives', 'Yitter.IdGenerator')
$source = 'using Maomi.MQ; public class Probe { public Type[] Types => [typeof(IMessagePublisher), typeof(IIdProvider), typeof(IMessageSerializer)]; }'
Test-MaomiPackages Rabbit @($rabbit) $source @('DotPulsar', 'Confluent.Kafka')
Test-MaomiPackages Kafka @($kafka) 'using Maomi.MQ; public class Logs : IKafkaBatchConsumer<string, byte[]> { public Task ConsumeAsync(KafkaBatchContext<string, byte[]> batch, CancellationToken token) => Task.CompletedTask; }' ($independent + 'DotPulsar')
Test-MaomiPackages Pulsar @($pulsar) 'using Maomi.MQ; public class Events : IPulsarConsumer<string> { public Task ConsumeAsync(PulsarConsumeContext<string> delivery) => delivery.AcknowledgeAsync(); }' ($independent + 'Confluent.Kafka')
Test-MaomiPackages Instrumentation @($otel) 'using OpenTelemetry.Trace; public class Trace { public void Add(TracerProviderBuilder b) => b.AddMaomiMQInstrumentation(); }' ($independent + 'DotPulsar' + 'Confluent.Kafka')
Test-MaomiPackages Together @($rabbit, $kafka, $pulsar, $otel, $codec) 'using Maomi.MQ; using Microsoft.Extensions.DependencyInjection; public class App { public void Add(IServiceCollection s) => s.AddMaomiMQ(o => o.Rabbit = _ => { }, []).AddMaomiKafka("events", o => o.Client.BootstrapServers = "localhost:9092").AddMaomiPulsar("events", _ => { }); }'
Test-MaomiPackages Serializers @($codec, 'Maomi.MQ.Message.Protobuf', 'Maomi.MQ.Message.Protobuf-net', 'Maomi.MQ.Message.Thrift') 'using Maomi.MQ; public class Codec { public IMessageSerializer Create() => new MessagePackSerializer(); }' ($noRabbit + 'DotPulsar' + 'Confluent.Kafka')
Test-MaomiPackages LegacyWithTopicClients @("$rabbit@2.3.0", $kafka, $pulsar) $source @('Maomi.MQ.Primitives')
Test-MaomiPackages LegacyConflict @("$rabbit@2.3.0", $codec) $source -ExpectConflict
Test-MaomiPackages CoreUpgrade @("$rabbit@2.3.0", 'Maomi.MQ.Core', $codec) $source
