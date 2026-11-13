# NuGet 使用文档 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 为当前解决方案中的每个 Maomi.MQ NuGet 包提供准确、面向 AI/使用者的 `USAGE.md`，并确保它随 NuGet 包发布。

**Architecture:** 在 `src/Directory.Build.props` 统一配置：当项目目录有 `USAGE.md` 时，将该文件打包到 NuGet 包根目录。每个包的文档放在对应项目目录，围绕包职责撰写，参考 `F:\workspace\maomi-docs\docs\maomi_mq` 并核对当前源码 API；README 继续承担包简介，不替代使用指南。

**Tech Stack:** .NET SDK/MSBuild、NuGet `.nupkg`、Markdown。

---

## 文件结构

- 修改 `src/Directory.Build.props`：集中声明按项目目录收集和打包 `USAGE.md` 的规则，不要求每个 `.csproj` 重复配置。
- 新增 15 份项目级文档：
  - `src/Maomi.MQ.Core/USAGE.md`
  - `src/Maomi.MQ.RabbitMQ/USAGE.md`
  - `src/Maomi.MQ.RedisRetry/USAGE.md`
  - `src/OpenTelemetry.Instrumentation.MaomiMQ/USAGE.md`
  - `src/other/Maomi.MQ.RabbitMQ.MediatR/USAGE.md`
  - `src/other/Maomi.MQ.RabbitMQ.FastEndpoints/USAGE.md`
  - `src/serializers/Maomi.MQ.Message.MessagePack/USAGE.md`
  - `src/serializers/Maomi.MQ.Message.Protobuf/USAGE.md`
  - `src/serializers/Maomi.MQ.Message.Protobuf-net/USAGE.md`
  - `src/serializers/Maomi.MQ.Message.Thrift/USAGE.md`
  - `src/transactions/Maomi.MQ.Transaction/USAGE.md`
  - `src/transactions/Maomi.MQ.Transaction.EFCore/USAGE.md`
  - `src/transactions/Maomi.MQ.Transaction.Mysql/USAGE.md`
  - `src/transactions/Maomi.MQ.Transaction.Postgres/USAGE.md`
  - `src/transactions/Maomi.MQ.Transaction.SqlServer/USAGE.md`
- `src/transactions/Maomi.MQ.LocalTM/Maomi.MQ.Transaction.csproj` 是未加入解决方案的旧项目，和现行事务包默认 ID 重复；本计划不把它当作当前发布包。

### Task 1: 建立通用包内文档打包规则

**Files:**
- Modify: `src/Directory.Build.props`

- [x] **Step 1: 为每个项目目录的 `USAGE.md` 添加条件打包项**

在 `src/Directory.Build.props` 现有 `<ItemGroup>` 中加入：

```xml
<None Include="$(MSBuildProjectDirectory)\USAGE.md"
      Condition="Exists('$(MSBuildProjectDirectory)\USAGE.md')"
      Pack="true"
      PackagePath="\"
      Link="USAGE.md" />
```

保留现有 README 打包配置不变。条件确保没有使用指南的非包项目不会导致构建失败，NuGet 包中目标路径为 `/USAGE.md`。

- [x] **Step 2: 检查 MSBuild 项目项评估结果**

运行：`dotnet msbuild src/Maomi.MQ.RabbitMQ/Maomi.MQ.RabbitMQ.csproj -getItem:None`

预期：输出的 `None` 项中包含项目目录下的 `USAGE.md`，且 `Pack` 元数据为 `true`、`PackagePath` 指向包根目录。若当前 SDK 不支持 `-getItem`，以 Task 3 的 `.nupkg` 实际内容检查为准。

### Task 2: 编写核心及 RabbitMQ 主包使用指南

**Files:**
- Create: `src/Maomi.MQ.Core/USAGE.md`
- Create: `src/Maomi.MQ.RabbitMQ/USAGE.md`

- [x] **Step 1: 写 Core 包指南**

说明该包提供的核心接口、通常由 `Maomi.MQ.RabbitMQ` 间接带入、何时需要直接引用，以及 `IConsumer<T>`、`IMessageSerializer` 等抽象的作用。不要把它描述成包含 RabbitMQ 客户端集成的独立启动包。

- [x] **Step 2: 写 RabbitMQ 主包快速使用指南**

根据 `1.start.md`、`2.publisher.md`、`2.0.consumer.md`、`3.configuration.md`，覆盖安装、`AddMaomiMQ`、连接配置、扫描程序集、定义消息、`IMessagePublisher` 发布、`IConsumer<T>` 消费和常见配置；使用当前项目真实 API。

### Task 3: 编写可靠性、诊断和序列化包指南

**Files:**
- Create: `src/Maomi.MQ.RedisRetry/USAGE.md`
- Create: `src/OpenTelemetry.Instrumentation.MaomiMQ/USAGE.md`
- Create: `src/serializers/Maomi.MQ.Message.MessagePack/USAGE.md`
- Create: `src/serializers/Maomi.MQ.Message.Protobuf/USAGE.md`
- Create: `src/serializers/Maomi.MQ.Message.Protobuf-net/USAGE.md`
- Create: `src/serializers/Maomi.MQ.Message.Thrift/USAGE.md`

- [x] **Step 1: 记录 Redis 重试扩展的安装和注册**

依据 `5.retry.md` 与 `RedisRetryExtensions.cs`，解释此包持久化重试次数、Redis 连接注入/配置方法和过期行为；确认方法名、命名空间来自源码。

- [x] **Step 2: 记录 OpenTelemetry instrumentation 接入**

依据 `7.opentelemetry.md` 与扩展源码，提供 NuGet 安装、Tracing/Metrics 注册的最小示例，列出需要由应用提供的 OpenTelemetry SDK/exporter，并说明该包不会替应用部署 Collector。

- [x] **Step 3: 分别记录四个序列化器包**

依据 `9.serializer.md` 和每个 serializer 类，分别写清楚适配的模型类型/代码生成要求、安装包名、在 `options.MessageSerializers` 中注册的代码，以及发布端和消费端需一致配置的注意事项。Google.Protobuf、protobuf-net、MessagePack、Thrift 文档彼此独立且不得混淆。

- [x] **Step 4: 打包主包并检查指南路径**

运行：`dotnet pack src/Maomi.MQ.RabbitMQ/Maomi.MQ.RabbitMQ.csproj -c Release -o .tmp_build/usage-doc-check`

预期：命令成功；生成的 `.nupkg` zip 根目录存在 `USAGE.md`，同时原有 `README.md` 仍在包中。

### Task 4: 编写应用框架扩展包指南

**Files:**
- Create: `src/other/Maomi.MQ.RabbitMQ.MediatR/USAGE.md`
- Create: `src/other/Maomi.MQ.RabbitMQ.FastEndpoints/USAGE.md`

- [x] **Step 1: 写 MediatR 扩展指南**

依据 `10.other_support.md` 与该项目源码，记录包安装、MediatR handler 注册、`MediatRTypeFilter` 添加到 `AddMaomiMQ`、消费者标注和发布包装命令的实际写法，并解释 RabbitMQ 主包依赖。

- [x] **Step 2: 写 FastEndpoints 扩展指南**

依据 `10.other_support.md` 与该项目源码，记录 `FastEndpointsTypeFilter` 注册、`[FastEndpointsConsumer]`、IEvent/ICommand handler 使用方式和消息发布方法；API 示例以本项目当前版本为准。

### Task 5: 编写本地事务相关包指南

**Files:**
- Create: `src/transactions/Maomi.MQ.Transaction/USAGE.md`
- Create: `src/transactions/Maomi.MQ.Transaction.EFCore/USAGE.md`
- Create: `src/transactions/Maomi.MQ.Transaction.Mysql/USAGE.md`
- Create: `src/transactions/Maomi.MQ.Transaction.Postgres/USAGE.md`
- Create: `src/transactions/Maomi.MQ.Transaction.SqlServer/USAGE.md`

- [x] **Step 1: 写事务抽象包指南**

依据 `8.transcation.md` 和事务源码，说明 Outbox/Inbox Barrier 的目标、基础包安装、核心服务注册/使用顺序和“最终一致，不是跨数据库与 RabbitMQ 的全局分布式事务”的边界。

- [x] **Step 2: 分别写三个 ADO.NET provider 指南**

MySQL、PostgreSQL、SQL Server 各写独立指南，分别核对 provider 包名、扩展方法、ProviderName 常量、连接类型、数据库表/脚本和最小注册样例。避免用 MySQL 类型或 provider 名称套用到另外两个包。

- [x] **Step 3: 写 EF Core 扩展指南**

依据 EFCore 项目源码和事务文档，写 `AddMaomiMQTransactionEFCore`、默认/自定义消息 DbContext 接入、provider 配置、Outbox 发布和 Inbox Barrier 消费的短示例，并列出适用的数据库 provider 包。

### Task 6: 验证所有包均包含指南

**Files:**
- Verify: 上述 15 个项目的 `.nupkg`

- [x] **Step 1: 对解决方案中的 15 个包项目执行 Release pack**

运行：`dotnet pack Maomi.MQ.sln -c Release -o .tmp_build/usage-doc-check`

预期：pack 成功（若解决方案里有既存环境性失败，记录具体项目和错误，不掩盖问题）。

- [x] **Step 2: 自动检查每个 NuGet 包根目录包含 `USAGE.md`**

运行 PowerShell 检查 `.tmp_build/usage-doc-check/*.nupkg` 的 zip 项目；对每个包确认根目录存在 `USAGE.md`，总数为 15。若 `.nupkg` 输出包含依赖包之外的项目，仅统计本解决方案 15 个包名。

- [x] **Step 3: 检查文档质量和差异**

逐份检查安装命令、API 名称、示例代码与当前源码一致；确认每份文档都说明包解决的问题、包特有用法、必要依赖/前提，并且不是空白模板或无上下文的站点链接。
