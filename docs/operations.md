# SwapPulse 运维与演练手册

[项目首页](../README.md) · [数据流与调试断点](../源码阅读指南.md) · [验证记录](validation.md)

所有终端命令都在仓库根目录执行。请在独立的 Docker 环境中演练。脚本使用固定项目名 swappulse-v14 和相同的命名卷，复制项目目录无法隔离两套集群。请勿在已有同名项目的环境直接启动另一个副本。

## 当前模拟规模

当前站号 1 到 9,873。三个机房各有 3,291 座首选站点，故障切换时会重新分配连接。保留原来每 2,500 个站号一组的证书和待发卷边界。9,874 到 10,000 号不再生成新事件，原账本和历史站点信息保留。原有流水的站号、地点保持一致，累计计数不会清零。旧批次保留 10,000 笔目标，新批次目标为 9,873 笔。

首次启动前决定是否安装[可选底图](assets.md)。省份示意图和地理底图的坐标采样规则不同，建议同一账本始终使用相同模式。如果在专用测试环境内更换代码，bash ops/manage.sh build 会重建并启动集群。切换前先排空四组 SQLite 待发和预备记录。

## 运行前先看

旧版 10,000 站测试在 4 核、6 GB 虚拟机上分阶段完成。60 个容器与一万条连接持续同时运行时发生过大面积断连。暂时关闭五个监控进程后恢复。此配置建议只作短时演示。停止脚本先请求停止生成并检查队列，未能排空时会提示，SQLite 待发卷保留。下表入口仅在启动后可用。停止服务后可执行 bash ops/verify-outbox.sh，只读检查四个站组待发卷的内存副本。

## 本机入口

| 页面 | 主入口 | 备用入口 |
|---|---|---|
| 全国大屏，只读 | [大屏](http://127.0.0.1:5410/) | [备用](http://127.0.0.1:5411/) |
| 站组、监控与告警 | [运维中心](http://127.0.0.1:5410/ops.html) | [流水追踪](http://127.0.0.1:5411/monitor.html) |
| 管理操作 | [HTTPS 登录](https://127.0.0.1:5412/ops.html) | [HTTPS 备用](https://127.0.0.1:5413/ops.html) |
| Grafana | [总览](http://127.0.0.1:3411/d/swap-overview) | [备用](http://127.0.0.1:3412/d/swap-overview) |
| Prometheus | [主入口](http://127.0.0.1:9411/) | [备用](http://127.0.0.1:9413/) |
| Alertmanager | [主入口](http://127.0.0.1:9412/) | [备用](http://127.0.0.1:9414/) |

演示数据、链路、Grafana 观察视图和告警在本机可读。所有发布端口绑定回环地址。请勿把这些端口转发到公网。两个 HTTPS 入口使用同一个 127.0.0.1 主机和 PostgreSQL 会话，切换端口无需重新登录。有效期两小时。员工账号由独立的本地 OIDC 服务管理。外部企业身份源需要另行联调。

## 启停与登录

需要 .NET 10 SDK、Docker、Compose、Python 3、OpenSSL，Mac 上使用 Colima 的 swappulse 专用虚拟机。首次安装还需访问基础镜像和 NuGet 包。请保留自动生成的 .env 文件。仓库中没有数据库、私钥和运行目录。换机首次启动会生成新的本地密钥和独立证书。不要在旧数据卷旁用新的 .env 顶替原凭据。

双击「启动V14换电大屏.command」。首次使用时双击「创建V14管理员.command」，输入本地账号、设置至少 14 位密码，并将终端一次性显示的设置密钥存入自己的验证器。用 30 秒、6 位的 TOTP 动态码登录。已有同名账号会重置密码和验证器、撤销原会话。没有默认管理员密码。测试账号在测试结束后停用。

终端使用方式如下。以下命令分开按需运行，最后一行停止 V14 并保留命名卷。

```bash
bash ops/manage.sh start
bash ops/manage.sh status
python3 ops/staff.py demo_admin admin
# 需要撤销该账号时，执行 python3 ops/staff.py demo_admin disabled
bash ops/manage.sh stop
```

观察员 viewer 可读内部对账结果，操作员 operator 还可调速与演练，管理员 admin 还可管理设备、处理异常、查询订单、导入清单和归档。登录后通过「全国大屏」进入同一 HTTPS 入口。HTTP 入口仅提供模拟数据的查看能力。登录跳转到 https://127.0.0.1:5450/ ，管理入口为 5412、5413。浏览器需信任本项目 CA，公开证书位于 .run/ca.crt。未修改系统信任库。请勿忽略证书警告。也可通过本机终端使用自动化凭据运行以下命令，客户端仅用本项目 CA 验证服务端。

```bash
python3 ops/console.py status
python3 ops/console.py check
python3 ops/console.py delivery
python3 ops/console.py audit
python3 ops/console.py device 1
python3 ops/console.py orders 1
python3 ops/console.py conflicts
python3 ops/console.py partitions
```

## 从业务到统计

1. MQTT 设备必须使用站号对应的证书。上报事件包含站号、全局事件 UUID、站内订单号、电池编号、状态、发生时间和耗时。订单号和电池号支持 1 到 80 个 ASCII 字母、数字、点、横线和下划线。事件示例见 tests/orders.py，可用 Core/StationProbe.cs 逐行联调。设备适配前请先与业务系统确认订单号作用范围和电池编号含义。
2. 只有订单首次变为 completed 才累计换电。失败和取消写入订单状态，已完成订单重复上报会返回业务确认。终态反转、相同事件 ID 携带不同内容、变更电池等冲突进入专门的异常表。演示程序支持仅发送终态，也可显式发送开始、中断和恢复。日常模拟和全站压测以成功终态为主。
3. 运维中心支持按站号和完整订单号查询，设备可停用、恢复、退役、登记新序列号、激活。设备登记与证书签发是两步操作。更换实物时还应吊销旧证书，并核实旧连接已退出。
4. 运维中心的「业务对账」接受按北京时间生成的整日成功订单 JSON 数组。每行包含 station、code、battery。一次最多 10 万行。按选定日期整批替换，空数组表示确认当天没有成功订单，尚未导入的日期返回 404。样本最多返回 100 条，差异总数不截断。实体 ERP 的授权、数据传输和增量接口待接入。
5. 「月度分区」按北京时间展示月份。当月与上月不能归档。归档会迁移至同一 PostgreSQL 实例的 cold 模式，依旧参与历史查询和迟到补传。若需另存，可在项目根目录执行以下导出。指定 SWAP_COLD_DIR 后可写入已挂载的独立目录，默认 .run/cold。导出是单次快照，有迟到数据时应重新导出。没有自动删除在线数据。

```bash
source ops/env.sh
python3 ops/archive.py 202201
```

## 身份、证书及密钥

- 本地 OpenIddict 用授权码、PKCE、密码和验证器。三台大屏共享 PostgreSQL 会话，每次请求校验本地账号版本。身份服务使用单实例，未兑换的授权码和短时动态码使用记录保存在内存。重启后重新发起登录。身份目录、签名私钥和大屏共享 Data Protection 密钥需分别备份，保护密钥与密文仍位于同一虚拟机。
- 外部接入预留 SWAP_ISSUER、SWAP_CLIENT_ID、SWAP_CLIENT_SECRET。注册两个回调地址 https://127.0.0.1:5412/signin-oidc 和 https://127.0.0.1:5413/signin-oidc 。需要 HTTPS、可验证的签名和受众、sub、唯一 staff_role、amr 包含 mfa。大屏默认接在内部网络，需要为目标身份源配置受控的网络出口。正式域名还需调整入口及 Federation 的主机白名单，外部人员停用联动未实现。
- 脚本使用 .run/automation.key 的本机特权身份，各大屏仅挂载摘要。它可以执行管理员操作，需保护此文件及 Docker 管理权限。数据库和通道凭据仍保存在 .env。不能将这些文件放入交付包或版本库。
- 每次启动检查一年期设备和服务 TLS 证书，临近 30 天续签并发布 CRL。撤销列表有效 30 天，长期运行应在到期前定期重新发布。换证前先在运维中心停用目标设备，等待该站断开，换证后确认各节点刷新完成再启用。CRL 检查在新握手时生效。示例命令按需单独使用，最后一行会替换 1 号站证书。服务端 TLS 证书续签后要重载相关服务。本地 CA、OIDC 签名和密钥包装证书仍需计划轮换。

```bash
source ops/env.sh
python3 ops/rotate.py --rotate
bash ops/pki.sh
compose run --rm --no-deps -T pki pki 1
```

## 分批验收与资源

- 默认 local 配置共 60 个常驻容器，使用两套指标采集和告警组件、两个入口、一套 Grafana、OpenTelemetry Collector、Tempo、Loki。完整 ha 配置共 64 个容器，后四项也各有两个副本。两套配置复用同一 V14 账本，切换时不启动旧版本。
- 先启动大屏再依次连接四组站点，四组分别建立 2,500、2,500、2,500 和 2,373 条独立 MQTT 客户端连接，另有每组每机房各一条备用中继。独立连接就绪需要时间。站点停用后全站压测会等到该站恢复。CPU 或内存压力会放大重试和时钟偏差。
- 全站并发验收脚本先检查虚拟机内存。低于脚本设置的 920 MiB 余量时分阶段运行，暂时退出绘图、日志、追踪和第 2 个 Prometheus，保留第 1 个 Prometheus 和两台 Alertmanager。期间会有监控目标离线告警，缺失的历史跨度不会自动重建。脚本结束会恢复原先运行的组件。不要同时启动两个演练。若日常模拟已有大量连接中断，可在项目目录先执行 source ops/env.sh，再执行 compose stop -t 12 grafana tempo1 loki1 otel1 prometheus2。此时日志、链路、Grafana 和第二套指标暂不可用。待资源充足后用 bash ops/monitor.sh start 和 bash ops/monitor.sh index 恢复。
- 选择完整监控前先留出内存。在内存紧张的虚拟机上可按阶段减少在线模拟进程后再演练，避免与全站峰值争抢内存。每次切换后执行 index 刷新监控容器映射。
- 机房与高可用演练会临时停止部分 V14 服务，真实写入额外数据。它们是单机容器模拟，无法验证真实断电、公网拥塞或异地数据中心丢失。

```bash
# 常用验收，写入模拟流水
bash 全站并发验收.command
bash 全链路监控验收.command
# 按需开启完整监控，完成后恢复本机配置
SWAP_MONITOR_MODE=ha bash ops/monitor.sh start
bash ops/monitor.sh index
bash 监控切换验收.command
SWAP_MONITOR_MODE=local bash ops/monitor.sh start
bash ops/monitor.sh index
```

两套 Prometheus 分别采集同一组目标并发送给两个 Alertmanager。两个监控入口按健康状态选择后端。完整模式的 Collector 向两套日志与链路库分别写入。各自使用本地卷，长时间中断可能丢失跨度，两份历史没有强一致保证。Grafana 使用相同的只读仪表盘配置，管理状态未共享。单个收件服务离线时依靠上游重试。没有给任何容器开放 Docker 守护进程控制权。

## 告警投递

默认关闭外发。Alertmanager 同时写入大屏收件箱和独立接收器。接收器验证内部凭据，SQLite 持久化后再确认，以指纹、起始时间和阶段去重。外发队列单独重试，初始 5 秒，最大间隔 900 秒。应用层接收方按 Idempotency-Key 去重。自动化测试只向本机发请求。

如以后明确需要外发，在本机 .env 增加 SWAP_ALERT_WEBHOOK_URL 和可选 SWAP_WEBHOOK_TOKEN，再执行以下命令。只支持经证书校验的 HTTPS，不跟随重定向。下游收到包含 eventId 和 alert 的 JSON。配置后新增告警才会外发。撤销配置后重建 receiver 即停止投递，已排队事件仍保留，切换目的地之前应先核查队列。

```bash
source ops/env.sh
compose up -d --no-deps receiver
bash ops/monitor.sh index
```

## 备份与时间点恢复

数据库每六小时尝试一次物理基线备份，校验通过后才切换 LATEST。WAL 按段压缩归档。恢复作业在无网络临时容器里运行，使用只读备份，查询结束销毁恢复实例。必须选用已完成的基线，且目标时刻需要被后续已归档 WAL 覆盖。自动备份覆盖 PostgreSQL，未覆盖证书、站端缓存、RabbitMQ、告警接收库和监控历史。

```bash
bash ops/backup.sh latest
bash ops/backup.sh now
bash ops/backup.sh export
python3 tests/restore.py
```

导出文件和 SHA-256 清单位于 .run/exports，包含敏感数据。设置 SWAP_BACKUP_DIR 可指定自己管理的加密挂载目录。本轮在隔离容器中验证了时间点恢复。备份与在线容器仍在同一虚拟机上，不具备异地灾备能力。历史基线和 WAL 不自动删除，请检查可用空间，定期转存并验证恢复。演示结束可暂停集群，避免持续写满磁盘。

## 验收脚本的适用范围

在工程目录执行 source ops/env.sh 后使用。原始报告由脚本在本地 reports 目录生成，默认不纳入 Git。保留 Python 断言，避免并行执行演练。

| 脚本 | 前提与影响 |
|---|---|
| python3 tests/orders.py | 写入测试订单并演练 2 号模拟设备退役和重新登记，限独立测试环境 |
| python3 tests/partitions.py | 写入 2022 年月界样本，覆盖测试日清单，短暂加入并修复一条模拟汇总差异。新建 V14 库会跳过旧表迁移断言 |
| python3 tests/security.py | 临时账号、角色、会话和审计，短时停启 1 号站 |
| python3 tests/keys.py | 限四个站组未启动时运行，会轮换自动化密钥和 1 号站证书 |
| python3 tests/final.py | 运行中的 V14，使用临时观察员检查动态码复用、授权、账本和容器。参数 --original 只适用于原测试集群 |
| python3 tests/browser.py ops | 本机临时管理员，实际浏览器登录、订单筛选、设备查询、对账、退出 |
| python3 tests/browser.py ui --current | 使用已有全站批次，检查大屏、历史和手机视图。省略 --current 会发新批次 |
| python3 tests/snapshot.py | 用已有 baseline、alerts、monitor 和 trace 报告生成离线 HTML |

## 二次开发

在 Rider 打开 SwapPulseV14.csproj。编辑 C# 或静态页面后用 bash ops/manage.sh build 重建。监控源配置在 monitor，修改后运行 python3 ops/local.py 和 python3 monitor/dashboards.py 再构建。tests 中的 Python 集成测试需要在工程根目录执行，保留断言。浏览器回归还需 Node、playwright-core 与 Chrome，脚本使用临时浏览器配置和经本地 CA 验证的服务公钥。
