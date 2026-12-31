// <copyright file="PulsarTransactionMetrics.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics.Metrics;
using Maomi.MQ.Pulsar.Diagnostics;

namespace Maomi.MQ.Pulsar.Transaction.Diagnostics;

/// <summary>
/// Low-cardinality outcomes on the existing Pulsar meter.<br />
/// 复用 Pulsar 指标计量器，按有限的操作结果统计.
/// </summary>
internal static class PulsarTransactionMetrics
{
    private static readonly Counter<long> Sends = PulsarDiagnostics.Meter.CreateCounter<long>("maomi.mq.pulsar.outbox.attempts");
    private static readonly Counter<long> Entries = PulsarDiagnostics.Meter.CreateCounter<long>("maomi.mq.pulsar.inbox.checks");

    /// <summary>
    /// Record an attempt after checking lease ownership.<br />
    /// 校验租约归属后记录一次发送结果.
    /// </summary>
    /// <param name="result">Bounded result category.<br />固定的结果类别.</param>
    internal static void Sent(string result) => Sends.Add(1, new KeyValuePair<string, object?>("maomi.mq.outcome", result));

    /// <summary>
    /// Count deduplication checks independently of later transaction outcomes.<br />
    /// 统计去重检查次数，不代表后续事务的提交结果.
    /// </summary>
    /// <param name="entered">Whether this transaction acquired the marker.<br />本次事务是否取得首次处理资格.</param>
    internal static void Checked(bool entered) => Entries.Add(1, new KeyValuePair<string, object?>("maomi.mq.outcome", entered ? "entered" : "duplicate"));
}
