# 验证范围与复现步骤

[项目首页](../README.md) · [运维手册](operations.md) · [自动化工作流](../.github/workflows/verify.yml)

## 当前配置 · 9,873 座

| 检查 | 本地结果 |
|---|---|
| .NET 10 Release 构建 | 0 个警告，0 个错误 |
| [目录、路由和回执](../tests/layout/Program.cs) | 遍历 1 至 9,873 号站，覆盖 31 个省级区域。四组站点数为 2,500、2,500、2,500、2,373 |
| 首选机房与消息分区 | 按分配规则，三个机房各 3,291 座，偶数分区 4,936 座，奇数分区 4,937 座 |
| 重复回执 | 每站连续处理两次模拟回执，合并确认数为 9,873 |
| [PostgreSQL](../tests/layout/history.py) | 初始化 9,873 条登记记录，重复执行迁移。导入两组测试明细，历史批次按 10,000、当前批次按 9,873 核对，异常批次为 0 |
| [浏览器](../tests/layout/screen.cjs) | 本地目录与模拟消息驱动页面。核对大屏、站组、分组切换、点选、批次目标及运维视图 |
| [告警规则](../tests/rules.yaml) | promtool 验证两份采集配置、13 条规则及测试场景 |

上述验证没有启动完整集群。9,873 条真实并发 MQTT 连接、长时间运行、机房级网络中断和实际部署延迟仍需单独测量。

### 编译与站号检查

从仓库根目录运行。添加 `--fixture` 可在本地生成浏览器与数据库测试输入。

```bash
dotnet restore SwapPulseV14.csproj --locked-mode
dotnet restore tests/layout/StationSizing.csproj
dotnet build tests/layout/StationSizing.csproj -c Release --no-restore
dotnet tests/layout/bin/Release/net10.0/StationSizing.dll --fixture
```

### 隔离数据库和监控

选用独立 Docker 环境。macOS 下需要启动 Colima 的 `swappulse` 配置。数据库测试使用没有网络的临时容器，数据存放在内存文件系统中。以下命令仅构建监控测试镜像并运行测试，不会启动全部服务。

```bash
source ops/env.sh
docker pull postgres:17-alpine
python3 tests/layout/history.py
docker build -t swappulse-v14-prometheus:local monitor/prometheus
bash ops/test-rules.sh
```

### 浏览器

需要 Node.js、playwright-core 和本机 Chrome。测试默认使用 macOS 的 Chrome 路径，其他环境可设置 `CHROME_PATH`。先执行上面的 `--fixture` 命令。

```bash
npm install --prefix .run/browser --no-save --ignore-scripts playwright-core@1.66.1
export NODE_PATH="$PWD/.run/browser/node_modules"
node tests/layout/screen.cjs
node tests/layout/screen.cjs --preview
```

预览模式需要默认分组图，使用[固定测试数据](../tests/layout/preview.cjs)，输出 `.run/dashboard.png` 和 `.run/heat.png`。浏览器请求通过测试脚本在本地响应。当前 GitHub Actions 运行站号、数据库和告警检查，浏览器测试在本地单独运行。

## 历史实验 · 10,000 座

以下来自调整站点数量前的单机实验，作为设计背景单独列出。原始运维记录不随仓库发布。

- 四组站点预先建立独立 MQTT 连接，统一放行后，记录 10,000 笔首发、10,000 笔业务确认和 10,000 笔唯一换电明细。期间发生 5,050 次重试，成功累计仍只增加 10,000。
- 断开 1,000 个站点后产生 1,000 条待发记录，恢复连接后补传入账 1,000 笔。
- 4 核、6 GB 虚拟机持续运行时出现大量断连。临时停止部分监控服务后连接恢复。严格计时校验因时钟偏移失败。以上结果仅说明该次实验完成了对应功能，不能据此推断持续吞吐量、延迟分位数或生产可用性。

跨物理主机故障、真实运营商网络、现场设备和企业身份源尚未验证。集成测试的前提和副作用见[运维手册](operations.md#验收脚本的适用范围)。
