// <copyright file="OutboxRow.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Pulsar.Transaction.Database;

/// <summary>
/// A Pulsar message claimed for publication.<br />
/// 已取得发布租约的 Pulsar 消息.
/// </summary>
/// <param name="Id">Stable message ID.<br />固定的消息 ID.</param>
/// <param name="Route">Registered publishing route.<br />已注册的发布路由.</param>
/// <param name="Body">Complete serialized message.<br />完整的序列化消息.</param>
/// <param name="Attempts">Number of failed attempts since insertion or replay.<br />自写入或重新投递以来的失败次数.</param>
internal sealed record OutboxRow(string Id, string Route, string Body, int Attempts);
