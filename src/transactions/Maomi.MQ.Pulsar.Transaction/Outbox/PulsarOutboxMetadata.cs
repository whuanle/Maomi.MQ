// <copyright file="PulsarOutboxMetadata.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Metadata preserved across retries independently of broker message IDs.<br />
/// 跨重试保留的消息元数据，与 Broker 分配的消息 ID 相互独立.
/// </summary>
public sealed record PulsarOutboxMetadata
{
    /// <summary>
    /// Optional application ID, unique within the outbox table.<br />
    /// 可指定业务事件 ID，须在发件箱表内唯一.
    /// </summary>
    public Guid? EventId { get; init; }

    /// <summary>
    /// Text partition key, mutually exclusive with KeyBytes.<br />
    /// 文本分区键，与二进制键互斥.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// Binary partition key, mutually exclusive with Key.<br />
    /// 二进制分区键，与文本键互斥.
    /// </summary>
    public byte[]? KeyBytes { get; init; }

    /// <summary>
    /// Ordering key used by KeyShared consumers.<br />
    /// KeyShared 消费者使用的排序键.
    /// </summary>
    public byte[]? OrderingKey { get; init; }

    /// <summary>
    /// Event time, independent of the send attempt.<br />
    /// 业务事件发生时间，不随重试变化.
    /// </summary>
    public DateTimeOffset? EventTime { get; init; }

    /// <summary>
    /// Absolute broker delivery time for Shared or KeyShared subscriptions.<br />
    /// Shared 或 KeyShared 订阅的绝对投递时间.
    /// </summary>
    public DateTimeOffset? DeliverAt { get; init; }

    /// <summary>
    /// User properties excluding reserved event ID and trace headers.<br />
    /// 自定义属性，不能覆盖事件 ID 和追踪头.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Properties { get; init; }
}
