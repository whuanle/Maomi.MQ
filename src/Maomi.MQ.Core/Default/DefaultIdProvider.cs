// <copyright file="DefaultIdFactory.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Collections.Concurrent;
using Yitter.IdGenerator;

namespace Maomi.MQ.Default;

/// <summary>
/// Snowflake id generator.<br />
/// 雪花 id 生成器.
/// </summary>
public class DefaultIdProvider : IIdProvider
{
    private const int MaxWorkId = 63;

    // Keep one sequence per worker across DI containers, including after a container is disposed.
    private static readonly ConcurrentDictionary<ushort, Lazy<DefaultIdGenerator>> Generators = new();

    private readonly DefaultIdGenerator _generator;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultIdProvider"/> class.
    /// </summary>
    /// <param name="workId">Worker ID from 0 to 63, inclusive.</param>
    public DefaultIdProvider(ushort workId)
    {
        ValidateWorkId(workId);
        var entry = Generators.GetOrAdd(workId, static id =>
            new Lazy<DefaultIdGenerator>(() => new DefaultIdGenerator(new IdGeneratorOptions(id) { SeqBitLength = 10 })));

        try
        {
            _generator = entry.Value;
        }
        catch
        {
            // Remove only the failed entry, never a replacement created by another caller.
            Generators.TryRemove(new KeyValuePair<ushort, Lazy<DefaultIdGenerator>>(workId, entry));
            throw;
        }
    }

    /// <summary>
    /// Gets the process default shared by Core and RabbitMQ when no worker ID is specified.
    /// </summary>
    internal static ushort DefaultWorkId { get; } = (ushort)Random.Shared.Next(MaxWorkId + 1);

    /// <inheritdoc />
    public long NextId() => _generator.NewLong();

    /// <summary>
    /// Validates the worker ID before converting it to the generator's input type.
    /// </summary>
    /// <param name="workId">Configured worker ID.</param>
    /// <returns>The validated six-bit worker ID.</returns>
    internal static ushort ValidateWorkId(int workId)
    {
        if (workId is < 0 or > MaxWorkId)
        {
            throw new ArgumentOutOfRangeException(nameof(workId), workId, $"WorkId must be between 0 and {MaxWorkId}.");
        }

        return (ushort)workId;
    }
}
