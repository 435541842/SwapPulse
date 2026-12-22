using Microsoft.Data.Sqlite;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// V14 · 独立告警接收器。事务提交后才返回 2xx。接收端滚动重启、两台 AM 重送均不重复入箱。
public static class Delivery
{
    static readonly string Destination=Environment.GetEnvironmentVariable("SWAP_ALERT_WEBHOOK_URL")??"";
    static readonly string Auth=Environment.GetEnvironmentVariable("SWAP_WEBHOOK_TOKEN")??"";
    static readonly HttpClient Client=new(new HttpClientHandler{ AllowAutoRedirect=false })
        {Timeout=TimeSpan.FromSeconds(8)};
    static readonly Lock Gate=new();
    static SqliteConnection Open()
    {
        var db=new SqliteConnection("Data Source=/notify/inbox.db;Default Timeout=5");
        db.Open();
        return db;
    }
    static object Read(bool metrics)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT count(*),count(*) FILTER(WHERE state='waiting'),coalesce(sum(attempts),0),count(*) FILTER(WHERE state='sent') FROM events";
        using var row=cmd.ExecuteReader();
        row.Read();
        long received=row.GetInt64(0), pending=row.GetInt64(1), tries=row.GetInt64(2), sent=row.GetInt64(3);
        row.Close();
        if(metrics)return $"swap_alert_received {received}\nswap_alert_pending {pending}\nswap_alert_attempts {tries}\nswap_alert_sent {sent}\n";
        cmd.CommandText="SELECT id,received,name,phase,state,attempts FROM events ORDER BY rowid DESC LIMIT 50";
        using var data=cmd.ExecuteReader();
        var recent=new List<object>();
        while(data.Read())recent.Add(new{id=data[0],at=data[1],name=data[2],phase=data[3],state=data[4],attempts=data[5]});
        return new{received,pending,sent,external=Destination.Length>0,recent};
    }
    static IResult Accept(HttpContext ctx,JsonElement msg)
    {
        if(!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString()),
              Encoding.UTF8.GetBytes("Bearer "+Wire.Secret("HOOK_KEY"))))return Results.Unauthorized();
        if(!msg.TryGetProperty("alerts",out var alerts)||alerts.ValueKind!=JsonValueKind.Array)return Results.BadRequest();
        lock(Gate)
        {
            using var db=Open();
            using var tx=db.BeginTransaction();
            foreach(var a in alerts.EnumerateArray())
            {
                if(!a.TryGetProperty("labels",out var labels)||!labels.TryGetProperty("alertname",out var name)||
                   !a.TryGetProperty("fingerprint",out var fp)||!a.TryGetProperty("startsAt",out var start)||
                   !a.TryGetProperty("status",out var phase))return Results.BadRequest();
                string id=$"{fp}/{start}/{phase}";
                using var insert=db.CreateCommand();
                insert.Transaction=tx;
                insert.CommandText="INSERT OR IGNORE INTO events(id,name,phase,payload,state) VALUES($id,$name,$phase,$body,$state)";
                insert.Parameters.AddWithValue("$id",id);
                insert.Parameters.AddWithValue("$name",name.ToString());
                insert.Parameters.AddWithValue("$phase",phase.ToString());
                insert.Parameters.AddWithValue("$body",JsonSerializer.Serialize(new{eventId=id,alert=a}));
                // 只将启用地址后收到的告警放入外发队列，以前的本地历史不会补发到外部。
                insert.Parameters.AddWithValue("$state",Destination.Length>0?"waiting":"local");
                insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return Results.Ok();
    }
    static async Task Forward(CancellationToken ct)
    {
        using var db=Open();
        using var select=db.CreateCommand();
        select.CommandText="SELECT id,payload,attempts FROM events WHERE state='waiting' AND due<=unixepoch() ORDER BY due,rowid LIMIT 1";
        using var row=select.ExecuteReader();
        if(!row.Read()){await Task.Delay(1500,ct);return;}
        var id=row.GetString(0);var body=row.GetString(1);int tries=row.GetInt32(2);
        row.Close();
        bool ok=false;
        try
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,Destination);
            req.Content=new StringContent(body,Encoding.UTF8,"application/json");
            req.Headers.Add("Idempotency-Key",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
            if(Auth.Length>0)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Auth);
            using var res=await Client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            ok=res.IsSuccessStatusCode;
        }
        catch(Exception e) when(e is HttpRequestException or TaskCanceledException or FormatException){}
        using var update=db.CreateCommand();
        update.CommandText="UPDATE events SET attempts=attempts+1,due=unixepoch()+$delay,state=$state WHERE id=$id";
        update.Parameters.AddWithValue("$delay",Math.Min(900,5<<Math.Min(tries,8)));
        update.Parameters.AddWithValue("$state",ok?"sent":"waiting");
        update.Parameters.AddWithValue("$id",id);
        update.ExecuteNonQuery();
    }
    public static void Run()
    {
        if(Destination.Length>0 && (!Uri.TryCreate(Destination,UriKind.Absolute,out var url)||url.Scheme!="https"||url.UserInfo.Length>0))
            throw new InvalidOperationException("Webhook 需要 HTTPS 且不能内嵌账号密码");
        using(var db=Open())
        using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY,received TEXT DEFAULT(strftime('%Y-%m-%dT%H:%M:%fZ','now')),
              name TEXT,phase TEXT,payload TEXT,state TEXT,attempts INTEGER DEFAULT 0,due INTEGER DEFAULT 0);
            CREATE INDEX IF NOT EXISTS waiting ON events(state,due);
            """;
            cmd.ExecuteNonQuery();
        }
        var app=WebApplication.CreateBuilder().Build();
        app.MapPost("/hook",Accept);
        app.MapGet("/metrics",()=>Results.Text((string)Read(true),"text/plain; version=0.0.4"));
        app.MapGet("/status",()=>Results.Json(Read(false)));
        var ct=app.Lifetime.ApplicationStopping;
        if(Destination.Length>0)_=Task.Run(async ()=>{
            while(!ct.IsCancellationRequested)
            {
                try{await Forward(ct);}
                catch(SqliteException){await Task.Delay(3000,ct);}
            }
        },ct);
        app.Run();
    }
}
