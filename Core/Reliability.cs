using System.Text.Json;
using System.Threading.RateLimiting;
using Npgsql;
using RabbitMQ.Client;

// V10 · 单分区消费者一次只有一批写库。连续失败后停止取新批，冷却结束才用原消息试写。
public sealed class CommitBreaker
{
    long next;
    int failures;
    public bool Open=>Environment.TickCount64<Volatile.Read(ref next);
    public async Task Wait(CancellationToken ct)
    {
        var ms=Volatile.Read(ref next)-Environment.TickCount64;
        if(ms>0) await Task.Delay(TimeSpan.FromMilliseconds(ms),ct);
    }
    public void Success(){failures=0;Volatile.Write(ref next,0);}
    public void Failure()
    {
        if(++failures<3)return;
        Volatile.Write(ref next,Environment.TickCount64+Math.Min(15000,2000*(failures-2)));
    }
}

public sealed class Reliability(NpgsqlDataSource db) : BackgroundService
{
    public const string Schema="""
    CREATE TABLE IF NOT EXISTS quarantine(
        id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, partition smallint NOT NULL,
        payload bytea NOT NULL, reason text NOT NULL, arrived timestamptz DEFAULT now() NOT NULL,
        replayed timestamptz, replay_id uuid, replay_by text, payload_hash bytea GENERATED ALWAYS AS (sha256(payload)) STORED, UNIQUE(partition,payload_hash)
    );
    """;
    public const string Tables="""
    CREATE TABLE IF NOT EXISTS reconciliation(
        checked timestamptz PRIMARY KEY DEFAULT now(), ledger bigint NOT NULL, counted bigint NOT NULL,
        station bigint NOT NULL, minutes bigint NOT NULL, mismatch boolean NOT NULL
    );
    """;
    public static long Unresolved, Mismatch, LastCheck, Limited;
    public static readonly CommitBreaker Breaker=new();
    static readonly TokenBucketRateLimiter PublishBudget=new(new TokenBucketRateLimiterOptions{
        TokenLimit=8000,TokensPerPeriod=2000,ReplenishmentPeriod=TimeSpan.FromMilliseconds(250),
        AutoReplenishment=true,QueueProcessingOrder=QueueProcessingOrder.OldestFirst,QueueLimit=0});
    public static bool Permit()
    {
        using var lease=PublishBudget.AttemptAcquire();
        if(!lease.IsAcquired)Interlocked.Increment(ref Limited);
        return lease.IsAcquired;
    }
    public static bool Valid(Swap? row,int part)=>row!=null && Orders.Valid(row) && row.Id!=Guid.Empty &&
        row.StationId%2==part && row.At>0 && row.At<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+60 &&
        row.Seconds is >=1 and <=3600 && row.Gateway is 0 or 1 && row.ViaSite is >=0 and <=3;
    public static Swap? Decode(ReadOnlyMemory<byte> body,int part)
    {
        try
        {
            if(body.Length>4096)return null;
            var row=JsonSerializer.Deserialize<Swap>(body.Span);
            return Valid(row,part)?row:null;
        }catch(JsonException){return null;}
    }
    public static string Dead(int part)=>"swap.quarantine.v14."+part;
    public static async Task DeclareDead(IChannel channel,int part,CancellationToken ct)=>
        await channel.QueueDeclareAsync(Dead(part),true,false,false,new Dictionary<string,object?>{
            ["x-queue-type"]="quorum", ["x-quorum-initial-group-size"]=3, ["x-delivery-limit"]=-1
        }, cancellationToken:ct);

    // 以同一个 MVCC 快照对照明细、全局累计及两个维度的汇总。每分钟只允许一个协调器写结果。
    public static async Task Reconcile(NpgsqlDataSource db,CancellationToken ct,bool force=false)
    {
        // 并发入账会更新同一日期的标记。序列化冲突必须重开完整快照再对账。
        for(int attempt=0;;attempt++)
        {
            try{await CheckSnapshot(db,ct,force);return;}
            catch(PostgresException ex) when(attempt<4 && ex.SqlState is "40001" or "40P01")
            {await Task.Delay(40*(attempt+1),ct);}
        }
    }
    static async Task CheckSnapshot(NpgsqlDataSource db,CancellationToken ct,bool force)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        await using var cmd=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(110001)",conn,tx);
        if(await cmd.ExecuteScalarAsync(ct) is not true)return;
        cmd.CommandText="SELECT EXISTS(SELECT FROM reconciliation WHERE checked>now()-interval '60 seconds')";
        if(!force && await cmd.ExecuteScalarAsync(ct) is true)return;
        cmd.CommandText=Partitions.Check;
        if(await cmd.ExecuteNonQueryAsync(ct)>0)
        {
            cmd.Parameters.Clear();
            cmd.CommandText="DELETE FROM reconciliation WHERE checked<now()-interval '7 days'; DELETE FROM web_sessions WHERE expires<=now()";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.WhenAll(Poll(ct),Wire.Reconnect(Drain,ct));
    }
    async Task Poll(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                await Reconcile(db,ct);
                await using var cmd=db.CreateCommand("SELECT extract(epoch FROM checked)::bigint,mismatch,(SELECT count(*) FROM quarantine WHERE replayed IS NULL) FROM reconciliation ORDER BY checked DESC LIMIT 1");
                await using var r=await cmd.ExecuteReaderAsync(ct);
                if(await r.ReadAsync(ct))
                { Interlocked.Exchange(ref LastCheck,r.GetInt64(0));Interlocked.Exchange(ref Mismatch,r.GetBoolean(1)?1:0);Interlocked.Exchange(ref Unresolved,r.GetInt64(2)); }
            }
            catch(Exception ex)when(!ct.IsCancellationRequested){Telemetry.Fault("reconciliation",ex);}
            await Task.Delay(10000,ct);
        }
    }

    // 先将死信持久化，再确认 RabbitMQ。重投时按分区和原始内容去重。
    async Task Drain(CancellationToken ct)
    {
        await using var connection=await Wire.Rabbit(ct);
        await using var channel=await connection.CreateChannelAsync(cancellationToken:ct);
        for(int i=0;i<2;i++)await DeclareDead(channel,i,ct);
        while(!ct.IsCancellationRequested && channel.IsOpen)
        {
            for(int i=0;i<2;i++)
            for(int n=0;n<64;n++)
            {
                var msg=await channel.BasicGetAsync(Dead(i),false,ct);
                if(msg==null)break;
                await using var cmd=db.CreateCommand("INSERT INTO quarantine(partition,payload,reason) VALUES($1,$2,$3) ON CONFLICT DO NOTHING");
                cmd.Parameters.AddWithValue((short)i);
                cmd.Parameters.AddWithValue(msg.Body.ToArray());
                cmd.Parameters.AddWithValue(Decode(msg.Body,i)==null?"报文无法解析或字段不合法":"超过投递上限");
                await cmd.ExecuteNonQueryAsync(ct);
                await channel.BasicAckAsync(msg.DeliveryTag,false,ct);
            }
            await Task.Delay(2500,ct);
        }
    }
    // 只由一次性命令触发，测试标记不经正常站端和控制 API。
    public static async Task Exercise(string id)
    {
        var breaker=new CommitBreaker();
        for(int i=0;i<3;i++)breaker.Failure();
        if(!breaker.Open)throw new Exception("breaker");
        await breaker.Wait(default);breaker.Success();
        if(breaker.Open || Enumerable.Range(0,9000).All(_=>Permit()))throw new Exception("limits");
        await using var rabbit=await Wire.Rabbit(default);
        await using var channel=await rabbit.CreateChannelAsync(new CreateChannelOptions(true,true));
        await channel.BasicPublishAsync("",Wire.QueueFor(0),true,new BasicProperties{Persistent=true},
            System.Text.Encoding.UTF8.GetBytes("invalid-"+Guid.Parse(id)),default);
        Console.WriteLine("PASS breaker, throttle and invalid message injection");
    }
    public sealed record Repair(Swap? Replacement);
    public static void Map(WebApplication app,NpgsqlDataSource db)
    {
        app.MapGet("/api/ops/status",async ()=>{
            await using var cmd=db.CreateCommand("SELECT checked,ledger,counted,station,minutes,mismatch,(SELECT count(*) FROM quarantine WHERE replayed IS NULL) FROM reconciliation ORDER BY checked DESC LIMIT 1");
            await using var r=await cmd.ExecuteReaderAsync();
            if(!await r.ReadAsync())return Results.NoContent();
            return Results.Ok(new{at=r.GetDateTime(0),ledger=r.GetInt64(1),counted=r.GetInt64(2),station=r.GetInt64(3),minutes=r.GetInt64(4),mismatch=r.GetBoolean(5),dead=r.GetInt64(6)});
        });
        app.MapPost("/api/ops/check",async (CancellationToken ct)=>{await Reconcile(db,ct,true);return Results.Ok();});
        app.MapGet("/api/ops/dead",async ()=>{
            await using var cmd=db.CreateCommand("SELECT id,partition,arrived,reason,substring(payload FROM 1 FOR 4096),replayed,replay_id FROM quarantine ORDER BY replayed IS NOT NULL,id DESC LIMIT 50");
            await using var r=await cmd.ExecuteReaderAsync();var list=new List<object>();
            while(await r.ReadAsync())list.Add(new{id=r.GetInt64(0),part=r.GetInt16(1),at=r.GetDateTime(2),reason=r.GetString(3),payload=System.Text.Encoding.UTF8.GetString((byte[])r[4]),replayed=!r.IsDBNull(5),swap=r.IsDBNull(6)?null:r[6]});
            return list;
        });
        app.MapPost("/api/ops/dead/{id:long}/replay",async (long id,Repair change,HttpContext c,CancellationToken ct)=>{
            await using var conn=await db.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            await using var cmd=new NpgsqlCommand("SELECT partition,payload FROM quarantine WHERE id=$1 AND replayed IS NULL FOR UPDATE",conn,tx);
            cmd.Parameters.AddWithValue(id);
            int part;Swap? original;
            await using(var r=await cmd.ExecuteReaderAsync(ct))
            {
                if(!await r.ReadAsync(ct))return Results.Conflict();
                part=r.GetInt16(0);original=Decode((byte[])r[1],part);
            }
            var row=change.Replacement??original;
            if(row==null || !Valid(row,part) || Access.Disabled(row.StationId) ||
                (original!=null && (original.Id!=row.Id || row.StationId!=original.StationId)) ||
                (change.Replacement!=null && row.Run!=null))return Results.BadRequest();
            await using var rabbit=await Wire.Rabbit(ct);
            await using var channel=await rabbit.CreateChannelAsync(new CreateChannelOptions(true,true),ct);
            var value=JsonSerializer.SerializeToUtf8Bytes(row with{Replayed=true});
            await channel.BasicPublishAsync("",Wire.QueueFor(part),true,new BasicProperties{Persistent=true},value,ct);
            cmd.CommandText="UPDATE quarantine SET replayed=now(),replay_id=$2,replay_by=$3 WHERE id=$1";
            cmd.Parameters.AddWithValue(row.Id);cmd.Parameters.AddWithValue((string)c.Items["who"]!);
            await cmd.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
            return Results.Ok(new{id,swapId=row.Id});
        });
    }
}
