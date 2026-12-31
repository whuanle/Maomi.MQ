// <copyright file="PulsarNotification.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using MediatR;

namespace Maomi.MQ.Pulsar.MediatR;

/// <summary>
/// A MediatR notification carrying the native Pulsar message and subscription details.<br />
/// 携带 Pulsar 原生消息和订阅信息的 MediatR 通知.
/// </summary>
/// <typeparam name="T">Type decoded by the subscription schema.<br />订阅所用 Schema 解码后的消息类型.</typeparam>
/// <param name="context">Current delivery.<br />当前投递上下文.</param>
public sealed class PulsarNotification<T>(PulsarConsumeContext<T> context) : PulsarDelivery<T>(context), INotification
{
}
