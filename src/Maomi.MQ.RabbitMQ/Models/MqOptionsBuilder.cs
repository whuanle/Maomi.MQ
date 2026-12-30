// <copyright file="MqOptionsBuilder.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Default;
using RabbitMQ.Client;
using System.Reflection;

namespace Maomi.MQ.Models;

/// <summary>
/// Build options.
/// </summary>
public class MqOptionsBuilder
{
    /// <summary>
    /// App name.
    /// </summary>
    public string AppName { get; set; } = Assembly.GetEntryAssembly()?.GetName()?.Name ?? "unknown";

    /// <summary>
    /// Worker ID from 0 to 63. Defaults to a random value shared within the process.<br />
    /// 工作节点号范围为 0 至 63，未配置时使用进程内共享的随机值.
    /// </summary>
    public int WorkId { get; set; } = DefaultIdProvider.DefaultWorkId;

    /// <summary>
    /// Create queues on startup,see <see cref="RabbitMQ.Client.IChannel.QueueDeclareAsync"/>.<br />
    /// 是否自动创建队列.
    /// </summary>
    public bool AutoQueueDeclare { get; set; } = true;

    /// <summary>
    /// RabbitMQ connection factory.
    /// </summary>
    public Action<ConnectionFactory> Rabbit { get; set; } = null!;

    /// <summary>
    /// Message serializers.<br />
    /// 消息序列化器，每个 ContentType 对应一个序列化器.
    /// </summary>
    public Action<List<IMessageSerializer>>? MessageSerializers { get; set; }
}
