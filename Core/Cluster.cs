using Npgsql;
using SwapPulse;

// V14 控制面。大屏进程负责协调本地模拟器，普通换电消息仍经 MQTT、RabbitMQ 和 Worker 入库。
public sealed partial class Board
{
    static readonly string[] Fleets = Enumerable.Range(0, Wire.FleetCount).Select(i => $"fleet{i}:8080").ToArray();
    static readonly string[] Gateways = Enumerable.Range(0, Wire.Gateways).Select(i => $"server{i+1}:8100").ToArray();
    RunInfo? _complete;

    // 站端遥测不走数据库和 Redis。切主时仍能看到新流水、MQTT 发送及尚未收到业务回执的数量。
    public async Task<object> Edge()
    {
        var nodes=(await Task.WhenAll(Fleets.Select(h=>Status<NodeReport>(h)))).OfType<NodeReport>().ToArray();
        return new { board=Wire.BoardId, sampled=Now, groups=nodes.Length,
            generated=nodes.Sum(x=>x.Generated), sent=nodes.Sum(x=>x.Sent), confirmed=nodes.Sum(x=>x.Returns),
            connected=nodes.Sum(x=>x.Connected), pending=nodes.Sum(x=>x.Pending), nodes,
            routes=Enumerable.Range(0,3).Select(i=>nodes.Sum(x=>x.Routes[i])).ToArray(),
            standby=Enumerable.Range(0,3).Select(i=>nodes.Sum(x=>x.Standby[i])).ToArray(),
            away=nodes.Sum(x=>x.Away), backupSent=nodes.Sum(x=>x.BackupSent),
            backupConfirmed=nodes.Sum(x=>x.BackupConfirmed) };
    }

    async Task<uint> ActiveWorkers(int partition)
    {
        var reports=await Task.WhenAll(Wire.WorkerUrls(partition).Select(addr=>Status<WorkerNode>(addr)));
        return (uint)reports.OfType<WorkerNode>().Where(w=>w.Partition==partition && w.Consuming)
            .Select(w=>w.Id).Distinct().Count();
    }

    /// <summary>并发采集各进程。两台网关看到的是同两条队列，始终只采用一份读数，失联站组按其全局编号范围降级。</summary>
    async Task<(FleetInfo, PipeInfo, Topology)> ReadCluster()
    {
        var nodeTask = Task.WhenAll(Fleets.Select(h => Status<NodeReport>(h)));
        var gateTask = Task.WhenAll(Gateways.Select(h => Status<GatewayNode>(h)));
        var active = await Task.WhenAll(Enumerable.Range(0, Wire.Partitions).Select(ActiveWorkers));
        var all = await nodeTask;
        var pipes = await gateTask;
        var nodes = all.OfType<NodeReport>().ToArray();
        var latest = nodes.OrderByDescending(n => n.Started).FirstOrDefault();
        var summaries = all.Select((n,i) => new FleetNode(i, Wire.FirstStation(i), Wire.LastStation(i),
            n != null, n?.Connected ?? 0, n?.Pending ?? 0, n?.Run == latest?.Run ? n?.Confirmed ?? 0 : 0,
            n?.Reserved ?? false)).ToArray();
        var gateways = pipes.Select((p,i) => p == null ? new GatewayNode(i,false,0,0,0,0,[],0) :
            p with { Partitions = p.Partitions.Select(q => q with { Workers = active[q.Index] }).ToArray() }).ToArray();
        var live = gateways.Where(g => g.Ready).ToArray();
        // 只取一台就绪网关的同一组快照。网关掉线时，另一台仍能监测两个分区。
        var parts = live.FirstOrDefault()?.Partitions ?? [];
        var offline = all.SelectMany((n,i) => n?.OfflineIds ??
            Wire.Stations(i).ToArray()).ToArray();
        RunInfo? run = null;
        // 只合并同一发令批次，百分位使用所有站点的首次回执样本。已完成的批次无需每秒重传 3 万个时间戳。
        var completed = _complete;
        if (latest?.Run is Guid id && nodes.Length == Fleets.Length && nodes.All(n => n.Run == id))
        {
            if (completed?.Run == id) run = completed;
            else
            {
                var sets = (await Task.WhenAll(Fleets.Select(h => Status<TraceSet>(h,"trace")))).OfType<TraceSet>().ToArray();
                if (sets.Length == Fleets.Length && sets.All(t => t.Run == id && t.Started == latest.Started))
                {
                    run = Burst.Merge(sets, nodes);
                    if (run.Confirmed == StationCatalog.Count && run.Published + run.Failed == StationCatalog.Count)
                    {
                        await History.Save(db, run);
                        _complete = run;
                    }
                }
            }
        }
        var fleet = new FleetInfo(StationCatalog.Count - offline.Length, offline, nodes.Sum(n => n.Busy),
            nodes.FirstOrDefault()?.Speed ?? 0, nodes.Sum(n => n.Pending), nodes.Sum(n => n.Sent),
            nodes.Sum(n => n.Returns), nodes.Sum(n => n.Failed), nodes.Sum(n => n.Active), run);
        var pipe = new PipeInfo(live.Length>0 && parts.Length==Wire.Partitions, gateways.Sum(p => p.Received), gateways.Sum(p => p.Published),
            pipes.Sum(p => p?.Invalid ?? 0), (uint)parts.Sum(p => (long)p.Queued), (uint)parts.Sum(p => (long)p.Workers));
        // 冷却期由站端报告，切换大屏实例也不会重置。
        long nextAllowed = nodes.Select(n=>n.NextStorm).DefaultIfEmpty().Max();
        bool ready = offline.Length == 0 && pipe.Ready && parts.All(p => p.Workers > 0) && !gateways.Any(g => g.PausedSeconds>0 && g.Lanes>0)
            && nodes.All(n => !n.Reserved && n.Pending <= 5000) && Now >= nextAllowed;
        return (fleet, pipe, new Topology(summaries, gateways, parts, Wire.Lanes, Wire.Partitions * Wire.Replicas, ready, (int)Math.Max(0, nextAllowed - Now),live.Length));
    }

    // POST 仅发给 Docker 内网的固定服务地址。All 必须等待全部响应，失败时禁止把局部成功显示为全站成功。
    async Task<bool> Dispatch(IEnumerable<string> hosts, string action, Operation op)
    {
        var results = await Task.WhenAll(hosts.Select(async host =>
        {
            try
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,$"http://{host}/{action}") { Content=JsonContent.Create(op) };
                request.Headers.Add("X-Swap-Service",Wire.Secret("INTERNAL_KEY"));
                using var r=await _http.SendAsync(request);
                return r.IsSuccessStatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
        }));
        return results.All(v => v);
    }

    public async Task<IResult> Control(Operation op)
    {
        // 跨进程互斥。事务连接失效就释放锁，最终发令 UPDATE 必须经过持锁的同一连接。
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var gate = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(6000002)",conn,tx);
        if (await gate.ExecuteScalarAsync() is not true) return Results.Conflict("另一个协调器正在处理指令");
        var result = await DispatchLocked();
        await tx.CommitAsync();
        return result;

        async Task<IResult> DispatchLocked()
        {
            if (op.Action is "pauseGate" or "resumeGate")
            {
                var (_,_,topology) = await ReadCluster();
                if (op.Action == "pauseGate" && (topology.ReadyGateways != 2 || topology.Fleets.Any(n=>n.Reserved)))
                    return Results.Conflict("请等待两个网关就绪且批次结束");
                if (!await Dispatch([Gateways[1]], "drill", op)) return Results.Conflict("网关 B 暂时不可达");
                return Results.Ok(new { ok=true });
            }
            if (op.Action == "burst") return await Schedule(op,conn,tx);
            if (op.Action is not ("speed" or "outage" or "outage1000" or "duplicate"))
                return Results.BadRequest("不支持的操作");
            // 重复一笔、单站或千站断网只发给第一组，调速则同时通知四组。
            var targets = op.Action == "speed" ? Fleets : Fleets[..1];
            if (!await Dispatch(targets, "control", op)) return Results.Conflict("模拟器未就绪或仍处于冷却期");
            return Results.Ok(new { ok = true });
        }
    }

    /// <summary>先登记准备期限。四台模拟器全部确认本地持久化后再提交唯一发令时刻，失败或超时则整轮取消。</summary>
    async Task<IResult> Schedule(Operation op, NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        // 同一请求换入口重试只读取上一次的决定，避免收到请求但响应丢失时重复发令。
        Guid run = op.RequestId ?? Guid.NewGuid();
        if (run == Guid.Empty) return Results.BadRequest("批次编号为空");
        await using var lookup = new NpgsqlCommand("SELECT coalesce(start_ms,0) FROM launches WHERE id=@id",conn,tx);
        lookup.Parameters.AddWithValue("id",run);
        if (await lookup.ExecuteScalarAsync() is long prior)
            return prior > 0 ? Results.Ok(new { ok=true,run,startMs=prior }) : Results.Conflict("这批记录尚未放行或已取消");
        var (_, _, topology) = await ReadCluster();
        if (!topology.CanStart) return Results.Conflict("请等待所有站点在线、两个分区就绪和上一轮结束");
        // 先在独立短事务登记。当前协调器即使在预备中途消失，其他实例仍能让超时预备批次取消。
        await using (var cmd = db.CreateCommand("INSERT INTO launches(id,expected,expires) VALUES(@run,@expected,clock_timestamp()+interval '15 seconds')"))
        {
            cmd.Parameters.AddWithValue("run",run);
            cmd.Parameters.AddWithValue("expected",StationCatalog.Count);
            await cmd.ExecuteNonQueryAsync();
        }
        var ok = await Dispatch(Fleets, $"prepare/{run}", op);
        // 同时发布 UTC 和单调时钟目标，事务提交后各组读取同一对数值。
        var mono = Burst.NowUs + 1_500_000;
        var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1500;
        await using var decide = new NpgsqlCommand("""
            UPDATE launches SET start_ms =
              CASE WHEN @ok AND expires > clock_timestamp()
                THEN @utc ELSE 0 END, start_mono_us=@mono
            WHERE id=@run AND start_ms IS NULL RETURNING start_ms
            """,conn,tx);
        decide.Parameters.AddWithValue("ok",ok);
        decide.Parameters.AddWithValue("utc",utc);
        decide.Parameters.AddWithValue("mono",mono);
        decide.Parameters.AddWithValue("run",run);
        if (await decide.ExecuteScalarAsync() is not long due || due == 0)
            return Results.Conflict("未能完成四组预备，本批未发令");
        return Results.Ok(new { ok, run, startMs = due });
    }

    // 过期决定在数据库中落为 0，与发令 UPDATE 互斥。客户端重复读取总能得到同一最终决定。
    public async Task<IResult> Decision(Guid run)
    {
        await using var cmd = db.CreateCommand("""
            WITH expired AS (
                UPDATE launches SET start_ms=0 WHERE id=@run AND start_ms IS NULL AND expires<=clock_timestamp()
                RETURNING start_ms
            )
            SELECT coalesce((SELECT start_ms FROM expired), start_ms),coalesce(start_mono_us,0) FROM launches WHERE id=@run
            """);
        cmd.Parameters.AddWithValue("run",run);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return Results.NotFound();
        return Results.Ok(new Release(run, reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1)));
    }
}
