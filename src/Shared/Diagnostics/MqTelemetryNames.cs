// <copyright file="MqTelemetryNames.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Diagnostics;

/// <summary>
/// Compile-time source names shared by the producers of telemetry and their subscribers.<br />
/// 遥测数据的发布方和订阅方共用的编译期名称常量.
/// </summary>
internal static class MqTelemetryNames
{
    /// <summary>
    /// Original RabbitMQ activity sources, including pre-existing dashboards.<br />
    /// RabbitMQ 原有的链路追踪源名称，兼容已有监控面板.
    /// </summary>
    public const string MaomiMQ = "Maomi.MQ";

    /// <summary>
    /// Event bus activity source.<br />
    /// 事件总线的链路追踪源名称.
    /// </summary>
    public const string EventBus = "Maomi.MQ.EventBus";

    /// <summary>
    /// Publisher activity source and meter.<br />
    /// 发布端的链路追踪源和指标计量器名称.
    /// </summary>
    public const string Publisher = "Maomi.MQ.Publisher";

    /// <summary>
    /// Consumer activity source and meter.<br />
    /// 消费端的链路追踪源和指标计量器名称.
    /// </summary>
    public const string Consumer = "Maomi.MQ.Consumer";

    /// <summary>
    /// Consumer fallback activity source.<br />
    /// 消费失败回退处理的链路追踪源名称.
    /// </summary>
    public const string Fallback = "Maomi.MQ.Fallback";

    /// <summary>
    /// Consumer execution activity source.<br />
    /// 消费者执行时的链路追踪源名称.
    /// </summary>
    public const string Execute = "Maomi.MQ.Execute";

    /// <summary>
    /// Consumer retry activity source.<br />
    /// 消费者重试时的链路追踪源名称.
    /// </summary>
    public const string Retry = "Maomi.MQ.Retry";

    /// <summary>
    /// Event bus execution activity source.<br />
    /// 事件总线执行时的链路追踪源名称.
    /// </summary>
    public const string EventBusExecute = "Maomi.MQ.EventBus.Execute";

    /// <summary>
    /// Legacy publisher enrichment listener.<br />
    /// 旧版发布端补充诊断信息时使用的监听器名称.
    /// </summary>
    public const string PublisherListener = "MaomiMQPublisherHandlerDiagnosticListener";

    /// <summary>
    /// Legacy consumer enrichment listener.<br />
    /// 旧版消费端补充诊断信息时使用的监听器名称.
    /// </summary>
    public const string ConsumerListener = "MaomiMQConsumerHandlerDiagnosticListener";

    /// <summary>
    /// Kafka activity source and meter.<br />
    /// Kafka 的链路追踪源和指标计量器名称.
    /// </summary>
    public const string Kafka = "Maomi.MQ.Kafka";

    /// <summary>
    /// Pulsar activity source and meter.<br />
    /// Pulsar 的链路追踪源和指标计量器名称.
    /// </summary>
    public const string Pulsar = "Maomi.MQ.Pulsar";
}
