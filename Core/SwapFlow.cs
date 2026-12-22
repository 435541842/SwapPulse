using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using MQTTnet.Client;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using StackExchange.Redis;
using SwapPulse;

// 换电主流程。先读 Fleet.ExecuteAsync，再按下方 01～05 区域追踪一笔 Swap.Id。
// 01 Fleet 站端落盘并上报  →  02 Ingress 转入持久队列  →  03 Worker 取消息
// 04 Ledger 提交成功后，03 发业务回执给 01，再确认队列消息。05 Board 独立读库并推送大屏。
// 这些类集中在一个文件方便阅读。实际运行时通过 MQTT、RabbitMQ 与 PostgreSQL 跨进程协作。

#region 01 站端 Fleet · 本地落盘、全站并发上报、超时补传

/// <summary>
/// 每站一个 MQTT 客户端。主循环负责状态变更和磁盘事务，网络回调只投递回执。
/// 首次阅读可分别在 StartBurst、Send、CollectReceipts 设置断点。
/// </summary>
public sealed class Fleet : BackgroundService
{
    sealed class Node(int id)
    {
        public int Id => id;
        public int Home => (Id-1)%3+1;
        public volatile IMqttClient? Client;
        public int Misses;
        // Ready 要求 MQTT 连接和回执订阅均已就绪。OfflineUntil 是允许重连的最早 Unix 秒。
        public volatile bool Ready;
        public volatile int Site;
        public long RejoinAt;
        public int Connecting;
        public long OfflineUntil;
        // Until 是距下一次换电完成的模拟秒数。进入最后 Duration 秒后，大屏将其计为换电中。
        public int Duration = Random.Shared.Next(135, 216);
        public double Until = Random.Shared.Next(1, 1250);
    }

    // 业务记录不可变。重发只调整下一次尝试时刻和在途标记，不改变流水号。
    sealed class Envelope(Swap row)
    {
        public Swap Row => row;
        public long RetryAt;
        public long FirstSend;
        public int Attempts;
        public int Sending;
    }

    // 四个站端的全局编号连续且不重叠。站号映射到本地数组前必须减去分区偏移。
    static readonly int Index = Wire.Index("FLEET_ID", Wire.FleetCount);
    static readonly int First = Wire.FirstStation(Index);
    readonly Node[] _nodes = Wire.Stations(Index).Select(i => new Node(i)).ToArray();
    readonly HttpClient _coordinator = new() { Timeout = TimeSpan.FromMilliseconds(1400) };
    record Request(Guid Run, TaskCompletionSource<bool> Ready);
    Request? _prep;
    List<Swap>? _staged;
    Task<Release>? _decision;
    readonly ConcurrentQueue<(int StationId, Guid Id, int Site)> _acks = new();
    readonly ConcurrentDictionary<Guid, Envelope> _pending = new();
    readonly SemaphoreSlim _dialers = new(32);
    // 面板请求来自 HTTP 线程，队列把指令转交给唯一持有 SQLite 连接的主循环。
    readonly ConcurrentQueue<Operation> _commands = new();
    readonly Lock _commandLock = new();
    volatile int _speed = 1;
    volatile Burst? _run;
    volatile Swap? _previous;
    volatile bool _reserved;
    long _sent, _failed, _returns, _generated;
    int _active;
    long _nextStorm;
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>站端主循环。按回执清理、生成事件、事务落盘、网络发送的顺序推进。</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var store = new Outbox();
        // 若进程在准备后、发令前重启，普通补传也须遵守原定业务时刻。
        foreach (var row in store.Open())
        {
            if (!StationCatalog.Active(row.StationId) || Wire.FleetOf(row.StationId)!=Index)
                throw new InvalidDataException("待发卷含非当前站组记录，请先用原配置完成补传。");
            _pending[row.Id] = new Envelope(row) { RetryAt = row.At };
        }
        foreach (int site in Enumerable.Range(1, 3))
            _ = Wire.Reconnect(token => KeepBackup(site, token), ct);

        _staged = store.LoadStage();
        if (_staged != null)
        {
            if (!_staged.Select(s=>s.StationId).Order().SequenceEqual(Wire.Stations(Index)))
                throw new InvalidDataException("预备批次与站点范围不一致，请先用原配置结清。");
            _reserved = true;
            _decision = WaitForDecision(_staged[0].Run!.Value, ct);
        }
        long lastConnectCheck = Now - 1;
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var done = CollectReceipts();
            var added = new List<Swap>();
            long now = Now;
            if (now > lastConnectCheck)
            {
                foreach (var node in _nodes)
                    if (Access.Disabled(node.Id)) {
                        if(node.Ready){node.Ready=false; _=Disconnect(node);}
                    } else if (!node.Ready && node.Connecting == 0 && node.OfflineUntil <= now && node.RejoinAt <= now)
                        _ = Connect(node, ct);
                // 机房恢复稳定后逐步回切。先建新连接再断旧连接，不抢占故障期间的拨号资源。
                if (!_reserved && _nodes.All(n=>n.Ready) && _backup.All(c=>c?.IsConnected==true))
                {
                    int budget = 32;
                    foreach (var node in _nodes)
                    {
                        if (node.Site==node.Home || node.Connecting!=0 || node.RejoinAt>now ||
                            now-Volatile.Read(ref _upSince[node.Home-1])<10) continue;
                        _ = Connect(node, ct, returnHome:true);
                        if (--budget==0) break;
                    }
                }
                lastConnectCheck = now;
            }

            // 暂停和倍速仅影响日常事件。连接检查、故障恢复和压测始终按真实时间运行。
            double advance = clock.Elapsed.TotalSeconds * _speed;
            clock.Restart();
            GenerateDailySwaps(added, advance);
            await ApplyCommands(added, now, ct);

            // 先把本轮变更提交到 SQLite，再让网络任务看见新增记录。
            // 即使在发送后、清理前崩溃，重启后也能用相同 Id 重发，由 Ledger 去重。
            store.Store(added, done);
            Interlocked.Add(ref _generated, added.Count);
            foreach (var row in added) _pending[row.Id] = new Envelope(row);

            TickLaunch(store, ct);
            if (_reserved && _staged == null && _run is { } test && !_pending.Values.Any(e => e.Row.Run == test.Id))
            {
                lock (_commandLock)
                    if (_prep == null && _commands.IsEmpty) _reserved = false;
            }
            DispatchPending(now, ct);
        }
    }

    /// <summary>处理业务回执。校验 16 字节流水号和主题，后缀可携带 55 字节 W3C 上下文，避免跨站误删。</summary>
    void ListenForReceipts(Node node, IMqttClient client)
    {
        client.DisconnectedAsync += _ =>
        {
            // 突发断线后打散 同一机房设备的重连。在此期间普通新事件可立即经其他机房发送。
            lock (node)
            {
                if (!ReferenceEquals(node.Client, client)) return Task.CompletedTask;
                if (node.Ready) node.RejoinAt = Now + Random.Shared.Next(1, 4);
                node.Ready = false;
            }
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += args =>
            Receipt(args.ApplicationMessage, node.Id, 0);
    }

    // 每个站组在每个机房另建一条独立的常驻通道，只用于故障时的中继。
    // 同一条业务流水的两种路径都经 Ingress、Rabbit 和 Ledger，任何 MQTT 确认均不能直接清理待发箱。
    readonly IMqttClient?[] _backup = new IMqttClient?[3];
    readonly long[] _upSince = new long[3];
    long _backupSent, _backupConfirmed;
    async Task KeepBackup(int site, CancellationToken ct)
    {
        using var client = Wire.Factory.CreateMqttClient();
        client.ApplicationMessageReceivedAsync += a => Receipt(a.ApplicationMessage, 0, site);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += _ => { lost.TrySetResult(); return Task.CompletedTask; };
        try
        {
            await Wire.Dial(client, Wire.BackupOptions(Index, site), ct);
            await Wire.Subscribe(client, $"backup/{Index}/{site}/+/ack", ct);
            Volatile.Write(ref _upSince[site-1], Now);
            Volatile.Write(ref _backup[site-1], client);
            await lost.Task.WaitAsync(ct);
        }
        finally { Volatile.Write(ref _backup[site-1], null); }
    }

    // 优先选择不同于刚断开的机房。站端模拟主动断网时，备用链路也必须禁用。
    int BackupFor(Node n)
    {
        if (n.OfflineUntil > Now) return 0;
        for (int i=0; i<3; i++)
        {
            int site = (n.Id+i)%3+1;
            if (site!=n.Site && Volatile.Read(ref _backup[site-1])?.IsConnected==true) return site;
        }
        return 0;
    }

    Task Receipt(MQTTnet.MqttApplicationMessage message, int station, int site)
    {
        var bytes = message.PayloadSegment;
        if (bytes.Count is not (16 or 71)) return Task.CompletedTask;
        var id = new Guid(bytes.AsSpan()[..16]);
        if (!_pending.TryGetValue(id, out var item)) return Task.CompletedTask;
        var row = item.Row;
        if ((site==0 && row.StationId!=station) || message.Topic!=Wire.Receipt(row with { ViaSite=site }))
            return Task.CompletedTask;
        if (_run is { } test && row.Run == test.Id) test.Reply(row.StationId);
        var parent=bytes.Count==71 ? System.Text.Encoding.ASCII.GetString(bytes.AsSpan()[16..]) : row.TraceParent;
        Telemetry.Mark(row with { TraceParent=parent },"station.receipt");
        _acks.Enqueue((row.StationId, id, site));
        return Task.CompletedTask;
    }

    /// <summary>只有第一次成功移除待发项的回执才会计数。同一 Id 的额外回执可安全忽略。</summary>
    List<Guid> CollectReceipts()
    {
        var done = new List<Guid>();
        while (_acks.TryDequeue(out var ack))
        {
            if (!_pending.TryRemove(ack.Id, out var sent)) continue;
            Telemetry.Latency(sent.FirstSend);
            done.Add(ack.Id);
            if (ack.Site!=0) Interlocked.Increment(ref _backupConfirmed);
            _returns++;
            _previous = sent.Row;
        }
        return done;
    }

    // 积压达到 10 万笔时暂停生成普通记录，主循环仍继续尝试清空队列。
    void GenerateDailySwaps(List<Swap> added, double advance)
    {
        if (_speed <= 0 || _pending.Count >= 100000) return;
        foreach (var node in _nodes)
        {
            node.Until -= advance;
            if (node.Until > 0) continue;
            added.Add(New(node, !node.Ready));
            node.Duration = Random.Shared.Next(135, 216);
            node.Until = Random.Shared.Next(350, 2160);
        }
    }

    /// <summary>按控制指令准备换电记录。这里负责生成数据，实际发送在 SQLite 提交以后。</summary>
    async Task ApplyCommands(List<Swap> added, long now, CancellationToken ct)
    {
        while (_commands.TryDequeue(out var op))
        {
            if (op.Action == "duplicate" && _previous is { } prior &&
                     !_pending.ContainsKey(prior.Id) && added.All(x => x.Id != prior.Id))
            {
                // 用上一笔已确认的原始对象验证数据库幂等性。
                added.Add(prior);
            }
            else if (op.Action.StartsWith("outage"))
            {
                // 先阻止轮询器重连，再关闭真实 MQTT 连接，每个受影响的站至少暂存一笔。
                var victims = _nodes.Take(op.Action == "outage" ? 1 : 1000).ToArray();
                foreach (var node in victims)
                {
                    lock (node)
                    {
                        node.OfflineUntil = now + 20;
                        node.Ready = false;
                    }
                }
                var options = new ParallelOptions { MaxDegreeOfParallelism = 96, CancellationToken = ct };
                await Parallel.ForEachAsync(victims, options, async (node, _) => await Disconnect(node));
                added.AddRange(victims.Select(node => New(node, true)));
            }
        }
    }

    /// <summary>一次只预留一个批次。主循环把本组记录写到独立的预备表后，才向协调端返回就绪。</summary>
    public async Task<IResult> Prepare(Guid id, CancellationToken ct)
    {
        var req = new Request(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_commandLock)
        {
            if (_reserved || _nodes.Any(n => !n.Ready) || _pending.Count > 5000 || Now < _nextStorm)
                return Results.Conflict();
            _reserved = true;
            _prep = req;
        }
        await req.Ready.Task.WaitAsync(ct);
        return Results.Ok();
    }

    void TickLaunch(Outbox store, CancellationToken ct)
    {
        Request? req;
        lock (_commandLock) { req = _prep; _prep = null; }
        if (req != null)
        {
            _staged = _nodes.Select(n => New(n, false, req.Run)).ToList();
            store.Stage(_staged);
            _decision = WaitForDecision(req.Run, ct);
            req.Ready.SetResult(true);
        }
        if (_decision?.IsFaulted == true) throw _decision.Exception!;
        if (_staged == null || _decision is not { IsCompletedSuccessfully: true }) return;
        var decision = _decision.Result;
        var due = decision.StartMs!.Value;
        var rows = _staged;
        _staged = null;
        _decision = null;
        if (due == 0)
        {
            // 只有协调端明确取消才丢弃这一轮尚未放行的模拟记录。
            store.Store([], [], clearStage: true);
            _reserved = false;
            return;
        }
        // 业务时间以全局目标时刻为准。将预备表转到待发箱和清理预备表共用 SQLite 事务。
        rows = rows.Select(row => row with { At = due / 1000 }).ToList();
        store.Store(rows, [], clearStage: true);
        Interlocked.Add(ref _generated, rows.Count);
        foreach (var row in rows) _pending[row.Id] = new Envelope(row);
        _nextStorm = due / 1000 + 10;
        // 虚拟机重启后单调时钟可能归零，旧的已放行批次应立即恢复，不能按重启前的时钟长时间等待。
        var target = decision.StartMonoUs;
        if (Math.Abs((target - Burst.NowUs) / 1000 - (due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) > 3000)
            target = Burst.NowUs + Math.Max(0, due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) * 1000;
        StartBurst(rows, new Burst(rows[0].Run!.Value, due, target, Index), ct);
    }

    // 决定丢失时保留预备表并重查。协调端重启后可从 PostgreSQL 还原同一个发令时刻。
    async Task<Release> WaitForDecision(Guid run, CancellationToken ct)
    {
        // 站端直接轮询三个独立副本。发起预备的那台机器宕机后也能获得已持久化的决定。
        int server = Index % 3;
        while (true)
        {
            try
            {
                server = server % 3 + 1;
                var result = await _coordinator.GetFromJsonAsync<Release>($"http://edge{server}:8080/api/releases/{run}", ct);
                if (result?.StartMs != null) return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                await Task.Delay(500, ct);
            }
            await Task.Delay(50, ct);
        }
    }

    /// <summary>每组内的站点异步任务先等本地 gate。四个 gate 使用同一宿主内核的单调时间目标。</summary>
    void StartBurst(List<Swap> rows, Burst burst, CancellationToken ct)
    {
        _run = burst;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var row in rows)
            _ = Send(_pending[row.Id], burst, barrier.Task, ct);
        _ = ReleaseAt(burst, barrier, ct);
    }

    static async Task ReleaseAt(Burst burst, TaskCompletionSource barrier, CancellationToken ct)
    {
        try
        {
            long left;
            while ((left = burst.TargetUs - Burst.NowUs) > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(left/1000d)), ct);
            barrier.SetResult();
        }
        catch (OperationCanceledException) { barrier.TrySetCanceled(ct); }
    }

    /// <summary>每个轮询周期最多调度 600 笔常规发送或补发。压测首发不受该限额约束。</summary>
    void DispatchPending(long now, CancellationToken ct)
    {
        int budget = 600;
        foreach (var item in _pending.Values)
        {
            var node = _nodes[item.Row.StationId - First];
            if (Access.Disabled(node.Id) || item.RetryAt > now || Volatile.Read(ref item.Sending) != 0 || (!node.Ready && BackupFor(node)==0))
                continue;
            _ = Send(item, null, null, ct);
            if (--budget == 0) break;
        }
    }

    /// <summary>发送一笔换电。全站压测首发会等统一信号，普通记录和超时重试可以直接发送。</summary>
    async Task Send(Envelope item, Burst? burst, Task? gate, CancellationToken ct)
    {
        // 先占用在途标记再等信号，避免同一条记录被下方的补发扫描重复调度。
        if (Interlocked.Exchange(ref item.Sending, 1) != 0) return;
        var e = item.Row;
        var n = _nodes[e.StationId - First];
        if (gate != null) await gate;
        Interlocked.Increment(ref _active);
        if (++item.Attempts > 1 && _run is { } test && test.Id == e.Run) test.Retry();
        burst?.Launched(n.Id);
        if (item.FirstSend==0) item.FirstSend=Stopwatch.GetTimestamp();
        using var report=new Telemetry.Step(e,"mqtt.publish",ActivityKind.Producer);
        bool ok = false;
        try
        {
            int via = n.Ready && n.Client?.IsConnected==true ? 0 : BackupFor(n);
            if (via==0 && !n.Ready) return;
            var client = via==0 ? n.Client : Volatile.Read(ref _backup[via-1]);
            if (client == null) return;
            var body = report.Next with { ViaSite=via };
            var result = await client.PublishAsync(Wire.Message(Wire.Topic(n.Id), JsonSerializer.SerializeToUtf8Bytes(body)), ct);
            if (via!=0 && result.IsSuccess) Interlocked.Increment(ref _backupSent);
            // 到这里 MQTT 代理接受了发布。数据库提交后，Worker 还会发一条携带 Id 的业务回执。
            ok = result.IsSuccess;
            if (ok) { report.Ok(); Interlocked.Increment(ref _sent); }
        }
        catch (Exception ex) { if (n.Id == First) Console.Error.WriteLine(ex.Message); }
        finally
        {
            if (!ok) Interlocked.Increment(ref _failed);
            burst?.PublishedResult(n.Id, ok);
            Interlocked.Decrement(ref _active);
            // MQTT 已确认时给账本留出处理时间。失败则先快速重试，多次失败逐步退避并打散同秒重投。
            // 一次已发布但未收业务回执的记录可能卡在失联路由，限制最长退避并分散重传。
            int delay = Math.Min(24, (ok ? 12 : 2) << Math.Min(4, item.Attempts - 1));
            item.RetryAt = Now + delay + Random.Shared.Next(1 + delay / 3);
            Interlocked.Exchange(ref item.Sending, 0);
        }
    }

    // 断线时先选备用连接已订阅成功的机房，再轮询所有入口。首连按站号平均分布。
    int ChooseSite(Node node)
    {
        if (node.Site==0 && node.Misses==0) return node.Home;
        int step = (node.Id-1)/3%2+1;
        int start = (node.Home-1 + node.Misses*step)%3;
        for (int i=0; i<3; i++)
        {
            int index=(start+i*step)%3;
            if (Volatile.Read(ref _backup[index])?.IsConnected==true) return index+1;
        }
        return start+1;
    }

    /// <summary>先订阅再切换。有旧通道时，在新通道准备好前继续用旧通道收发。</summary>
    async Task Connect(Node n, CancellationToken ct, bool returnHome=false)
    {
        if (Interlocked.Exchange(ref n.Connecting, 1) != 0) return;
        await _dialers.WaitAsync(ct);
        IMqttClient? candidate=null;
        try
        {
            if (Access.Disabled(n.Id) || (!returnHome && n.Ready) || n.OfflineUntil>Now) return;
            int site = returnHome ? n.Home : ChooseSite(n);
            candidate=Wire.Factory.CreateMqttClient();
            ListenForReceipts(n,candidate);
            await Wire.Dial(candidate, Wire.StationOptions(n.Id,site),ct);
            await Wire.Subscribe(candidate, $"swap/{n.Id}/ack", ct);
            IMqttClient? old;
            lock(n)
            {
                if (n.OfflineUntil>Now || !candidate.IsConnected) return;
                old=n.Client;
                n.Client=candidate;
                n.Site=site;
                n.Misses=0;
                n.Ready=true;
                candidate=null;
            }
            // 旧会话的延迟断连回调不会再把新连接标成离线。
            old?.Dispose();
        }
        catch (Exception e)
        {
            n.Misses++;
            if (returnHome) n.RejoinAt=Now+10;
            if (n.Id == First) Console.Error.WriteLine("站点连接重试 " + e.Message);
        }
        finally { candidate?.Dispose(); _dialers.Release(); Volatile.Write(ref n.Connecting,0); }
    }

    // 唯一创建流水号的位置。重试与重复上报使用现有 Swap，不能再调用 New。
    static Swap New(Node n, bool replay = false, Guid? run = null) =>
        Telemetry.Mark(new Swap(Guid.NewGuid(), n.Id, Now, n.Duration, replay, run, OrderId:"SO-"+Guid.NewGuid().ToString("N"), BatteryId:$"BAT-{n.Id:D5}-{Random.Shared.Next(32):D2}"),"station.created");
    async Task Disconnect(Node n)
    {
        try { if (n.Client is { } client) await client.DisconnectAsync(); } catch (Exception) { n.Ready = false; }
    }

    /// <summary>给大屏提供实时状态。离线和换电中互斥，其余在线站点计为空闲。</summary>
    public NodeReport Status()
    {
        var down = _nodes.Where(n => !n.Ready).Select(n => n.Id).ToArray();
        var t = _run;
        return new(Index, First, First + _nodes.Length - 1, _nodes.Length - down.Length, down,
            _nodes.Count(n => n.Ready && n.Until <= n.Duration), _speed, _pending.Count, _sent, _returns, _failed,
            _active, _reserved, t?.Id, t?.Started ?? 0, t?.Attempts ?? 0, t?.Published ?? 0, t?.Confirmed ?? 0, t?.Failed ?? 0, Interlocked.Read(ref _nextStorm), Interlocked.Read(ref _generated),
            Enumerable.Range(1,3).Select(i=>_nodes.Count(n=>n.Ready && n.Site==i)).ToArray(),
            _backup.Select(c=>c?.IsConnected==true ? 1 : 0).ToArray(),
            Interlocked.Read(ref _backupSent), Interlocked.Read(ref _backupConfirmed),
            _nodes.Count(n=>n.Ready && n.Site!=n.Home));
    }
    public TraceSet? Trace() => _run?.Samples();

    /// <summary>检查冷却时间与在线状态，接受指令只表示已排队。实际完成数请看业务回执和批次查库结果。</summary>
    public IResult Control(Operation op)
    {
        lock (_commandLock)
        {
            switch (op.Action)
            {
                case "speed" when op.Speed is 0 or 1 or 5 or 20:
                    _speed = op.Speed;
                    break;
                case "duplicate" when _previous != null && !_pending.ContainsKey(_previous.Id):
                    _commands.Enqueue(op);
                    break;
                case "outage" or "outage1000":
                    if (_reserved || Now < _nextStorm || _nodes.Any(n => !n.Ready)) return Results.Conflict("等待站点全部在线");
                    _nextStorm = Now + 20;
                    _commands.Enqueue(op);
                    break;
                default: return Results.BadRequest("暂无可重报的换电记录或操作无效");
            }
            return Results.Ok(new { ok = true });
        }
    }
}

#endregion

#region 02 网关 Ingress · MQTT 校验、二十路分流、RabbitMQ 发布确认

/// <summary>双网关共享订阅。每个网关可独立接收全部 20 路，不依赖另一个网关的存活状态。</summary>
public sealed class Ingress : BackgroundService
{
    readonly int _id = Wire.Index("GATEWAY_ID", Wire.Gateways);
    long _received, _published, _invalid;
    int _lanes;
    readonly PartitionNode[] _parts = Enumerable.Range(0,Wire.Partitions)
        .Select(i => new PartitionNode(i, Wire.QueueFor(i), 0, 0)).ToArray();

    // 故障演练只断开本进程的实际订阅，不需要把 Docker 控制权限暴露给大屏。到期自动恢复。
    long _pauseUntil;
    int Remaining => (int)Math.Max(0,(Interlocked.Read(ref _pauseUntil)-Environment.TickCount64+999)/1000);
    public IResult Drill(Operation op)
    {
        if (_id != 1 || op.Action is not ("pauseGate" or "resumeGate")) return Results.BadRequest();
        Interlocked.Exchange(ref _pauseUntil, op.Action == "pauseGate" ? Environment.TickCount64+90000 : 0);
        return Results.Ok();
    }
    public GatewayNode Status() => new(_id, _lanes == Wire.Lanes && Remaining==0, _lanes, _received, _published, _invalid, _parts, Remaining);

    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        Enumerable.Range(0, Wire.Lanes).Select(lane => Wire.Reconnect(t => Run(lane, t), ct)));

    // 即使两次投递由不同网关处理，也必须送往同一个队列。分区由线路决定，与网关编号无关。
    async Task Run(int lane, CancellationToken stop)
    {
        while (Remaining > 0) await Task.Delay(300, stop);
        var partition = lane % Wire.Partitions;
        var destination = Wire.QueueFor(partition);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = session.Token;
        await using var rabbit = await Wire.Rabbit(ct);
        // 开启发布确认与确认跟踪。监控使用另一通道，避免与消息发布互相干扰。
        await using var output = await rabbit.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
        await using var monitor = await rabbit.CreateChannelAsync(cancellationToken: ct);
        await Wire.Declare(monitor, ct, destination);
        using var mqtt = Wire.Factory.CreateMqttClient();

        // 有界缓冲满时 WriteAsync 会等待。它只用于调节速率，故障恢复仍依靠站端磁盘记录。
        var queue = Channel.CreateBounded<Swap>(1024);
        mqtt.ApplicationMessageReceivedAsync += async args =>
        {
            var a = args.ApplicationMessage;
            // 限流不回业务确认，站端保留 SQLite 中的原始流水，稍后重发。
            if(!Reliability.Permit())return;
            if (a.PayloadSegment.Count > 1024) { Interlocked.Increment(ref _invalid); return; }
            try
            {
                // 站号必须符合路由主题，拒绝空流水、非法耗时以及明显超前的时间戳。
                var e = JsonSerializer.Deserialize<Swap>(a.PayloadSegment.AsSpan());
                if (e == null || !Orders.Valid(e) || Access.Disabled(e.StationId) || e.Id == Guid.Empty || e.ViaSite is < 0 or > 3 || e.StationId is < 1 or > StationCatalog.Count || e.Seconds is < 1 or > 3600 ||
                   e.At < 1 || e.At > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60 || a.Topic != Wire.Topic(e.StationId) || e.StationId % Wire.Lanes != lane)
                { Interlocked.Increment(ref _invalid); return; }
                // 由网关盖上自己的编号，账本记录首次成功入库所走的链路。
                using var received=new Telemetry.Step(e with {Gateway=_id},"ingress.receive",ActivityKind.Consumer);
                await queue.Writer.WriteAsync(received.Next,ct);
                received.Ok();
            }
            catch (JsonException) { Interlocked.Increment(ref _invalid); return; }
            Interlocked.Increment(ref _received);
        };
        await Wire.Connect(mqtt, $"ingress-{_id}-{lane}", lane+_id, ct);
        await Wire.Subscribe(mqtt, Wire.Shared(lane), ct);
        Interlocked.Increment(ref _lanes);

        // 长时间冻结进程后，网络线程可能还没收到断连通知，IsOpen 仍是旧值。
        // 监测循环若超过一个心跳周期未调度，不再向旧通道提交新发布。站端会按原 ID 重试。
        long lastCheck = Environment.TickCount64;
        bool SessionFresh() => Environment.TickCount64 - Volatile.Read(ref lastCheck) < Wire.HeartbeatSeconds * 1000L
                               && rabbit.IsOpen && output.IsOpen && !ct.IsCancellationRequested;

        // 同一路顺序发布，最多一起等待 192 个确认。只有整组成功才更新本进程的发布统计。
        async Task Publish(Swap row)
        {
            using var sent=new Telemetry.Step(row,"rabbitmq.publish",ActivityKind.Producer);
            var props = new BasicProperties { Persistent = true, ContentType = "application/json" };
            await output.BasicPublishAsync("",destination,true,props,JsonSerializer.SerializeToUtf8Bytes(sent.Next),ct);
            sent.Ok();
        }
        var sender = Task.Run(async () =>
        {
            var confirms = new List<Task>(192);
            while (await queue.Reader.WaitToReadAsync(ct))
            {
                if (!SessionFresh()) return;
                confirms.Clear();
                while (confirms.Count < 192 && SessionFresh() && queue.Reader.TryRead(out var data))
                {
                    confirms.Add(Publish(data));
                }
                await Task.WhenAll(confirms);
                Interlocked.Add(ref _published, confirms.Count);
            }
        }, ct);
        try
        {
            while (Remaining == 0 && mqtt.IsConnected && SessionFresh() && !sender.IsCompleted)
            {
                Volatile.Write(ref lastCheck, Environment.TickCount64);
                // 被消费者取走但尚未确认的消息不在 MessageCount 中，“队列待取为零”不能代表全部入库。
                // 每个网关只在第 0、1 路查队列，避免 40 个订阅重复轮询代理。
                if (lane < Wire.Partitions)
                {
                    var q = await monitor.QueueDeclarePassiveAsync(destination, ct);
                    _parts[partition] = new(partition, destination, q.ConsumerCount, q.MessageCount);
                }
                await Task.Delay(750, ct);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _lanes);
            if (lane < Wire.Partitions) _parts[partition] = new(partition, destination, 0, 0);
            // 任一侧断开后结束当前发送循环，外层 Wire.Reconnect 重新建立整路连接。
            session.Cancel();
            try { await sender; } catch (OperationCanceledException) { }
        }
    }
}

#endregion

#region 03 消费者 Worker · 批量提交、站端回执、队列确认

/// <summary>每个分区有两个独立消费者进程竞争同一队列，每个进程在自己的通道内顺序处理批次。</summary>
public sealed class Worker(NpgsqlDataSource db) : BackgroundService
{
    volatile bool _consuming;
    public WorkerNode Status() => new(Wire.WorkerId, Wire.Partition, _consuming);
    protected override Task ExecuteAsync(CancellationToken ct) => Wire.Reconnect(async token =>
    {
        try { await Run(token); }
        finally { _consuming = false; }
    }, ct);

    /// <summary>读取一批，提交数据库，发布业务回执，最后确认 RabbitMQ 消息。</summary>
    async Task Run(CancellationToken ct)
    {
        using var mqtt = Wire.Factory.CreateMqttClient();
        await Wire.Connect(mqtt, "worker-" + Wire.WorkerId, Random.Shared.Next(6), ct);
        await using var rabbit = await Wire.Rabbit(ct);
        await using var input = await rabbit.CreateChannelAsync(cancellationToken: ct);
        await Wire.Declare(input, ct);

        // 单通道最多预取 192 条未确认消息。即使 staging 没有显式容量，代理也会限制在途消息数。
        await input.BasicQosAsync(0, 192, false, ct);
        var staging = Channel.CreateUnbounded<(ulong Tag, Swap? Row)>();
        var consumer = new AsyncEventingBasicConsumer(input);
        consumer.ReceivedAsync += (_, msg) =>
        {
            var row=Reliability.Decode(msg.Body,Wire.Partition);
            staging.Writer.TryWrite((msg.DeliveryTag,row==null?null:Telemetry.Mark(row,"rabbitmq.consume")));
            return Task.CompletedTask;
        };
        // autoAck 为 false。若消费者中途退出，通道关闭后未确认消息可重新投递。
        consumer.UnregisteredAsync += (_, _) => { _consuming = false; return Task.CompletedTask; };
        await input.BasicConsumeAsync(Wire.Queue, false, consumer, ct);
        _consuming = true;
        while (_consuming && input.IsOpen && mqtt.IsConnected)
        {
            // 空闲时每秒检查连接状态。应用关闭的取消信号仍要向上传递。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1000);
            try { await staging.Reader.WaitToReadAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            // 给后续消息 9 毫秒的聚合时间，单批最多 96 笔，减少数据库往返。
            await Task.Delay(9, ct);
            var records = new List<Swap>(96);
            ulong lastTag = 0;
            int scanned=0;
            while (++scanned<=96 && staging.Reader.TryRead(out var item))
            {
                if(item.Row==null)
                {
                    // 在唯一的确认循环拒收坏消息。无效负载由仲裁队列死信路由持久保存。
                    await input.BasicRejectAsync(item.Tag,false,ct);
                    continue;
                }
                lastTag = item.Tag;
                records.Add(item.Row);
            }

            if(records.Count==0)continue;
            // ① 只有 PostgreSQL 成功提交，才允许向站点回执。此处抛错会结束会话并释放通道。
            // 选主期间不确认队列。连接中断时数据库可能已经提交，重试同一组 ID 仍然幂等。
            for (int attempt=0; ; attempt++)
            {
                try
                {
                    await Reliability.Breaker.Wait(ct);
                    // 每笔流水有各自的父链路。它们共用一次真实 SQL 提交，耗时区间重叠，不能求和。
                    var spans=records.Select(r=>new Telemetry.Step(r,"postgres.commit",ActivityKind.Client)).ToArray();
                    try
                    {
                        var outgoing=spans.Select(t=>t.Next).ToList();
                        var confirmed=await Ledger.Commit(db,outgoing,ct);
                        Reliability.Breaker.Success();
                        foreach(var span in spans) span.Ok();
                        records=confirmed;
                    }
                    finally { foreach(var span in spans) span.Dispose(); }
                    break;
                }
                catch (Exception ex) when (attempt < 16 && input.IsOpen && !ct.IsCancellationRequested &&
                    (ex is NpgsqlException { IsTransient: true } or TimeoutException or PostgresException { SqlState: "25006" }))
                {
                    Reliability.Breaker.Failure();
                    await Task.Delay(Math.Min(3000, 300 * (attempt + 1)) + Random.Shared.Next(250), ct);
                }
            }

            // ② 重复投递的记录也要回执。即使上次提交成功，原回执仍可能在网络中丢失。
            var replies = await Task.WhenAll(records.Select(async row => {
                using var ack=new Telemetry.Step(row,"worker.ack",ActivityKind.Producer);
                var reply=await mqtt.PublishAsync(Wire.Message(Wire.Receipt(row),Telemetry.Ack(ack.Next)),ct);
                if(reply.IsSuccess)ack.Ok();
                return reply;
            }));
            if (replies.Any(r => !r.IsSuccess)) throw new IOException("业务回执发布被拒绝，保留未确认的队列投递");

            // ③ multiple 为 true 会确认直到 lastTag 的所有投递。这里依赖单通道顺序处理，
            // 若改成多批并行，就必须防止较快批次提前确认其他尚未提交的消息。
            await input.BasicAckAsync(lastTag, true, ct);
        }
    }
}

#endregion

#region 04 账本 Ledger · PostgreSQL 唯一键、原子汇总、批次对账

/// <summary>PostgreSQL 业务账本。新流水及其全部汇总在一次语句提交中生效。</summary>
public static class Ledger
{
    // swaps 是明细，minutes 和 station_day 是时间与地域汇总，counters 记录各消费者累计结果。
    // occurred 是业务发生时间。recorded 是写入时间，供实时流水按到达顺序展示。
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS launches (
          id uuid PRIMARY KEY, expires timestamptz NOT NULL, start_ms bigint, start_mono_us bigint, metrics jsonb
        );
        -- 旧批次均以 10,000 站发令。新批次在准备阶段写入实际目标数。
        ALTER TABLE launches ADD COLUMN IF NOT EXISTS expected integer NOT NULL DEFAULT 10000;
        ALTER TABLE launches ALTER COLUMN expected DROP DEFAULT;
        CREATE TABLE IF NOT EXISTS swaps (
          id uuid NOT NULL, station_id integer NOT NULL CHECK (station_id BETWEEN 1 AND 10000),
          occurred bigint NOT NULL, seconds integer NOT NULL CHECK (seconds BETWEEN 1 AND 3600),
          replayed boolean NOT NULL, run_id uuid, worker text NOT NULL, gateway int NOT NULL CHECK(gateway IN (0,1)), recorded timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(id,occurred)
        ) PARTITION BY RANGE(occurred);
        ALTER TABLE swaps ADD COLUMN IF NOT EXISTS traceparent text;
        -- 全局唯一性由不分区的 order_events.id 和 swap_orders(station,code) 保证。
        CREATE INDEX IF NOT EXISTS swaps13_time ON swaps(occurred DESC);
        CREATE INDEX IF NOT EXISTS swaps13_run ON swaps(run_id) WHERE run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS swaps13_recorded ON swaps(recorded DESC);
        CREATE TABLE IF NOT EXISTS minutes (
          minute bigint PRIMARY KEY, n bigint NOT NULL, duration bigint NOT NULL
        );
        CREATE TABLE IF NOT EXISTS station_day (
          day bigint NOT NULL, station_id int NOT NULL, n bigint NOT NULL, PRIMARY KEY(day,station_id)
        );
        CREATE TABLE IF NOT EXISTS counters (
          worker text PRIMARY KEY, accepted bigint NOT NULL, duplicates bigint NOT NULL, replayed bigint NOT NULL
        );
        """;

    // 唯一键和所有统计更新在同一条 PostgreSQL 语句中提交。仅 RETURNING 的新记录参加统计。
    const string Insert = """
        -- 以换电流水 Id 去重，同一站下一次正常换电有自己的新 Id。
        WITH inserted AS (
          INSERT INTO swaps (id, station_id, occurred, seconds, replayed, run_id, worker, gateway, traceparent)
          SELECT "Id","StationId","At","Seconds","Replayed","Run",@worker,"Gateway","TraceParent"
          FROM jsonb_to_recordset(@rows::jsonb)
            AS r("Id" uuid,"StationId" integer,"At" bigint,"Seconds" integer,"Replayed" boolean,"Run" uuid,"Gateway" integer,"TraceParent" text)
          -- 按固定顺序处理键，减少不同消费者同时写入时的锁竞争。
          ORDER BY "Id"
          RETURNING station_id, occurred, seconds, replayed
        ), m AS (
          -- 从 inserted 聚合，重试命中主键的流水不会再次进入分钟计数和总耗时。
          INSERT INTO minutes
            SELECT occurred/60 AS minute,count(*),sum(seconds) FROM inserted GROUP BY 1 ORDER BY 1
          ON CONFLICT(minute) DO UPDATE SET n=minutes.n+excluded.n, duration=minutes.duration+excluded.duration
          RETURNING minute
        ), d AS (
          -- Unix 秒加上东八区偏移，再除以每天的秒数，按北京时间归档跨日补传。
          INSERT INTO station_day
            SELECT (occurred+28800)/86400,station_id,count(*) FROM inserted GROUP BY 1,2 ORDER BY 1,2
          ON CONFLICT(day,station_id) DO UPDATE SET n=station_day.n+excluded.n RETURNING day
        )
        -- 本批输入量减去成功插入量，就是本次拦截的重复投递数。
        INSERT INTO counters
          SELECT @worker,count(*),@size-count(*),count(*) FILTER (WHERE replayed) FROM inserted
        ON CONFLICT(worker) DO UPDATE SET accepted=counters.accepted+excluded.accepted,
            duplicates=counters.duplicates+excluded.duplicates,replayed=counters.replayed+excluded.replayed
        """;

    /// <summary>将一批事件转成 JSON 交给 PostgreSQL 展开。变更 Swap 属性名时，也需同步修改 SQL 的列映射。</summary>
    public static async Task<List<Swap>> Commit(NpgsqlDataSource db, List<Swap> rows, CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using(var calendar=new NpgsqlCommand("SELECT ensure_month(t) FROM unnest($1::bigint[]) AS u(t) ORDER BY t",conn,tx))
        {
            calendar.Parameters.AddWithValue(rows.Select(x=>x.At).Distinct().Order().ToArray());
            await calendar.ExecuteNonQueryAsync(ct);
        }
        var decisions=await Orders.Classify(conn,tx,rows,ct);
        var fresh=rows.Where((_,i)=>decisions[i]=="count").ToList();
        var confirmed=rows.Where((_,i)=>decisions[i] is "count" or "recorded" or "duplicate").ToList();
        await using var cmd = new NpgsqlCommand(Insert,conn,tx);
        cmd.Parameters.AddWithValue("rows", JsonSerializer.Serialize(fresh));
        cmd.Parameters.AddWithValue("size", fresh.Count+decisions.Count(x=>x=="duplicate"));
        cmd.Parameters.AddWithValue("worker", Wire.WorkerId);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return confirmed;
    }

    /// <summary>根据压测批次直接查明细。writeSpanMs 是首末行写入的时间差，不含站端等待回执的时间。</summary>
    public static async Task<object> Batch(NpgsqlDataSource db, Guid run)
    {
        await using var cmd = db.CreateCommand("""
            SELECT count(*),count(distinct station_id),count(distinct id),count(distinct worker),
              coalesce(round(extract(epoch from max(recorded)-min(recorded))*1000,2),0)::float8,
              count(*) filter(where replayed),
              round(extract(epoch FROM max(recorded))*1000 - (SELECT start_ms FROM launches WHERE id=@run),2)::float8,
              count(*) filter(where station_id % 2=0),count(*) filter(where gateway=0)
            FROM swaps WHERE run_id=@run
            """);
        cmd.Parameters.AddWithValue("run", run);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new
        {
            run,
            rows = r.GetInt64(0),
            stations = r.GetInt64(1),
            uniqueIds = r.GetInt64(2),
            workers = r.GetInt64(3),
            writeSpanMs = r.GetDouble(4),
            replayed = r.GetInt64(5),
            lastWriteMs = r.IsDBNull(6) ? (double?)null : r.GetDouble(6),
            partitions = new[] { r.GetInt64(7), r.GetInt64(0) - r.GetInt64(7) },
            gateways = new[] { r.GetInt64(8), r.GetInt64(0) - r.GetInt64(8) }
        };
    }
}

#endregion

#region 05 大屏 Board 与 ScreenHub · 查询、缓存、SignalR 推送

/// <summary>按秒汇总数据库读数和站点状态。无论打开多少个浏览器，每个周期只生成一份大屏快照。</summary>
public sealed partial class Board(NpgsqlDataSource db, IHubContext<ScreenHub> hub) : BackgroundService
{
    // 不同实例独立缓存完整帧，避免一台慢节点覆盖另一台较新的状态。
    static string Key => $"swap:v14:frame:{StationCatalog.Count}:{Wire.BoardId}";
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    readonly Station[] _stations = StationCatalog.Create(Directory.GetCurrentDirectory(), includeHistory:true);
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    ConnectionMultiplexer? _redis;
    long _lastCacheWrite;
    bool CacheReady => _redis?.IsConnected == true && Now - Interlocked.Read(ref _lastCacheWrite) <= 4;
    volatile string? _json;
    long _lastGood;
    public object? Current { get; private set; }
    public bool Healthy => Now - _lastGood < 5;

    /// <summary>HTTP 查询优先用 Redis，缓存不可用时返回本进程最近一次成功快照。首帧前返回 503。</summary>
    public async Task<IResult> Read()
    {
        if (!Healthy) return Results.StatusCode(503);
        if (_redis != null && CacheReady)
        {
            try
            {
                var cached = await _redis.GetDatabase().StringGetAsync(Key);
                if (!cached.IsNull) return Results.Text(cached.ToString(), "application/json");
            }
            catch (Exception e) when (e is RedisException or TimeoutException) { Interlocked.Exchange(ref _lastCacheWrite,0); }
        }
        return _json == null ? Results.StatusCode(503) : Results.Text(_json, "application/json");
    }

    // 网关或站端暂时不可达时，仍然允许展示已入库的业务数据。
    async Task<T?> Status<T>(string host, string path = "status")
    {
        try { return await _http.GetFromJsonAsync<T>($"http://{host}/{path}"); }
        catch (Exception) { return default; }
    }

    // 保留最近推送过的流水，逐笔淘汰，避免整批清空时给相邻帧重复记录推送跨度。
    readonly HashSet<Guid> _previousFrame=[];
    readonly Queue<Guid> _pushedIds=new();
    readonly List<Swap> _newFrame=[];
    /// <summary>并行采集服务状态，读取一致的统计快照，再组装页面所需的时间序列和地区排行。</summary>
    async Task<object> Snapshot()
    {
        _newFrame.Clear();
        var cluster = ReadCluster();
        var now = Now;
        var minute = now / 60;
        await using var conn = await db.OpenConnectionAsync();
        // 让五个查询共享数据库快照，防止一笔新换电出现在总数里却没出现在地区排行中。
        // 两个 HTTP 状态采样可以略早或略晚，不属于这个数据库事务。
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await using var cmd = new NpgsqlCommand("""
          SELECT coalesce(sum(accepted),0)::int8,coalesce(sum(duplicates),0)::int8,coalesce(sum(replayed),0)::int8 FROM counters;
          SELECT station_id,n FROM station_day WHERE day=@day;
          SELECT minute,n,duration FROM minutes WHERE minute>=@first;
          SELECT occurred,count(*) FROM swaps WHERE occurred>@since GROUP BY occurred;
          SELECT id,station_id,occurred,seconds,replayed,traceparent FROM swaps WHERE station_id<=@active ORDER BY recorded DESC LIMIT 20
          """, conn, tx);
        // 北京时间的业务日要和 Ledger.Insert 使用相同偏移量。
        cmd.Parameters.AddWithValue("active", StationCatalog.Count);
        cmd.Parameters.AddWithValue("day", (now + 28800) / 86400);
        cmd.Parameters.AddWithValue("first", minute - 2880);
        cmd.Parameters.AddWithValue("since", now - 120);
        long total, ignored, replays, lastMinute;
        var counts = new long[StationCatalog.Capacity];
        // 当前和上一时段各 24 小时，共 2,880 个完整分钟。空缺桶保留 0，时间轴不会跳动。
        var series = new long[2880];
        var seconds = new long[60];
        var recent = new List<object>();
        // 按秒统计时使用 (now - 120, now]，后 60 个元素即页面上的“近一分钟换电”。
        var live = new long[120];
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            // 五个结果集依次是全局计数、各站今日量、按分钟汇总、按秒汇总、最近流水。
            await r.ReadAsync();
            total = r.GetInt64(0);
            ignored = r.GetInt64(1);
            replays = r.GetInt64(2);
            await r.NextResultAsync();
            while (await r.ReadAsync()) counts[r.GetInt32(0) - 1] = r.GetInt64(1);
            await r.NextResultAsync();
            while (await r.ReadAsync())
            {
                // 排除未结束的当前分钟，避免将半分钟的数据和完整分钟比较。
                int k = (int)(r.GetInt64(0) - minute + 2880);
                if (k is < 0 or >= 2880) continue;
                series[k] = r.GetInt64(1);
                if (k >= 2820) seconds[k - 2820] = r.GetInt64(2);
            }
            await r.NextResultAsync();
            while (await r.ReadAsync())
            {
                long i = r.GetInt64(0) - now + 119;
                if (i >= 0 && i < 120) live[i] = r.GetInt64(1);
            }
            lastMinute = live[60..].Sum();
            await r.NextResultAsync();
            while (await r.ReadAsync())
            {
                var record=new Swap(r.GetGuid(0),r.GetInt32(1),r.GetInt64(2),r.GetInt32(3),r.GetBoolean(4),null,
                    TraceParent:r.IsDBNull(5)?null:r.GetString(5));
                recent.Add(new { sequence=record.Id,stationId=record.StationId,at=record.At,seconds=record.Seconds,replayed=record.Replayed });
                if(!_previousFrame.Contains(record.Id)) _newFrame.Add(record);
            }
        }
        await tx.CommitAsync();

        Interlocked.Exchange(ref Telemetry.LedgerRows,total);
        Interlocked.Exchange(ref Telemetry.Duplicates,ignored);
        // step 以分钟计。小时图用 60 个 1 分钟桶，日图用 96 个 15 分钟桶。
        object Trend(int step, int count)
        {
            var data = series[^(step * count * 2)..].Chunk(step).Select(a => a.Sum()).ToArray();
            return new { current = data[count..], previous = data[..count], end = minute * 60, step = step * 60 };
        }
        var (fleet, pipe, topology) = await cluster;
        // 无响应的模拟器仅将所属站点计为离线。
        var offline = fleet.OfflineIds.ToHashSet();
        object Rank(Func<Station, string> key, int n) => _stations.GroupBy(key)
            .Select(g => new { name = g.Key, count = g.Sum(s => counts[s.Id - 1]), stations = g.Count(s=>StationCatalog.Active(s.Id)), online = g.Count(s => StationCatalog.Active(s.Id) && !offline.Contains(s.Id)) })
            .Where(x => x.stations>0 || x.count>0).OrderByDescending(x => x.count).ThenBy(x => x.name, StringComparer.Ordinal).Take(n).ToArray();
        var hour = series[^60..];
        return new
        {
            now,
            total,
            today = counts.Sum(),
            lastMinute,
            ignored,
            replays,
            recent,
            totalStations = StationCatalog.Count,
            offline = offline.Count,
            busy = fleet?.Busy ?? 0,
            speed = fleet?.Speed ?? 0,
            pending = fleet?.Pending ?? 0,
            regions = Rank(s => s.Province, 31),
            cities = Rank(s => s.City, 10),
            live = new { current = live[60..], previous = live[..60], end = now, step = 1 },
            hour = Trend(1, 60),
            day = Trend(15, 96),
            durations = seconds.Select((v, i) => v / Math.Max(1, hour[i])).ToArray(),
            meanSeconds = hour.Sum() > 0 ? seconds.Sum() / (double)hour.Sum() : recent.Count > 0 ? await InitialMean() : 0,
            fleet,
            pipe,
            cache = CacheReady,
            topology,
            board = Wire.BoardId,
            version = "14.0"
        };
    }

    // 刚启动且没有完整分钟样本时，用近 60 秒内已入库的流水计算暂时均值。
    async Task<double> InitialMean()
    {
        await using var cmd = db.CreateCommand("SELECT COALESCE(avg(seconds),0)::float8 FROM swaps WHERE occurred > @from");
        cmd.Parameters.AddWithValue("from", Now - 60);
        return (double)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>每秒生成并广播一份完整快照。Redis 是短期读缓存，计数以 PostgreSQL 中的记录为准。</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var redisOptions = new ConfigurationOptions
        {
            Password = Wire.Secret("CACHE_PASSWORD"), AbortOnConnectFail=false, ConnectTimeout=2000,
            AsyncTimeout=1000, ConnectRetry=1, ConfigCheckSeconds=5
        };
        for (int i=1;i<=6;i++) redisOptions.EndPoints.Add($"rc{i}",Wire.CachePort(i));
        _redis = await ConnectionMultiplexer.ConnectAsync(redisOptions);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                var snapshot = await Snapshot();
                _json = JsonSerializer.Serialize(snapshot, JsonSerializerOptions.Web);
                Current = snapshot;
                _lastGood = Now;
                if (_redis.IsConnected)
                {
                    try
                    {
                        if (await _redis.GetDatabase().StringSetAsync(Key, _json, TimeSpan.FromSeconds(3)))
                            Interlocked.Exchange(ref _lastCacheWrite,Now);
                    }
                    catch (Exception e) when (e is RedisException or TimeoutException) { Interlocked.Exchange(ref _lastCacheWrite,0); }
                }
                // 仅对本次实际推送的最近流水记录 SignalR 发送，未进入最近 20 笔的压测事件不会伪造展示跨度。
                var updates=_newFrame.Select(r=>new Telemetry.Step(r,"board.signalr",ActivityKind.Producer)).ToArray();
                try
                {
                    await hub.Clients.All.SendAsync("frame",snapshot,ct);
                    foreach(var update in updates)update.Ok();
                    foreach(var r in _newFrame)
                    {
                        if(_previousFrame.Add(r.Id)) _pushedIds.Enqueue(r.Id);
                        if(_pushedIds.Count>256) _previousFrame.Remove(_pushedIds.Dequeue());
                    }
                }
                finally {foreach(var update in updates)update.Dispose();}
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Telemetry.Fault("board.snapshot",ex);
                Console.Error.WriteLine("统计延迟 " + ex.Message);
                // 快照失败时通知前端标记数据中断，保留上次读数，避免误显示为零。
                await hub.Clients.All.SendAsync("stale", ct);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

/// <summary>浏览器初次连接或断线重连时立刻发送当前快照，后续由 Board 定时推送。</summary>
public sealed class ScreenHub(Board board) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (board.Current != null) await Clients.Caller.SendAsync("frame", board.Current);
        await base.OnConnectedAsync();
    }
}

#endregion
