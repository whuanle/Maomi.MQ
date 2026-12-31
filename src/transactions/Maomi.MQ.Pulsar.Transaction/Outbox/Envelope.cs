// <copyright file="Envelope.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Pulsar.Transaction.Outbox;

/// <summary>
/// A persisted schema payload and its original destination.<br />
/// 持久化的 Schema 消息体及其原始目标.
/// </summary>
internal sealed record Envelope(
    string Connection,
    string Producer,
    string Topic,
    string Schema,
    byte[] Payload,
    PulsarOutboxMetadata Metadata,
    string? TraceParent,
    string? TraceState);
