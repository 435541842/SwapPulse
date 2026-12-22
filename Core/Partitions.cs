using Npgsql;
using System.Text.Json;

// V13 · 以北京时间月份为界。旧表保留为只读迁移基线，业务查询始终访问分区父表。
// 冷分区仍附着在父表上，允许跨月迟到记录和历史查询，另支持导出至独立目录。
public static class Partitions
{
    public const string Before="""
    CREATE SCHEMA IF NOT EXISTS cold;
    DO $$ BEGIN
      IF EXISTS(SELECT 1 FROM pg_class WHERE oid=to_regclass('public.swaps') AND relkind='r') THEN
        LOCK TABLE public.swaps IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE public.swaps RENAME TO swaps_v12_source;
      END IF;
    END $$;
    """;

    public const string Schema="""
    CREATE TABLE IF NOT EXISTS ledger_months(
      month_key int PRIMARY KEY, lower_bound bigint NOT NULL, upper_bound bigint NOT NULL,
      is_cold boolean NOT NULL DEFAULT false, archived timestamptz
    );
    CREATE OR REPLACE FUNCTION ensure_month(t bigint) RETURNS void LANGUAGE plpgsql AS $$
    DECLARE
      local_start timestamp:=date_trunc('month',to_timestamp(t) AT TIME ZONE 'Asia/Shanghai');
      k int:=to_char(local_start,'YYYYMM')::int;
      lo bigint:=extract(epoch FROM local_start AT TIME ZONE 'Asia/Shanghai')::bigint;
      hi bigint:=extract(epoch FROM (local_start+interval '1 month') AT TIME ZONE 'Asia/Shanghai')::bigint;
    BEGIN
      IF EXISTS(SELECT FROM ledger_months WHERE month_key=k) THEN RETURN; END IF;
      PERFORM pg_advisory_xact_lock(140013);
      IF EXISTS(SELECT FROM ledger_months WHERE month_key=k) THEN RETURN; END IF;
      EXECUTE format('CREATE TABLE public.%I PARTITION OF public.swaps FOR VALUES FROM (%s) TO (%s)','swaps_'||k,lo,hi);
      INSERT INTO ledger_months(month_key,lower_bound,upper_bound) VALUES(k,lo,hi);
    END $$;
    CREATE TABLE IF NOT EXISTS dirty_days(day bigint PRIMARY KEY);
    CREATE TABLE IF NOT EXISTS verified_days(day bigint PRIMARY KEY, ledger bigint NOT NULL, station bigint NOT NULL,
      minutes bigint NOT NULL, checked timestamptz NOT NULL, detail_error boolean NOT NULL);
    CREATE TABLE IF NOT EXISTS schema_versions(version int PRIMARY KEY, installed timestamptz DEFAULT now());
    CREATE OR REPLACE FUNCTION ledger_changes() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
      INSERT INTO dirty_days SELECT DISTINCT (occurred+28800)/86400 AS d FROM changed_rows ORDER BY d
        ON CONFLICT(day) DO UPDATE SET day=excluded.day;
      RETURN NULL;
    END $$;
    CREATE OR REPLACE TRIGGER swaps_changed AFTER INSERT ON swaps
      REFERENCING NEW TABLE AS changed_rows FOR EACH STATEMENT EXECUTE FUNCTION ledger_changes();
    SELECT ensure_month(extract(epoch FROM now())::bigint);
    SELECT ensure_month(extract(epoch FROM (now()+interval '1 month'))::bigint);
    DO $$ DECLARE m bigint; BEGIN
      IF NOT EXISTS(SELECT FROM schema_versions WHERE version=13) THEN
        IF to_regclass('public.swaps_v12_source') IS NOT NULL THEN
          FOR m IN SELECT min(occurred) FROM swaps_v12_source GROUP BY date_trunc('month',to_timestamp(occurred) AT TIME ZONE 'Asia/Shanghai') LOOP
            PERFORM ensure_month(m);
          END LOOP;
          INSERT INTO swaps SELECT * FROM swaps_v12_source;
          IF EXISTS((SELECT * FROM swaps_v12_source EXCEPT SELECT * FROM swaps)
                  UNION ALL (SELECT * FROM swaps EXCEPT SELECT * FROM swaps_v12_source))
            THEN RAISE EXCEPTION 'V13 migration mismatch'; END IF;
        END IF;
        INSERT INTO schema_versions(version) VALUES(13);
      END IF;
    END $$;
    CREATE TABLE IF NOT EXISTS source_snapshot(
      day bigint PRIMARY KEY, imported timestamptz DEFAULT now(), principal text NOT NULL, reference text NOT NULL);
    CREATE TABLE IF NOT EXISTS source_completed(
      day bigint REFERENCES source_snapshot(day),station int NOT NULL,code text NOT NULL,battery text NOT NULL,
      PRIMARY KEY(day,station,code));
    CREATE INDEX IF NOT EXISTS orders_day ON swap_orders(happened,station,code) WHERE status='completed';
    -- 归档使用同一个事务迁移分区和元数据。只允许已结束至少一个完整月的分区。
    CREATE OR REPLACE FUNCTION archive_month(k int) RETURNS boolean LANGUAGE plpgsql AS $$
    BEGIN
      PERFORM pg_advisory_xact_lock(140013);
      UPDATE ledger_months SET is_cold=true, archived=now() WHERE month_key=k AND NOT is_cold
        AND upper_bound<=extract(epoch FROM ((date_trunc('month',now() AT TIME ZONE 'Asia/Shanghai')-interval '1 month') AT TIME ZONE 'Asia/Shanghai'));
      IF NOT FOUND THEN RETURN false; END IF;
      EXECUTE format('ALTER TABLE public.%I SET SCHEMA cold','swaps_'||k);
      RETURN true;
    END $$;
    """;

    // 已核对的日期只读取缓存结果。锁住变脏的日期后才读明细，避免提交中的新流水被误清除。
    // 每轮再轮查一个历史日，发现不通过应用入口写入的差异。没有改变原始账目。
    public const string Check="""
    INSERT INTO dirty_days SELECT (extract(epoch FROM now())::bigint+28800)/86400 ON CONFLICT DO NOTHING;
    INSERT INTO dirty_days SELECT day FROM verified_days WHERE checked<now()-interval '1 hour'
      ORDER BY checked LIMIT 1 ON CONFLICT DO NOTHING;
    WITH todo AS (DELETE FROM dirty_days RETURNING day)
    INSERT INTO verified_days
    SELECT d.day,x.n,y.n,z.n,clock_timestamp(),x.bad OR z.bad
    FROM todo d
    CROSS JOIN LATERAL (
      SELECT coalesce(sum(actual),0)::bigint n,coalesce(bool_or(actual IS DISTINCT FROM counted),false) bad
      FROM (SELECT station_id,count(*) actual FROM swaps
        WHERE occurred>=d.day*86400-28800 AND occurred<(d.day+1)*86400-28800 GROUP BY station_id) a
      FULL JOIN (SELECT station_id,n counted FROM station_day WHERE day=d.day) b USING(station_id)
    ) x
    CROSS JOIN LATERAL (SELECT coalesce(sum(n),0)::bigint n FROM station_day WHERE day=d.day) y
    CROSS JOIN LATERAL (
      SELECT coalesce(sum(counted),0)::bigint n,coalesce(bool_or(actual IS DISTINCT FROM counted OR duration IS DISTINCT FROM seconds),false) bad
      FROM (SELECT occurred/60 AS minute,count(*) actual,sum(seconds) seconds FROM swaps
        WHERE occurred>=d.day*86400-28800 AND occurred<(d.day+1)*86400-28800 GROUP BY 1) a
      FULL JOIN (SELECT minute,n counted,duration FROM minutes WHERE minute>=d.day*1440-480 AND minute<(d.day+1)*1440-480) b USING(minute)
    ) z
    ON CONFLICT(day) DO UPDATE SET ledger=excluded.ledger,station=excluded.station,minutes=excluded.minutes,
       checked=excluded.checked,detail_error=excluded.detail_error;
    INSERT INTO reconciliation(ledger,counted,station,minutes,mismatch)
    SELECT a,b,c,d, bad OR a<>b OR b<>c OR c<>d FROM
      (SELECT coalesce(sum(ledger),0) a,coalesce(sum(station),0) c,coalesce(sum(minutes),0) d,
              coalesce(bool_or(detail_error),false) bad FROM verified_days) t,
      (SELECT coalesce(sum(accepted),0) b FROM counters) q;
    """;

    public sealed record SourceRow(int Station,string Code,string Battery);
    public sealed record Snapshot(string Reference,SourceRow[] Rows);
    static long Day(DateOnly date)=>date.DayNumber-DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;
    public static void Map(WebApplication app,NpgsqlDataSource db)
    {
        app.MapGet("/api/ops/partitions",async ()=>{
            await using var cmd=db.CreateCommand("SELECT month_key,is_cold,lower_bound,upper_bound,archived FROM ledger_months ORDER BY month_key DESC");
            await using var r=await cmd.ExecuteReaderAsync();var rows=new List<object>();
            while(await r.ReadAsync())rows.Add(new{month=r[0],cold=r[1],start=r[2],end=r[3],archived=r.IsDBNull(4)?null:r[4]});
            return rows;
        });
        app.MapPost("/api/ops/partitions/{month:int}/archive",async (int month)=>{
            await using var cmd=db.CreateCommand("SELECT archive_month($1)");cmd.Parameters.AddWithValue(month);
            return await cmd.ExecuteScalarAsync() is true?Results.Ok():Results.Conflict();
        });
        // 独立订单来源明确提交一天的完整成功清单。空清单与尚未导入必须区分。
        app.MapPost("/api/ops/source/{date}",async (DateOnly date,Snapshot snapshot,HttpContext c)=>{
            if(Day(date)<0 || snapshot.Reference is not {Length:>0 and <=100} || snapshot.Rows is not {Length:<=100000}
                || snapshot.Rows.Any(x=>x==null||x.Station is <1 or >SwapPulse.StationCatalog.Capacity || !Orders.Code(x.Code)||!Orders.Code(x.Battery))
                || snapshot.Rows.DistinctBy(x=>(x.Station,x.Code)).Count()!=snapshot.Rows.Length)return Results.BadRequest();
            await using var conn=await db.OpenConnectionAsync();
            await using var tx=await conn.BeginTransactionAsync();
            await using var cmd=new NpgsqlCommand("""
              INSERT INTO source_snapshot(day,principal,reference) VALUES(@day,@actor,@ref)
                ON CONFLICT(day) DO UPDATE SET imported=now(),principal=excluded.principal,reference=excluded.reference;
              DELETE FROM source_completed WHERE day=@day;
              INSERT INTO source_completed SELECT @day,"Station","Code","Battery" FROM jsonb_to_recordset(@rows::jsonb)
                AS t("Station" int,"Code" text,"Battery" text)
              """,conn,tx);
            cmd.Parameters.AddWithValue("day",Day(date));cmd.Parameters.AddWithValue("actor",(string)c.Items["who"]!);
            cmd.Parameters.AddWithValue("ref",snapshot.Reference);cmd.Parameters.AddWithValue("rows",JsonSerializer.Serialize(snapshot.Rows));
            await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();return Results.Ok(new{date,rows=snapshot.Rows.Length});
        });
        app.MapGet("/api/ops/source/{date}",async (DateOnly date)=>{
            await using var cmd=db.CreateCommand("""
              WITH ext AS (SELECT station,code,battery FROM source_completed WHERE day=@day),
              actual AS (SELECT o.station,o.code,o.battery FROM swaps s JOIN swap_orders o ON o.event_id=s.id
                WHERE s.occurred>=@day*86400-28800 AND s.occurred<(@day+1)*86400-28800),
              diff AS (SELECT station,code,CASE WHEN b.battery IS NULL THEN 'missing' WHEN a.battery IS NULL THEN 'unexpected'
                ELSE 'battery_mismatch' END AS reason FROM ext a FULL JOIN actual b USING(station,code)
                WHERE a.battery IS DISTINCT FROM b.battery)
              SELECT reference,imported,(SELECT count(*) FROM diff),
                (SELECT coalesce(jsonb_agg(r),'[]'::jsonb)::text FROM (SELECT * FROM diff ORDER BY station,code LIMIT 100) r)
              FROM source_snapshot WHERE day=@day
              """);
            cmd.Parameters.AddWithValue("day",Day(date));
            await using var r=await cmd.ExecuteReaderAsync();
            if(!await r.ReadAsync())return Results.NotFound();
            return Results.Ok(new{date,reference=r[0],at=r[1],differences=r[2],sample=JsonSerializer.Deserialize<JsonElement>(r.GetString(3))});
        });
    }
}
