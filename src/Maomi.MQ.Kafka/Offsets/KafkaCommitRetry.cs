// <copyright file="KafkaCommitRetry.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;

namespace Maomi.MQ.Kafka.Offsets;

/// <summary>
/// Limit transient commit retries without blocking partition polling during coordinator elections.<br />
/// 限制偏移量提交因临时错误而重试的次数，协调器选举期间继续轮询分区.
/// </summary>
internal sealed class KafkaCommitRetry
{
    private int _attempts;

    /// <summary>
    /// Earliest monotonic clock instant for another attempt.<br />
    /// 单调时钟上允许再次尝试的最早时间.
    /// </summary>
    internal long NextAttempt { get; private set; }

    /// <summary>
    /// Defer a recoverable failure, up to seven times in succession.<br />
    /// 遇到可恢复的错误时推迟重试，最多连续重试七次.
    /// </summary>
    /// <param name="error">Client or per-partition errors.<br />客户端错误或各分区的错误.</param>
    /// <param name="now">Monotonic time in milliseconds.<br />单调时钟的当前读数，单位为毫秒.</param>
    /// <returns>Whether another attempt should be made.<br />是否应再次尝试.</returns>
    internal bool TryDefer(KafkaException error, long now)
    {
        if (_attempts >= 7 || error.Error.IsFatal)
        {
            return false;
        }

        if (error is TopicPartitionOffsetException partial && partial.Results.Count > 0)
        {
            if (!partial.Results.Any(r => r.Error.IsError) ||
                partial.Results.Any(r => r.Error.IsError && (r.Error.IsFatal || !Transient(r.Error.Code))))
            {
                return false;
            }
        }
        else if (error is not KafkaRetriableException && !Transient(error.Error.Code))
        {
            return false;
        }

        NextAttempt = now + Math.Min(100 << _attempts++, 2000);
        return true;
    }

    /// <summary>
    /// Forget failures once a commit succeeds.<br />
    /// 提交成功后重置失败记录.
    /// </summary>
    internal void Reset()
    {
        NextAttempt = 0;
        _attempts = 0;
    }

    private static bool Transient(ErrorCode code) => code is
        ErrorCode.Local_State or ErrorCode.Local_WaitCoord or ErrorCode.NotCoordinatorForGroup or
        ErrorCode.GroupCoordinatorNotAvailable or ErrorCode.GroupLoadInProgress or ErrorCode.RebalanceInProgress or
        ErrorCode.Local_TimedOut or ErrorCode.RequestTimedOut or ErrorCode.Local_Transport;
}
