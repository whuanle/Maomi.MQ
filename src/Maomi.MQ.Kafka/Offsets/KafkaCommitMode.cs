// <copyright file="KafkaCommitMode.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Kafka group offset management.<br />
/// Kafka 消费组的偏移量管理方式.
/// </summary>
public enum KafkaCommitMode
{
    /// <summary>
    /// Commit successful deliveries periodically on the consumer thread.<br />
    /// 在消费线程上定期提交已成功处理的记录对应的偏移量.
    /// </summary>
    AfterBatch,

    /// <summary>
    /// Require RequestCommit and a successful handler return before advancing.<br />
    /// 处理器调用 RequestCommit 并成功返回后才推进偏移量.
    /// </summary>
    Manual,

    /// <summary>
    /// The handler sends offsets to a Kafka transaction and commits it before returning.<br />
    /// 处理器将偏移量加入 Kafka 事务，并在返回前提交该事务.
    /// </summary>
    Transactional,
}
