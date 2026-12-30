// <copyright file="ConsumerType.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ.Consumer;

/// <summary>
/// All consumers should be recorded under the "ConsumerType" category.<br />
/// 所有消费者都应该被记录到 ConsumerType.
/// </summary>
public class ConsumerType : IComparable<ConsumerType>
{
    /// <summary>
    /// Queue.
    /// </summary>
    public string Queue { get; init; } = null!;

    /// <summary>
    /// <see cref="IConsumer{TMessage}"/>.
    /// </summary>
    public Type Consumer { get; init; } = null!;

    /// <summary>
    /// Event model.
    /// </summary>
    public Type Event { get; init; } = null!;

    /// <summary>
    /// Consumer options.
    /// </summary>
    public IConsumerOptions ConsumerOptions { get; init; } = null!;

    private bool IsBroadcast => ConsumerOptions?.IsBroadcast == true;

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return IsBroadcast ? HashCode.Combine(Queue, Consumer) : HashCode.Combine(Queue);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        return obj is ConsumerType other && Queue == other.Queue
            && IsBroadcast == other.IsBroadcast && (!IsBroadcast || Consumer == other.Consumer);
    }

    /// <inheritdoc/>
    public int CompareTo(ConsumerType? other)
    {
        if (other == null)
        {
            return 1;
        }

        var queueComparison = string.CompareOrdinal(Queue, other.Queue);
        if (queueComparison != 0)
        {
            return queueComparison;
        }

        if (!IsBroadcast || !other.IsBroadcast || Consumer == other.Consumer)
        {
            return IsBroadcast.CompareTo(other.IsBroadcast);
        }

        var typeComparison = string.CompareOrdinal(Consumer?.AssemblyQualifiedName, other.Consumer?.AssemblyQualifiedName);
        if (typeComparison != 0)
        {
            return typeComparison;
        }

        // The same assembly may have been loaded in different load contexts.
        return (Consumer?.TypeHandle.Value ?? 0).CompareTo(other.Consumer?.TypeHandle.Value ?? 0);
    }
}
