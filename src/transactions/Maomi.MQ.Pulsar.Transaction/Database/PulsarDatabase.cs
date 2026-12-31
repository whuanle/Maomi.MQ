// <copyright file="PulsarDatabase.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// SQL dialect for the Pulsar message tables.<br />
/// Pulsar 本地消息表所用的数据库方言.
/// </summary>
public enum PulsarDatabase
{
    /// <summary>
    /// PostgreSQL.<br />
    /// PostgreSQL 数据库.
    /// </summary>
    PostgreSql,

    /// <summary>
    /// MySQL 8 with InnoDB.<br />
    /// 使用 InnoDB 的 MySQL 8.
    /// </summary>
    MySql,

    /// <summary>
    /// SQL Server.<br />
    /// SQL Server 数据库.
    /// </summary>
    SqlServer,
}
