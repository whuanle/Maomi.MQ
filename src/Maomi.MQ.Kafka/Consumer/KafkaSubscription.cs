// <copyright file="KafkaSubscription.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Confluent.Kafka;
using Maomi.MQ.Kafka.Tuning;

namespace Maomi.MQ;

/// <summary>
/// Settings for one consumer group member.<br />
/// 单个消费组成员的订阅配置.
/// </summary>
/// <typeparam name="TKey">Key type.<br />消息键类型.</typeparam>
/// <typeparam name="TValue">Value type.<br />消息值类型.</typeparam>
public sealed class KafkaSubscription<TKey, TValue>
{
    private TimeSpan? _pauseGracePeriod;

    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaSubscription{TKey,TValue}"/> class.<br />
    /// 初始化 <see cref="KafkaSubscription{TKey,TValue}"/> 类的新实例.
    /// </summary>
    /// <param name="client">Cluster settings.<br />集群配置.</param>
    /// <param name="groupId">Consumer group name.<br />消费组名称.</param>
    internal KafkaSubscription(ClientConfig client, string groupId)
    {
        Config = new ConsumerConfig(client.ToDictionary())
        {
            GroupId = groupId,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
        };
    }

    /// <summary>
    /// Native Kafka consumer configuration. The framework owns group ID, commits and offset storage.<br />
    /// Kafka 原生消费者配置，消费组标识、偏移量提交和本地存储由框架管理.
    /// </summary>
    public ConsumerConfig Config { get; }

    /// <summary>
    /// Set deserializers and client hooks. Partition callbacks belong to the framework.<br />
    /// 配置反序列化器和客户端回调，分区分配相关回调由框架管理.
    /// </summary>
    public Action<ConsumerBuilder<TKey, TValue>>? ConfigureBuilder { get; set; }

    /// <summary>
    /// Maximum records per partition batch. Single-record subscriptions always use one.<br />
    /// 每个分区的单批记录数上限，单条订阅始终为 1.
    /// </summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>
    /// Time to wait from the first record before scheduling a partial batch.<br />
    /// 从收到首条记录起等待批次填满的最长时间，超时后调度未满的批次.
    /// </summary>
    public TimeSpan BatchTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Optional payload byte limit. An oversized record forms its own batch.<br />
    /// 可选的消息体字节数上限，单条记录超出上限时单独成批.
    /// </summary>
    public long MaxBatchBytes { get; set; }

    /// <summary>
    /// Optional adaptive limits for non-transactional batch handlers. Null keeps static limits.<br />
    /// 非事务批量处理器可选的自动调节配置，为 null 时使用固定上限.
    /// </summary>
    public KafkaAutoTuneOptions? AutoTune { get; set; }

    /// <summary>
    /// Payload size estimator. Defaults to value length for byte arrays and UTF-8 strings.<br />
    /// 消息体大小估算器，默认按字节数组长度或字符串的 UTF-8 编码字节数计算.
    /// </summary>
    public Func<ConsumeResult<TKey, TValue>, int>? EstimateBytes { get; set; }

    /// <summary>
    /// Maximum simultaneous handler invocations for this group member.<br />
    /// 当前消费组成员允许的处理器最大并发数.
    /// </summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>
    /// Optional application-owned semaphore shared by subscriptions using the same downstream resource.<br />
    /// 可选的共享信号量，由应用管理，供使用同一下游资源的多个订阅共同限制并发.
    /// </summary>
    public SemaphoreSlim? SharedHandlerSlots { get; set; }

    /// <summary>
    /// Increase only for order-independent processing. Offset commits remain ordered.<br />
    /// 仅在业务允许乱序处理时增大此值，偏移量仍按投递顺序提交.
    /// </summary>
    public int MaxInFlightBatchesPerPartition { get; set; } = 1;

    /// <summary>
    /// Bounded read-ahead per partition, independent of handler concurrency and ordering.<br />
    /// 每个分区可预取的批次数上限，独立于处理器的并发数和处理顺序.
    /// </summary>
    public int PrefetchBatchesPerPartition { get; set; } = 1;

    /// <summary>
    /// Wait briefly for a handler before pausing a full partition. Defaults to 4 ms for batches, zero for single records. Use zero to pause immediately.<br />
    /// 分区缓冲区已满时，在暂停拉取前短暂等待处理器完成。批量订阅默认等待 4 毫秒，单条订阅默认为 0，设为 0 时立即暂停.
    /// </summary>
    public TimeSpan PauseGracePeriod
    {
        get => _pauseGracePeriod ?? (BatchSize == 1 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(4));
        set => _pauseGracePeriod = value;
    }

    /// <summary>
    /// Polling thread aggregates safe offsets before committing to the group.<br />
    /// 轮询线程汇总可安全提交的偏移量后再提交给消费组.
    /// </summary>
    public TimeSpan CommitInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How completed batches advance consumer group offsets.<br />
    /// 批次处理完成后推进消费组偏移量的方式.
    /// </summary>
    public KafkaCommitMode CommitMode { get; set; }

    /// <summary>
    /// Extra handler attempts on failure. Exhaustion fails the hosted service.<br />
    /// 处理失败后允许的额外尝试次数，重试耗尽后后台服务以失败结束.
    /// </summary>
    public int RetryCount { get; set; }

    /// <summary>
    /// Delay between handler attempts.<br />
    /// 两次处理尝试之间的等待时间.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Check the scheduling and offset invariants before starting any worker.<br />
    /// 在启动工作任务前检查调度和偏移量配置是否符合要求.
    /// </summary>
    /// <param name="groupId">Consumer group name.<br />消费组名称.</param>
    /// <param name="batch">Whether this handler consumes batches.<br />处理器是否按批消费.</param>
    internal void Validate(string groupId, bool batch)
    {
        if (Config.GroupId != groupId || Config.EnableAutoCommit != false || Config.EnableAutoOffsetStore != false)
        {
            throw new InvalidOperationException("Kafka group and offset management are controlled by the subscription.");
        }

        if (AutoTune is { } tune)
        {
            if (!batch || CommitMode == KafkaCommitMode.Transactional)
            {
                throw new InvalidOperationException("Kafka auto-tuning requires a non-transactional batch subscription.");
            }

            if (tune.SampleInterval < TimeSpan.FromMilliseconds(100) || tune.SampleInterval.TotalMilliseconds > int.MaxValue ||
                tune.TargetHandlerDuration <= TimeSpan.Zero || tune.MinSamples < 1)
            {
                throw new ArgumentException("Kafka auto-tuning requires a sample interval of at least 100 ms, a positive duration and one or more samples.");
            }

            KafkaBatchTuner.Levels(tune, BatchSize, MaxBatchBytes);
        }

        if (!batch)
        {
            BatchSize = 1;
        }

        if (BatchSize < 1 || BatchTimeout <= TimeSpan.Zero || MaxBatchBytes < 0 || CommitInterval <= TimeSpan.Zero ||
            MaxConcurrency < 1 || MaxInFlightBatchesPerPartition < 1 || PrefetchBatchesPerPartition < 1 ||
            PauseGracePeriod < TimeSpan.Zero || PauseGracePeriod.TotalMilliseconds > int.MaxValue ||
            RetryCount < 0 || RetryDelay < TimeSpan.Zero ||
            !Enum.IsDefined(CommitMode))
        {
            throw new ArgumentException("Invalid Kafka batch size, interval, concurrency or commit settings.");
        }

        if (MaxBatchBytes > 0 && EstimateBytes == null && typeof(TValue) != typeof(byte[]) && typeof(TValue) != typeof(string))
        {
            throw new InvalidOperationException("Provide EstimateBytes to batch custom payload types by bytes.");
        }

        if (CommitMode == KafkaCommitMode.Transactional && (MaxInFlightBatchesPerPartition != 1 || MaxConcurrency != 1))
        {
            throw new InvalidOperationException("Transactional handlers must be serialized. Set both concurrency limits to 1.");
        }

        if (CommitMode == KafkaCommitMode.Transactional)
        {
            if (Config.IsolationLevel == IsolationLevel.ReadUncommitted)
            {
                throw new InvalidOperationException("Transactional subscriptions require read_committed isolation.");
            }

            Config.IsolationLevel = IsolationLevel.ReadCommitted;
        }
    }
}
