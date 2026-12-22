# SwapPulse · 全国换电运营模拟平台

[English](README.en.md) · [运行手册](docs/operations.md) · [源码导读](源码阅读指南.md) · [验证记录](docs/validation.md) · [热力图](docs/heat.png)

如果换电站发完一笔订单，数据库已经提交，回执却在路上丢了，再发一次会不会让全国累计多加一笔？

SwapPulse 用 .NET 10 模拟 **9,873 座换电站**，把这个问题从站端的 SQLite 待发记录一直追到大屏上的数字。你可以让站点断网、补发订单、切换数据库主节点，再对比站点回执、账本明细和大屏汇总。

![SwapPulse 运营大屏，展示省份分组、站点状态、趋势和换电流水](docs/dashboard.png)

*浏览器使用固定模拟数据生成的预览。所有站名和订单均为虚构。三个机房在同一台机器上模拟。*

## 先跑一次离线验证

安装 .NET 10 SDK 后运行以下命令。首次还原依赖需要访问 NuGet。此步骤无需 Docker，也不会创建管理员或连接任何数据库。

```bash
git clone https://github.com/435541842/SwapPulse.git
cd SwapPulse
dotnet run --project tests/layout/StationSizing.csproj -c Release
```

输出中的 `passed: true` 表示 9,873 个站号全部通过路由和回执检查。三个首选机房各分配 3,291 座，两个消息分区分别处理 4,936 和 4,937 个站号。测试对每站调用两次回执处理逻辑，最终只确认 9,873 笔。该测试没有建立 MQTT 网络连接。

## 一笔订单如何到达大屏

```mermaid
flowchart LR
    F["4 组站点<br/>SQLite 待发记录"] -->|MQTT QoS 1| M["EMQX"]
    M -->|共享订阅| I["2 个接入网关"]
    I --> Q["RabbitMQ<br/>2 个仲裁队列"]
    Q --> W["4 个消费者"]
    W -->|事务提交| P[("PostgreSQL<br/>订单与汇总")]
    W -.->|提交后发送业务回执| M
    M -.-> F
    P --> B["3 个大屏实例"]
    B -->|SignalR 快照| U["浏览器"]
    B --> R[("Redis 缓存")]
```

1. **站端先记录再发送。** 每座站有独立 MQTT 连接。断线后从 SQLite 取出待发事件，沿用原事件 ID。MQTT 发布确认和订单入账回执分开处理。
2. **数据库决定是否计数。** 网关按站号分流，消费者在同一事务中处理订单状态、换电明细和汇总。已完成订单重复到达时可以再次确认，累计值保持不变。冲突写入独立记录。
3. **大屏按快照刷新。** 三个实例读取账本，再通过 SignalR 发送快照。浏览器重连时直接采用新值，避免通过逐条加一重建历史。

主流程集中在 [Core/SwapFlow.cs](Core/SwapFlow.cs)。从 [StartBurst](Core/SwapFlow.cs#L354) 看并发放行，从 [Ingress](Core/SwapFlow.cs#L557) 看接入与分流，从 [Ledger.Commit](Core/SwapFlow.cs#L829) 和 [Orders](Core/Orders.cs) 看重复订单的处理。

## 启动完整大屏

完整演示需要 Docker、Compose、Python 3、OpenSSL 和 .NET 10 SDK。macOS 脚本使用 Colima 的 `swappulse` 配置。建议在独立环境中启动。**默认配置有 60 个常驻容器**，4 核、6 GB 虚拟机曾在持续运行时出现大量断连。已有同名集群时请先阅读[运行手册](docs/operations.md)。

```bash
bash ops/manage.sh start
bash ops/manage.sh status
```

- 打开[只读大屏](http://127.0.0.1:5410/)、[流水追踪](http://127.0.0.1:5410/monitor.html)或 [Grafana](http://127.0.0.1:3411/d/swap-overview)。
- 管理操作使用 OIDC 和动态验证码。按[登录说明](docs/operations.md#启停与登录)创建管理员并配置本地证书。演示端口只供本机使用。
- 运行 `bash ops/manage.sh stop` 停止服务并保留命名卷。保管好本地生成的 `.env`、`.run/` 和数据卷。
- 默认按省份分组，无需地图服务。可在首次启动前安装[本地底图](docs/assets.md)。

## 可以验证什么

| 场景 | 入口 | 观察结果 |
|---|---|---|
| 同一订单重试、终态冲突 | [订单测试](tests/orders.py) | 核对有效换电明细、重复记录与冲突记录 |
| 站点掉线后恢复 | [并发与补传](tests/check.py) | 比较待发量、回执和唯一订单数 |
| 机房离线 | [机房演练](tests/sites.py) | 查看连接转移、队列积压和服务恢复 |
| 按月分区、迟到订单与对账 | [分区测试](tests/partitions.py) | 比较分区明细、按日汇总与导入清单 |
| 监控与告警 | [监控配置](monitor) · [告警测试](tests/rules.yaml) | 通过 Prometheus、Grafana、OpenTelemetry、Tempo、Loki 和 Alertmanager 追踪事件 |

集成演练会写入模拟订单或暂停服务，请只在专用测试环境执行。详见[验证范围和复现步骤](docs/validation.md)。历史万站实验与当前 9,873 站配置分开记录，尚未验证真实异地容灾或生产吞吐量。
