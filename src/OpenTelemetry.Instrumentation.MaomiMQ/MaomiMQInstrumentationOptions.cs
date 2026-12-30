// <copyright file="MaomiMQInstrumentationOptions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace OpenTelemetry.Instrumentation.MaomiMQ;

/// <summary>
/// Options for <see cref="MaomiMQInstrumentation"/>.
/// </summary>
public class MaomiMQInstrumentationOptions
{
    /// <summary>
    /// Built-in activity sources to collect. Defaults to all supported systems.
    /// </summary>
    public MaomiMQSystems Systems { get; set; } = MaomiMQSystems.All;

    /// <summary>
    /// Additional activity source names, independent of <see cref="Systems"/>.
    /// </summary>
    public List<string> Sources { get; set; } = new List<string>();

    /// <summary>
    /// Gets or sets an action to enrich a RabbitMQ activity from its DiagnosticListener event.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Activity"/>: the activity being enriched.</para>
    /// <para>string: the name of the event.</para>
    /// <para>object: the raw object from which additional information can be extracted to enrich the activity.
    /// The type of this object depends on the event, which is given by the above parameter.</para>
    /// </remarks>
    public Action<Activity, string, object>? Enrich { get; set; }

    /// <summary>
    /// Enables recording exception payloads from RabbitMQ DiagnosticListener events.
    /// Providers may also record exceptions directly on their own activities.
    /// </summary>
    /// <remarks>
    /// https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/trace/semantic_conventions/exceptions.md.
    /// </remarks>
    public bool RecordException { get; set; }
}
