// <copyright file="IPulsarConnection.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using DotPulsar;
using DotPulsar.Abstractions;

namespace Maomi.MQ;

/// <summary>
/// Resources on one named cluster. The service provider owns the client and registered producers.<br />
/// 命名 Pulsar 集群的连接资源，客户端和已注册生产者的生命周期由服务容器管理.
/// </summary>
public interface IPulsarConnection
{
    /// <summary>
    /// Native client for application-owned resources such as one-off producers.<br />
    /// 原生客户端，可用于创建由应用自行管理的资源，例如临时生产者.
    /// </summary>
    IPulsarClient Client { get; }

    /// <summary>
    /// Resolve the single producer for a configured alias.<br />
    /// 按已注册的别名获取对应的共享生产者.
    /// </summary>
    /// <typeparam name="T">Message type registered for this producer's schema.<br />已注册的 Schema 所对应的消息类型.</typeparam>
    /// <param name="name">Producer alias.<br />生产者别名.</param>
    /// <returns>The shared producer.<br />共享的生产者实例.</returns>
    /// <exception cref="KeyNotFoundException">No producer is registered under this alias.<br />当前连接中没有使用此别名注册的生产者.</exception>
    /// <exception cref="InvalidOperationException">The requested message type does not match the registered schema.<br />请求的消息类型与注册的 Schema 不匹配.</exception>
    /// <exception cref="ObjectDisposedException">The connection has been disposed.<br />连接已释放.</exception>
    IPulsarProducer<T> GetProducer<T>(string name);

    /// <summary>
    /// Open a dedicated reader independent of business subscriptions.<br />
    /// 创建独立的读取器，不影响业务订阅的消费进度.
    /// </summary>
    /// <typeparam name="T">Type decoded by the schema.<br />Schema 解码后的消息类型.</typeparam>
    /// <param name="options">Native options including topic and starting message ID.<br />原生读取选项，包括主题和起始消息 ID.</param>
    /// <returns>A reader owned and disposed asynchronously by the caller.<br />由调用方管理并异步释放的读取器.</returns>
    /// <exception cref="ArgumentNullException">The reader options are null.<br />读取器选项为空.</exception>
    /// <exception cref="ObjectDisposedException">The connection has been disposed.<br />连接已释放.</exception>
    IReader<T> CreateReader<T>(ReaderOptions<T> options);
}
