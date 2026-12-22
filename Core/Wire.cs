using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using RabbitMQ.Client;

/// <summary>四种进程共用的通信配置。修改主题或分片数量时，需要同时更新站端发布和网关订阅。</summary>
public static class Wire
{
    // 站号固定分片，每条订阅连接承担 493 或 494 座站，避免全站上报集中在单一订阅者上。
    public const int Lanes = 20;
    public static string BoardId => Secret("BOARD_ID");
    public static string WorkerId => Secret("WORKER_NAME");
    public static string[] WorkerUrls(int partition) => partition == 0
        ? ["server1:8110","server3:8110"] : ["server2:8111","server3:8111"];
    public static int CachePort(int node) => node <= 3 ? 6379 : 6380;
    public const int FleetCount = 4;
    // 每组拥有固定的证书卷和 SQLite 卷，缩容只裁去最后一组的尾部。
    public const int FleetCapacity = SwapPulse.StationCatalog.Capacity / FleetCount;
    public static int FirstStation(int index) => index * FleetCapacity + 1;
    public static int LastStation(int index) => Math.Min((index + 1) * FleetCapacity, SwapPulse.StationCatalog.Count);
    public static int FleetSize(int index) => LastStation(index) - FirstStation(index) + 1;
    public static int FleetOf(int station) => (station - 1) / FleetCapacity;
    public static IEnumerable<int> Stations(int index) => Enumerable.Range(FirstStation(index), FleetSize(index));
    public const int Partitions = 2;
    public const int Gateways = 2;
    public const int HeartbeatSeconds = 10;
    public const int Replicas = 2;
    public static int Index(string name, int limit) =>
        int.TryParse(Secret(name), out var id) && id >= 0 && id < limit ? id : throw new InvalidOperationException(name);
    public static int Partition => Index("PARTITION", Partitions);
    public static string QueueFor(int index) => $"swap.completed.v14.{index}";
    // 同一个主题的两份订阅属于同一个共享组。EMQX 将一笔消息分给其中一台在线网关。
    public static string Shared(int lane) => $"$share/swappulse14/swap/{lane}/+/done";
    public static string Topic(int station) => $"swap/{station % Lanes}/{station}/done";
    static readonly Lazy<string> QueueName = new(() => QueueFor(Partition));
    public static string Queue => QueueName.Value;
    public static string Secret(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);
    public static readonly MqttFactory Factory = new();

    // 每次重连使用新会话。站端通过本地待发记录恢复，网关和站端都需要重新订阅。
    static readonly long[] SkipUntil = new long[3];

    /// <summary>服务端按订阅通道或进程随机数分配首选节点，失败后轮换，短暂跳过故障地址。</summary>
    public static async Task Connect(IMqttClient client, string id, int number, CancellationToken ct)
    {
        int step = (number / 3) % 2 + 1;
        for (int i = 0; i < 3; i++)
        {
            int node = (number + i*step) % 3;
            if (i < 2 && Volatile.Read(ref SkipUntil[node]) > Environment.TickCount64) continue;
            try
            {
                await Dial(client, Certificates.Secure($"{id}-dc{node+1}", $"broker{node+1}",8883,id.StartsWith("ingress-")?"ingress":"worker"), ct);
                return;
            }
            catch (Exception) when (!ct.IsCancellationRequested && i < 2)
            {
                Volatile.Write(ref SkipUntil[node], Environment.TickCount64+4000);
            }
        }
        throw new IOException("三个机房都不可用");
    }

    // 约束整个握手过程，避免 TCP 等待数十秒而占住拨号槽。上层会释放本次失败的连接。
    public static async Task Dial(IMqttClient client, MqttClientOptions options, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var result = await client.ConnectAsync(options, timeout.Token).WaitAsync(timeout.Token);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new IOException($"MQTT 握手被拒绝 {result.ResultCode}");
    }

    // 会话编号含目标机房，避免幸存代理等待故障机房踢掉同名旧会话。业务站号、主题和流水号均保持不变。
    public static MqttClientOptions StationOptions(int id, int site) =>
        Certificates.Secure($"station-{id:D5}-dc{site}", $"edge{site}", 1883,id.ToString());

    // 备用通道固定在一个机房，绝不让三条连接因重连全部漂移到同一处。
    public static MqttClientOptions BackupOptions(int group, int site) =>
        Certificates.Secure($"backup-{group}-{site}", $"edge{site}",1884,"relay"+group);
    public static string Receipt(Swap row) => row.ViaSite == 0 ? $"swap/{row.StationId}/ack" :
        $"backup/{FleetOf(row.StationId)}/{row.ViaSite}/{row.StationId}/ack";

    /// <summary>连接建立后检查 SUBACK，要求代理明确授予 QoS 1。冷启动期间订阅被拒会触发重试。</summary>
    public static async Task Subscribe(IMqttClient client, string topic, CancellationToken ct)
    {
        var result = await client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct);
        if (result.Items.Count != 1 || result.Items.Any(i => (int)i.ResultCode != 1))
            throw new InvalidOperationException("未获得 QoS 1 订阅确认，等待重试");
    }

    // QoS 1 允许重投。同一业务事件是否已经计数，由数据库的唯一流水号判定。
    public static MqttApplicationMessage Message(string topic, byte[] bytes) =>
        new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(bytes)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build();

    /// <summary>创建独立连接。禁用客户端自动恢复，由 Reconnect 一并重建通道、消费者和 MQTT 订阅。</summary>
    public static async Task<IConnection> Rabbit(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3),
            UserName = "swaps",
            Password = Secret("MQ_PASSWORD"),
            AutomaticRecoveryEnabled = false,
            RequestedHeartbeat = TimeSpan.FromSeconds(HeartbeatSeconds)
        };
        return await factory.CreateConnectionAsync(new[] {"mq1","mq2","mq3"}, ct);
    }

    // 生产者与消费者必须声明相同的持久队列。网关还需将每条消息标为 Persistent。
    public static async Task Declare(IChannel channel, CancellationToken ct, string? queue = null)
    {
        string name=queue??Queue;
        int partition=name==QueueFor(0)?0:1;
        await Reliability.DeclareDead(channel,partition,ct);
        await channel.QueueDeclareAsync(name, true, false, false,
            new Dictionary<string, object?>
            {
                ["x-queue-type"]="quorum",
                ["x-quorum-initial-group-size"]=3,
                ["x-overflow"]="reject-publish", ["x-delivery-limit"]=30,
                ["x-dead-letter-exchange"]="", ["x-dead-letter-routing-key"]=Reliability.Dead(partition),
                ["x-dead-letter-strategy"]="at-least-once"
            }, cancellationToken: ct);
    }

    /// <summary>每次故障后释放旧会话并等待 1.8 秒再试。应用关闭时用取消令牌结束循环。</summary>
    public static async Task Reconnect(Func<CancellationToken, Task> session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await session(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Telemetry.Fault("messaging.reconnect",ex); Console.Error.WriteLine($"{DateTime.UtcNow:O} {ex.GetType().Name}: {ex.Message}"); }
            await Task.Delay(1800, ct);
        }
    }
}
