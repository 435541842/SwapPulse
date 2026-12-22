using System.Text.Json;
using Npgsql;

/// <summary>明细是对账依据，计时只作为附加信息。重启后仍可从 launches 和 swaps 还原已完成的批次。</summary>
public static class History
{
    public static async Task Save(NpgsqlDataSource db, RunInfo result)
    {
        // 快照与控制请求可能同时观测到完成。只允许同一批次首次写入，避免下一帧重复覆盖。
        await using var cmd=db.CreateCommand("UPDATE launches SET metrics=@metrics::jsonb WHERE id=@run AND metrics IS NULL");
        cmd.Parameters.AddWithValue("run", result.Run);
        cmd.Parameters.AddWithValue("metrics", JsonSerializer.Serialize(result,JsonSerializerOptions.Web));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<object> List(NpgsqlDataSource db)
    {
        // 只查最近 20 批。一个批次在账本上有两个唯一约束，每行对应唯一站号和唯一流水。
        await using var cmd = db.CreateCommand("""
            SELECT l.id,l.start_ms,l.metrics::text,
                   a.n,a.even,a.gate_a,a.workers,a.last_ms,l.expected
            FROM (SELECT * FROM launches WHERE start_ms>0 ORDER BY start_ms DESC LIMIT 20) l
            CROSS JOIN LATERAL (
                SELECT count(*) AS n, count(*) FILTER (WHERE station_id%2=0) AS even,
                       count(*) FILTER (WHERE gateway=0) AS gate_a, count(DISTINCT worker) AS workers,
                       round(extract(epoch FROM max(recorded))*1000-l.start_ms,2)::float8 AS last_ms
                FROM swaps WHERE run_id=l.id
            ) a ORDER BY l.start_ms DESC
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<object>();
        while (await r.ReadAsync())
        {
            var n = r.GetInt64(3);
            var t = r.IsDBNull(2) ? null : JsonSerializer.Deserialize<RunInfo>(r.GetString(2),JsonSerializerOptions.Web);
            double? last = r.IsDBNull(7) ? null : r.GetDouble(7);
            list.Add(new {run=r.GetGuid(0),started=r.GetInt64(1),expected=r.GetInt32(8),rows=n,
                partitions=new[]{r.GetInt64(4),n-r.GetInt64(4)},gateways=new[]{r.GetInt64(5),n-r.GetInt64(5)},
                workers=r.GetInt64(6),lastWriteMs=last,metrics=t,
                timingVerified=t!=null && t.ClockDriftMs<50 && last<=t.LastReceiptUtcMs+1});
        }
        return list;
    }
}
