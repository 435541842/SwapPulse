# SwapPulse · Battery swap network simulator

[中文](README.md) · [Source walkthrough](源码阅读指南.md) · [Verification](docs/validation.md) · [Local map data](docs/assets.md)

What happens when a station misses its receipt after the database has committed the order? SwapPulse lets you replay that failure and check whether a retry inflates the national total.

The .NET 10 simulator models **9,873 stations** across three logical sites on a single host. Each station has its own MQTT client in the full deployment. The browser displays the latest server snapshot over SignalR.

![Province-level heat view rendered by the dashboard with a synthetic test frame](docs/heat.png)

*The screenshot uses a deterministic test fixture. The cells represent groups of simulated stations, without geographic boundaries.*

## Run the offline check

Install the .NET 10 SDK. The first restore downloads NuGet dependencies. No Docker services or database credentials are required.

```bash
git clone https://github.com/435541842/SwapPulse.git
cd SwapPulse
dotnet run --project tests/layout/StationSizing.csproj -c Release
```

The harness checks every station ID, the four fleet boundaries, routing across three preferred sites and two partitions, and repeated receipts. Expect 9,873 confirmations after delivering two receipts per station. This check does not open network connections to brokers.

## Follow an order

1. [Fleet](Core/SwapFlow.cs#L354) keeps unacknowledged events in a [SQLite outbox](Core/Outbox.cs). A retry carries the same event ID.
2. [Ingress](Core/SwapFlow.cs#L557) consumes shared EMQX subscriptions and routes events to two RabbitMQ quorum queues.
3. [Workers](Core/SwapFlow.cs#L669) classify [order transitions](Core/Orders.cs) and commit the ledger and rollups in PostgreSQL. Only the first successful completion adds to the total. A worker publishes the business receipt after commit.
4. [Dashboard instances](Core/SwapFlow.cs#L928) publish snapshots to browsers. For a reconnect, the client replaces its view with a fresh snapshot.

PostgreSQL uses Patroni and etcd. The full stack also includes Redis, OpenIddict, Prometheus, Alertmanager, Grafana, OpenTelemetry, Tempo and Loki. See the [architecture diagram](README.md#一笔订单如何到达大屏) and [Compose topology](compose.yaml).

## Run the full demo

Use an isolated Docker environment with Compose, Python 3, OpenSSL and the .NET 10 SDK. On macOS, install Colima. The scripts use the dedicated `swappulse` profile and the fixed Compose project name `swappulse-v14`. Copies of the repository can share the same volumes on one Docker host. Do not start a second copy against existing data.

```bash
bash ops/manage.sh start
bash ops/manage.sh status
```

Open the [local dashboard](http://127.0.0.1:5410/) or [Grafana](http://127.0.0.1:3411/d/swap-overview). See the [operations guide](docs/operations.md) before enabling administrative access or running fault drills. Keep the services on loopback. Run `bash ops/manage.sh stop` to stop the stack and keep the named volumes. Protect the generated credentials.

The default stack runs 60 containers. A previous 10,000-station experiment on a 4-vCPU, 6 GB VM experienced mass disconnects under sustained load. Clock drift invalidated its latency measurements. The current 9,873-station checks cover logic, isolated PostgreSQL queries, alert rules and a browser fixture. A full network load test at this size and physical site failover remain unverified.
