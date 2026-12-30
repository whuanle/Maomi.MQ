# Broker 故障与恢复验证

在安装了 .NET 10 或更新 SDK、Bash、GNU timeout 和 Docker Compose v2 以上版本的测试机运行。需要能拉取 Compose 中固定的镜像。下面两次运行各自创建临时项目和内部网络，不暴露宿主机端口，也不读取已有 Broker 的连接参数。

```bash
cd tests/infrastructure/cluster
dotnet publish Probe -c Release -o "$PWD/publish"
bash failover.sh kafka
bash failover.sh pulsar
```

在 Windows 构建后传到 Linux 时，将发布目录、脚本和两个 YAML 文件一起复制。不要限定为 Windows RID，发布目录需要包含 librdkafka 的 Linux 运行库。

脚本对**本次临时项目中的一个 Broker 发送 SIGKILL**。探针在容器内读写消息并指明目标节点，脚本只接受当前场景预定义的服务名。探针没有 Docker 套接字访问权。退出时脚本打印探针日志，并通过本次项目的 `down -v` 清理测试容器、网络和卷。若宿主机突然断电或脚本被强制杀死，按启动日志中的随机项目名检查残留资源。

## Kafka

三个 KRaft 节点兼任 Broker 和控制器。专用主题有一个分区、三个副本，最小同步副本数为二，生产者使用幂等生产及 `Acks.All`。

1. 等待三个同步副本。发送 256 条并等到消费组提交位置 256。
2. 强制停止分区 Leader。使用仍在运行的生产者和消费者再处理 256 条，检查新 Leader 的 ID 和提交位置 512。
3. 启动原节点，等待同步副本数恢复到三，再发送 256 条并验证提交位置 768。

探针比对每条记录的 Key、Value、Offset 和交付报告。消费重放单独计数，跳过任何未处理记录会失败。通过日志包含 `Kafka complete: ISR=3 processed=768`。

## Pulsar

两个 Broker、两个 BookKeeper 节点和一个 ZooKeeper。写入和确认均需要两个 BookKeeper 节点。探针通过查询接口确定当前主题归属，选择另一台 Broker 作为客户端发现入口。

1. 在 Shared 订阅中以八个并发处理任务收发 128 条，逐条确认并校验 MessageId。
2. 强制停止当前主题的所有者。保持发现入口、原客户端和订阅运行，收发第二组 128 条并确认主题所有权已迁移。
3. 启动原节点，等待两个 Broker 重新注册，再收发第三组 128 条。

通过日志包含 `Pulsar complete: brokers=2 processed=384`。此测试要求发现入口存活，未验证发现入口、ZooKeeper 或 BookKeeper 故障。

两项测试都在首批成功后停止节点，第二批在节点离线时发起。日志中的 `elapsed_ms` 为相应批次从发送到通过消费检查的时间。它包含客户端恢复、网络往返和业务验证的开销，不能直接作为选举耗时。测试只覆盖单机 Docker 中的进程故障，未覆盖物理机故障和网络分区。
