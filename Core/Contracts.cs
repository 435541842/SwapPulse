/// <summary>控制面板请求。Action 选择日常频率、全站压测、重复投递或离线实验。</summary>
public record Operation(string Action, int Speed = 1, Guid? RequestId = null);

/// <summary>单次换电状态上报。站端、MQTT、RabbitMQ 和 PostgreSQL 共用这组字段。</summary>
/// <param name="Id">全局唯一的换电流水号。补传、重试和队列重投都必须复用原值。</param>
/// <param name="StationId">站号从 1 开始，访问站点数组时需减 1。</param>
/// <param name="At">状态发生时刻，Unix 秒。跨日补传按此时间归属。</param>
/// <param name="Seconds">实际模拟的换电耗时，单位为秒。</param>
/// <param name="Replayed">事件生成时处于离线状态或由断网实验产生。普通超时重试不改此标识。</param>
/// <param name="Gateway">由接入端写入，站点自报的网关编号不会被采用。</param>
/// <param name="Run">全站压测批次号。日常上报为空，一个批次内有许多不同的 Id。</param>
/// <param name="ViaSite">0 走站点专线，1～3 走站组在相应机房的备用连接。只决定回执路径，不参与幂等键。</param>
/// <param name="TraceParent">跨服务链路的父跨度标识，仅用于观测。</param>
/// <param name="OrderId">站内业务订单号。一次订单的全部状态变化使用同一编号。</param>
/// <param name="BatteryId">参与换电的电池编号。已登记的同一订单不能改绑电池。</param>
/// <param name="Outcome">订单状态。仅第一次成功完成会增加全国换电计数。</param>
public record Swap(Guid Id, int StationId, long At, int Seconds, bool Replayed, Guid? Run, int Gateway = -1, int ViaSite = 0, string? TraceParent = null,
    string? OrderId = null,string? BatteryId = null,string Outcome = "completed");

/// <summary>
/// 一轮压测的站端视角。Started 是 Unix 毫秒，其余 Ms 字段相对于统一放行时刻。
/// Published 统计首发收到 MQTT 确认的笔数，Confirmed 统计收到数据库提交回执的不同站点数。
/// MaxInflight 是尚未完成首发调用的峰值。全部回执到齐之前，延迟只覆盖已返回的站点。
/// </summary>
public record RunInfo(Guid Run, long Started, int Attempts, int Published, int Confirmed, int Failed, int MaxInflight,
    double LaunchMs, double PubAckMs, double RoundTripMs, double P50Ms, double P95Ms, double P99Ms,
    double FirstLaunchMs, double NodeSkewMs, double LaunchSpanMs, double ClockDriftMs, double LastReceiptUtcMs, int Retries);

/// <summary>站端快照。Pending 含离线与在途记录，Active 只表示当前正在执行发布的任务数量。</summary>
public record FleetInfo(int Connected, int[] OfflineIds, int Busy, int Speed, int Pending, long Sent, long Returns,
    long Failed, int Active, RunInfo? Test);

/// <summary>网关快照。Queued 是 RabbitMQ 等待领取的消息数，已被消费者领取但未确认的消息不包含在内。</summary>
public record PipeInfo(bool Ready, long Received, long Published, long Invalid, uint Queued, uint Workers);

/// <summary>分布式批次的两阶段调度。未决定时 StartMs 为空，过期时为 0。</summary>
public record Release(Guid Run, long? StartMs, long StartMonoUs);
public record NodeReport(int Index, int First, int Last, int Connected, int[] OfflineIds, int Busy, int Speed,
    int Pending, long Sent, long Returns, long Failed, int Active, bool Reserved, Guid? Run, long Started,
    int Attempts, int Published, int Confirmed, int Errors, long NextStorm, long Generated,
    int[] Routes, int[] Standby, long BackupSent, long BackupConfirmed, int Away);
public record FleetNode(int Index, int First, int Last, bool Reachable, int Connected, int Pending,
    int Confirmed, bool Reserved);
// 每个网关都能观测两条队列。将消息接入数与队列深度分开，防止重复累加。
public record WorkerNode(string Id, int Partition, bool Consuming);
public record PartitionNode(int Index, string Queue, uint Workers, uint Queued);
public record GatewayNode(int Index, bool Ready, int Lanes, long Received, long Published, long Invalid, PartitionNode[] Partitions, int PausedSeconds);
public record Topology(FleetNode[] Fleets, GatewayNode[] Gateways, PartitionNode[] Partitions, int Lanes,
    int ExpectedWorkers, bool CanStart, int Cooldown, int ReadyGateways);
