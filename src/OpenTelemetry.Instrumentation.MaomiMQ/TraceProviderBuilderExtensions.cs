// <copyright file="TraceProviderBuilderExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Diagnostics;
using OpenTelemetry.Instrumentation.MaomiMQ;
using OpenTelemetry.Metrics;

// ReSharper disable once CheckNamespace
namespace OpenTelemetry.Trace;

/// <summary>Registers Maomi.MQ telemetry by source name without loading any messaging client.</summary>
public static class TraceProviderBuilderExtensions
{
    /// <summary>Collects traces for all supported messaging systems.</summary>
    /// <param name="builder">The tracing pipeline to configure.</param>
    /// <returns>The configured builder.</returns>
    public static TracerProviderBuilder AddMaomiMQInstrumentation(
        this TracerProviderBuilder builder) => AddMaomiMQInstrumentation(builder, configure: null);

    /// <summary>Collects traces from the selected messaging systems and any additional sources.</summary>
    /// <param name="builder">The tracing pipeline to configure.</param>
    /// <param name="configure">Selects sources and optional RabbitMQ enrichment.</param>
    /// <returns>The configured builder.</returns>
    public static TracerProviderBuilder AddMaomiMQInstrumentation(
        this TracerProviderBuilder builder,
        Action<MaomiMQInstrumentationOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new MaomiMQInstrumentationOptions();
        configure?.Invoke(options);
        ValidateSystems(options.Systems);

        if (options.Systems.HasFlag(MaomiMQSystems.RabbitMQ))
        {
            builder.AddSource(
                MqTelemetryNames.MaomiMQ,
                MqTelemetryNames.EventBus,
                MqTelemetryNames.Publisher,
                MqTelemetryNames.Consumer,
                MqTelemetryNames.Execute,
                MqTelemetryNames.Retry,
                MqTelemetryNames.Fallback,
                MqTelemetryNames.EventBusExecute);

            if (options.Enrich != null || options.RecordException)
            {
                builder.AddInstrumentation(() => new MaomiMQInstrumentation(options));
            }
        }

        if (options.Systems.HasFlag(MaomiMQSystems.Kafka))
        {
            builder.AddSource(MqTelemetryNames.Kafka);
        }

        if (options.Systems.HasFlag(MaomiMQSystems.Pulsar))
        {
            builder.AddSource(MqTelemetryNames.Pulsar);
        }

        foreach (var source in options.Sources)
        {
            builder.AddSource(source);
        }

        return builder;
    }

    /// <summary>Collects metrics for all supported messaging systems.</summary>
    /// <param name="builder">The metrics pipeline to configure.</param>
    /// <returns>The configured builder.</returns>
    public static MeterProviderBuilder AddMaomiMQInstrumentation(this MeterProviderBuilder builder)
        => builder.AddMaomiMQInstrumentation(MaomiMQSystems.All);

    /// <summary>Collects metrics from the selected messaging systems.</summary>
    /// <param name="builder">The metrics pipeline to configure.</param>
    /// <param name="systems">A combination of messaging systems to collect.</param>
    /// <returns>The configured builder.</returns>
    public static MeterProviderBuilder AddMaomiMQInstrumentation(this MeterProviderBuilder builder, MaomiMQSystems systems)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateSystems(systems);

        if (systems.HasFlag(MaomiMQSystems.RabbitMQ))
        {
            builder.AddMeter(MqTelemetryNames.Publisher, MqTelemetryNames.Consumer);
        }

        if (systems.HasFlag(MaomiMQSystems.Kafka))
        {
            builder.AddMeter(MqTelemetryNames.Kafka);
        }

        if (systems.HasFlag(MaomiMQSystems.Pulsar))
        {
            builder.AddMeter(MqTelemetryNames.Pulsar);
        }

        return builder;
    }

    private static void ValidateSystems(MaomiMQSystems systems)
    {
        if ((systems & ~MaomiMQSystems.All) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(systems), systems, "Unknown Maomi.MQ system.");
        }
    }
}
