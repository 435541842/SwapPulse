using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;

// 独立于三个机房的本地监控辅助进程。只读取 VM 的统计文件，不挂载 Docker socket。
// 启动脚本只交给它 V14 的容器 ID 和服务名。Alertmanager 的本地收件箱单独存卷。
public static class Observer
{
    const string Root="/state/";
    static readonly Lock FileLock=new();
    static readonly HttpClient Client=new(){ Timeout=TimeSpan.FromSeconds(6) };

    static long Read(string path,string key)
    {
        var line=File.ReadLines(path).First(x=>x.StartsWith(key+" ",StringComparison.Ordinal));
        return long.Parse(line.Split(' ',StringSplitOptions.RemoveEmptyEntries)[1],CultureInfo.InvariantCulture);
    }
    static string Metrics()
    {
        var b=new StringBuilder();
        foreach(string field in new[]{"MemAvailable","MemTotal"})
            b.AppendLine($"swap_vm_{(field=="MemAvailable"?"available":"total")}_bytes {Read("/vm/meminfo",field+":")*1024}");
        var cpu=File.ReadLines("/vm/stat").First().Split(' ',StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(long.Parse).ToArray();
        b.AppendLine($"swap_vm_cpu_ticks_total {cpu.Sum()}");
        b.AppendLine($"swap_vm_idle_ticks_total {cpu[3]}");
        if(File.Exists(Root+"nodes"))
        foreach(var line in File.ReadLines(Root+"nodes"))
        {
            var pair=line.Split(' ');
            if(pair.Length!=2 || pair[0].Length!=64 || !pair[0].All(char.IsAsciiHexDigit) || !pair[1].All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'))continue;
            string path=$"/cg/docker/{pair[0]}/";
            if(!Directory.Exists(path))path=$"/cg/system.slice/docker-{pair[0]}.scope/";
            string labels="{service=\""+pair[1]+"\"}";
            try
            {
                long micros=Read(path+"cpu.stat","usage_usec");
                long memory=long.Parse(File.ReadAllText(path+"memory.current").Trim());
                b.AppendLine($"swap_container_cpu_microseconds_total{labels} {micros}");
                b.AppendLine($"swap_container_memory_bytes{labels} {memory}");
                b.AppendLine($"swap_container_present{labels} 1");
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { b.AppendLine($"swap_container_present{labels} 0"); }
        }
        return b.ToString();
    }

    public static void Run()
    {
        var app=WebApplication.CreateBuilder().Build();
        app.MapGet("/metrics",()=>Results.Text(Metrics(),"text/plain; version=0.0.4"));
        app.MapPost("/hooks/alerts",(JsonElement message)=>{
            if(!message.TryGetProperty("alerts",out var list)||list.ValueKind!=JsonValueKind.Array)return Results.BadRequest();
            lock(FileLock)
            {
                var file=Root+"inbox.json";
                var entries=File.Exists(file)?JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(file))!:[];
                foreach(var alert in list.EnumerateArray())
                {
                    entries.Insert(0,JsonSerializer.SerializeToElement(new {
                        at=DateTimeOffset.UtcNow, status=alert.GetProperty("status"), labels=alert.GetProperty("labels"),
                        annotations=alert.GetProperty("annotations"),fingerprint=alert.GetProperty("fingerprint")
                    }));
                }
                File.WriteAllText(file+".new",JsonSerializer.Serialize(entries.Take(200)));
                File.Move(file+".new",file,true);
            }
            return Results.Ok();
        });
        app.MapGet("/inbox",()=>Results.Text(File.Exists(Root+"inbox.json")?File.ReadAllText(Root+"inbox.json"):"[]","application/json"));
        app.Run();
    }

    // 只允许查询固定的内部数据源。所有外部参数先按 GUID 解析，禁止反向代理任意地址。
    static async Task<JsonElement?> Query(string url,CancellationToken ct)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Accept.ParseAdd("application/json");
            using var response=await Client.SendAsync(request,ct);
            if(response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or JsonException) {}
        return null;
    }
    public static void Map(WebApplication app, NpgsqlDataSource db)
    {
        app.MapGet("/api/ops/delivery",async (CancellationToken ct)=>
            await Query("http://receiver:8080/status",ct) is JsonElement data?Results.Json(data):Results.StatusCode(503));
        app.MapGet("/api/alerts",async (CancellationToken ct)=>
            await Query("http://observer:8080/inbox",ct) is JsonElement data?Results.Json(data):Results.StatusCode(503));
        app.MapGet("/api/track/{id:guid}", async (Guid id,CancellationToken ct)=>{
            await using var cmd=db.CreateCommand("SELECT station_id,gateway,worker,traceparent,recorded FROM swaps WHERE id=@id");
            cmd.Parameters.AddWithValue("id",id);
            int station,gateway; string worker,trace; DateTime written;
            await using(var r=await cmd.ExecuteReaderAsync(ct))
            {
                if(!await r.ReadAsync(ct))return Results.NotFound();
                station=r.GetInt32(0);gateway=r.GetInt32(1);worker=r.GetString(2);written=r.GetDateTime(4);
                if(r.IsDBNull(3)|| !System.Diagnostics.ActivityContext.TryParse(r.GetString(3),null,out var context))
                    return Results.Ok(new{id,station,worker,gateway,written,traceId=(string?)null});
                trace=context.TraceId.ToString();
            }
            var query=Uri.EscapeDataString("{service_name=~\"swap-.+\"} |= \""+id+"\"");
            var start=new DateTimeOffset(written).AddMinutes(-15).ToUnixTimeSeconds();
            var end=new DateTimeOffset(written).AddMinutes(15).ToUnixTimeSeconds();
            var spans=Query($"http://tempo:3200/api/traces/{trace}",ct);
            var logs=Query($"http://loki:3100/loki/api/v1/query_range?query={query}&start={start}&end={end}&limit=100",ct);
            await Task.WhenAll(spans,logs);
            return Results.Ok(new{id,station,worker,gateway,written,traceId=trace,tempo=spans.Result,loki=logs.Result});
        });
    }
}
