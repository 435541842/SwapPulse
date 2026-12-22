using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// V12 · 设备上报 ID 表示一次报文，站号 + 订单号才表示一笔业务。
// 设备重启后即使生成了新报文 ID，已完成的订单也不会再累计。
public static class Orders
{
    public static bool Code(string? s)=>s is {Length:>0 and <=80} &&
        s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    public static bool Valid(Swap s)=>SwapPulse.StationCatalog.Active(s.StationId) && Code(s.OrderId) && Code(s.BatteryId) &&
        s.Outcome is "started" or "interrupted" or "cancelled" or "failed" or "completed" &&
        (s.Run is null || s.Outcome=="completed");

    public const string Schema="""
    ALTER TABLE stations_enrolled ADD COLUMN IF NOT EXISTS state text NOT NULL DEFAULT 'active'
      CHECK(state IN ('pending','active','disabled','retired'));
    ALTER TABLE stations_enrolled ADD COLUMN IF NOT EXISTS serial text;
    ALTER TABLE stations_enrolled ADD COLUMN IF NOT EXISTS changed timestamptz NOT NULL DEFAULT now();
    UPDATE stations_enrolled SET serial='SIM-'||lpad(station::text,5,'0') WHERE serial IS NULL;
    CREATE UNIQUE INDEX IF NOT EXISTS device_serial ON stations_enrolled(serial);
    CREATE TABLE IF NOT EXISTS equipment_history(
      id bigserial PRIMARY KEY, station int NOT NULL, serial text NOT NULL, state text NOT NULL,
      actor text NOT NULL, happened timestamptz NOT NULL DEFAULT now());
    CREATE TABLE IF NOT EXISTS swap_orders(
      station int NOT NULL, code text NOT NULL, battery text NOT NULL, status text NOT NULL,
      event_id uuid NOT NULL UNIQUE, happened bigint NOT NULL, duration int NOT NULL,
      batch uuid, updated timestamptz NOT NULL DEFAULT clock_timestamp(),
      PRIMARY KEY(station,code), UNIQUE(station,batch));
    CREATE INDEX IF NOT EXISTS orders_updated ON swap_orders(updated DESC);
    CREATE TABLE IF NOT EXISTS order_events(
      id uuid PRIMARY KEY, station int NOT NULL, code text NOT NULL, battery text NOT NULL, status text NOT NULL,
      happened bigint NOT NULL, duration int NOT NULL, batch uuid, decision text NOT NULL, arrived timestamptz NOT NULL DEFAULT now());
    CREATE INDEX IF NOT EXISTS events_order ON order_events(station,code);
    CREATE TABLE IF NOT EXISTS order_conflicts(
      event_id uuid NOT NULL, station int NOT NULL, code text NOT NULL, reason text NOT NULL,
      reported jsonb NOT NULL, received timestamptz DEFAULT now(), PRIMARY KEY(event_id,station,code,reason));

    -- 遇到同号异文、终态反转、批次内站号冲突时保留证据，不发送成功回执。
    -- 以固定键顺序加锁。不同消费者在同一事务内竞争唯一键，先到的终态生效。
    CREATE OR REPLACE FUNCTION classify_orders(incoming jsonb)
    RETURNS TABLE(idx int, result text) LANGUAGE plpgsql AS $$
    DECLARE r record; o swap_orders%ROWTYPE; prev order_events%ROWTYPE;
    BEGIN
      FOR r IN SELECT item,ord::int i,(item->>'Id')::uuid eid,(item->>'StationId')::int sid,
        item->>'OrderId' code,item->>'BatteryId' bat,item->>'Outcome' outcome,
        (item->>'At')::bigint ts,(item->>'Seconds')::int dur,(item->>'Run')::uuid batch
        FROM jsonb_array_elements(incoming) WITH ORDINALITY a(item,ord)
        ORDER BY sid,code,ord
      LOOP
        idx:=r.i; result:='recorded';
        PERFORM 1 FROM stations_enrolled WHERE station=r.sid AND state='active' FOR SHARE;
        IF NOT FOUND THEN result:='inactive';
        ELSE
          INSERT INTO order_events(id,station,code,battery,status,happened,duration,batch,decision)
          VALUES(r.eid,r.sid,r.code,r.bat,r.outcome,r.ts,r.dur,r.batch,'pending') ON CONFLICT DO NOTHING;
          IF NOT FOUND THEN
            SELECT * INTO prev FROM order_events WHERE id=r.eid;
            IF (prev.station,prev.code,prev.battery,prev.status,prev.happened,prev.duration,prev.batch)
              IS DISTINCT FROM (r.sid,r.code,r.bat,r.outcome,r.ts,r.dur,r.batch) THEN result:='id_conflict';
            ELSIF prev.decision IN ('count','recorded','duplicate') THEN result:='duplicate';
            ELSE result:=prev.decision; END IF;
          ELSE
            INSERT INTO swap_orders(station,code,battery,status,event_id,happened,duration,batch)
            VALUES(r.sid,r.code,r.bat,r.outcome,r.eid,r.ts,r.dur,r.batch) ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN
              SELECT * INTO o FROM swap_orders WHERE station=r.sid AND code=r.code FOR UPDATE;
              IF NOT FOUND OR o.battery<>r.bat OR o.batch IS DISTINCT FROM r.batch THEN result:='business_conflict';
              ELSIF o.status=r.outcome THEN
                result:=CASE WHEN o.duration=r.dur AND o.happened=r.ts THEN 'duplicate' ELSE 'business_conflict' END;
              ELSIF o.status IN ('completed','failed','cancelled') OR r.ts<o.happened THEN result:='state_conflict';
              ELSE
                UPDATE swap_orders SET status=r.outcome,event_id=r.eid,happened=r.ts,duration=r.dur,updated=clock_timestamp()
                WHERE station=r.sid AND code=r.code;
              END IF;
            END IF;
            IF result='recorded' AND r.outcome='completed' THEN result:='count'; END IF;
            UPDATE order_events SET decision=result WHERE id=r.eid;
          END IF;
        END IF;
        IF result NOT IN ('count','recorded','duplicate') THEN
          INSERT INTO order_conflicts(event_id,station,code,reason,reported)
          VALUES(r.eid,r.sid,r.code,result,r.item) ON CONFLICT DO NOTHING;
        END IF;
        RETURN NEXT;
      END LOOP;
    END $$;
    """;
    public static async Task<string[]> Classify(NpgsqlConnection conn,NpgsqlTransaction tx,List<Swap> items,CancellationToken ct)
    {
        if(items.Any(s=>!Valid(s)))throw new InvalidDataException("订单字段不合法");
        await using var cmd=new NpgsqlCommand("SELECT idx,result FROM classify_orders(@items::jsonb)",conn,tx);
        cmd.Parameters.AddWithValue("items",JsonSerializer.Serialize(items));
        await using var rows=await cmd.ExecuteReaderAsync(ct);
        var results=new string[items.Count];
        while(await rows.ReadAsync(ct))results[rows.GetInt32(0)-1]=rows.GetString(1);
        if(results.Any(string.IsNullOrEmpty))throw new InvalidDataException("订单判定不完整");
        return results;
    }

    public sealed record Registration(string? Serial);
    public static void Map(WebApplication app,NpgsqlDataSource db)
    {
        app.MapGet("/api/ops/orders",async (int? station,string? order)=>{
            await using var cmd=db.CreateCommand("""
              SELECT station,code,battery,status,event_id,happened,duration FROM swap_orders
              WHERE (@station=0 OR station=@station) AND (@code='' OR code=@code) ORDER BY updated DESC LIMIT 60
              """);
            cmd.Parameters.AddWithValue("station",station??0);cmd.Parameters.AddWithValue("code",order??"");
            await using var r=await cmd.ExecuteReaderAsync();var items=new List<object>();
            while(await r.ReadAsync())items.Add(new{station=r[0],order=r[1],battery=r[2],status=r[3],eventId=r[4],at=r[5],seconds=r[6]});
            return items;
        });
        app.MapGet("/api/ops/conflicts",async ()=>{
            await using var cmd=db.CreateCommand("SELECT event_id,station,code,reason,received FROM order_conflicts ORDER BY received DESC LIMIT 50");
            await using var r=await cmd.ExecuteReaderAsync();var items=new List<object>();
            while(await r.ReadAsync())items.Add(new{eventId=r[0],station=r[1],order=r[2],reason=r[3],at=r[4]});
            return items;
        });
        app.MapGet("/api/ops/devices/{id:int}",async (int id)=>{
            if(!SwapPulse.StationCatalog.Active(id))return Results.NotFound();
            await using var cmd=db.CreateCommand("SELECT state,serial,changed FROM stations_enrolled WHERE station=$1");
            cmd.Parameters.AddWithValue(id);
            await using var r=await cmd.ExecuteReaderAsync();
            return await r.ReadAsync()?Results.Ok(new{id,state=r[0],serial=r[1],changed=r[2],enabled=r.GetString(0)=="active"&&!Access.Disabled(id)}):Results.NotFound();
        });
        app.MapPost("/api/ops/devices/{id:int}/{mode}",async (int id,string mode,Registration input,HttpContext ctx)=>{
            if(!SwapPulse.StationCatalog.Active(id))return Results.BadRequest();
            await using var conn=await db.OpenConnectionAsync();
            await using var tx=await conn.BeginTransactionAsync();
            await using var cmd=new NpgsqlCommand("SELECT state,serial FROM stations_enrolled WHERE station=$1 FOR UPDATE",conn,tx);
            cmd.Parameters.AddWithValue(id);
            string prior,serial;
            await using(var r=await cmd.ExecuteReaderAsync()){
                if(!await r.ReadAsync())return Results.NotFound();
                prior=r.GetString(0);serial=r.GetString(1);
            }
            var state=(prior,mode) switch{
                ("active","disable")=>"disabled",("disabled","enable")=>"active",
                ("disabled","retire")=>"retired",("retired","register")=>"pending",
                ("pending","activate")=>"active",_=>null};
            if(state==null)return Results.Conflict();
            if(mode=="register"){
                if(!Code(input.Serial)||serial==input.Serial)return Results.BadRequest();
                serial=input.Serial!;
            }
            // 数据库是最终准入依据。禁用优先关闭本地开关；启用只在提交后放开。
            string file="/registry/"+id+".off";
            if(state!="active")await File.WriteAllTextAsync(file,state);
            cmd.CommandText="""
              WITH changed AS (UPDATE stations_enrolled SET state=$2,serial=$3,changed=now() WHERE station=$1 RETURNING station)
              INSERT INTO equipment_history(station,serial,state,actor) SELECT station,$3,$2,$4 FROM changed
              """;
            cmd.Parameters.AddWithValue(state);cmd.Parameters.AddWithValue(serial);cmd.Parameters.AddWithValue((string)ctx.Items["who"]!);
            try{await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
            catch(PostgresException ex)when(ex.SqlState=="23505"){return Results.Conflict();}
            if(state=="active")File.Delete(file);
            return Results.Ok(new{id,enabled=state=="active",state,serial});
        });
    }
}
