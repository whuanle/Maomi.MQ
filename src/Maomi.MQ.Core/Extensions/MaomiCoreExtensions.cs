// <copyright file="MaomiCoreExtensions.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using Maomi.MQ.Default;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maomi.MQ;

/// <summary>
/// Shared service registration for Maomi.MQ providers.
/// </summary>
public static class MaomiCoreExtensions
{
    /// <summary>
    /// Add base services.<br />
    /// 添加基础服务.
    /// </summary>
    /// <param name="services"></param>
    /// <param name="workId">Worker ID from 0 to 63, or null to use the process-wide random default.</param>
    /// <returns><see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddMaomiMQCore(this IServiceCollection services, ushort? workId)
    {
        if (workId.HasValue)
        {
            var worker = new Worker(DefaultIdProvider.ValidateWorkId(workId.Value));
            if (ConfiguredWorkId(services) is ushort configured && configured != worker.Id)
            {
                throw new InvalidOperationException("Maomi.MQ providers must share a single WorkId.");
            }

            services.TryAddSingleton(worker);
        }

        services.TryAddSingleton<IRetryPolicyFactory, DefaultRetryPolicyFactory>();
        services.TryAddSingleton<IIdProvider>(sp => new DefaultIdProvider(sp.GetService<Worker>()?.Id ?? DefaultIdProvider.DefaultWorkId));
        return services;
    }

    /// <summary>Use the explicit Core worker as the default in provider options.</summary>
    /// <param name="services">Application services.</param>
    /// <returns>Configured worker, if any.</returns>
    internal static ushort? ConfiguredWorkId(IServiceCollection services)
        => (services.FirstOrDefault(s => s.ServiceType == typeof(Worker))?.ImplementationInstance as Worker)?.Id;

    private sealed record Worker(ushort Id);
}
