// <copyright file="MaomiMQSystems.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace OpenTelemetry.Instrumentation.MaomiMQ;

/// <summary>Maomi.MQ telemetry sources to collect.</summary>
[Flags]
public enum MaomiMQSystems
{
    /// <summary>Disable built-in sources.</summary>
    None = 0,

    /// <summary>Original RabbitMQ sources, including the event bus.</summary>
    RabbitMQ = 1,

    /// <summary>Kafka sources.</summary>
    Kafka = 2,

    /// <summary>Pulsar sources.</summary>
    Pulsar = 4,

    /// <summary>All built-in sources.</summary>
    All = RabbitMQ | Kafka | Pulsar,
}
