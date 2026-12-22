using System.Threading.RateLimiting;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

// V9 · 两个 HTTPS 入口和三个大屏副本共享一次登录。数据库只保留会话令牌的摘要。
public static class Access
{
    public static readonly string Schema=$$"""
    CREATE TABLE IF NOT EXISTS web_sessions (
      digest bytea PRIMARY KEY, principal text NOT NULL, expires timestamptz NOT NULL
    );
    ALTER TABLE web_sessions ADD COLUMN IF NOT EXISTS person text;
    ALTER TABLE web_sessions ADD COLUMN IF NOT EXISTS staff_version text;
    ALTER TABLE web_sessions ADD COLUMN IF NOT EXISTS issuer text;
    DELETE FROM web_sessions WHERE issuer IS NULL;
    CREATE TABLE IF NOT EXISTS operations (
      seq bigserial PRIMARY KEY, occurred timestamptz NOT NULL DEFAULT clock_timestamp(),
      principal text NOT NULL, operation text NOT NULL, outcome int NOT NULL, board text NOT NULL
    );
    CREATE INDEX IF NOT EXISTS ops_recent ON operations(occurred);
    CREATE TABLE IF NOT EXISTS stations_enrolled(
      station integer PRIMARY KEY CHECK(station BETWEEN 1 AND 10000), registered timestamptz NOT NULL DEFAULT now()
    );
    INSERT INTO stations_enrolled SELECT generate_series(1,{{SwapPulse.StationCatalog.Count}}) ON CONFLICT DO NOTHING;
    """;
    const string Cookie="__Host-Swap14";
    static byte[] Digest(string token)=>SHA256.HashData(Encoding.UTF8.GetBytes(token));
    static bool Matches(string? supplied,string key)=>!string.IsNullOrEmpty(supplied) &&
        CryptographicOperations.FixedTimeEquals(Digest(supplied),Digest(Wire.Secret(key)));
    static async Task Record(NpgsqlDataSource db,string user,string action,int status)
    {
        await using var audit=db.CreateCommand("INSERT INTO operations(principal,operation,outcome,board) VALUES($1,$2,$3,$4)");
        audit.Parameters.AddWithValue(user);
        audit.Parameters.AddWithValue(action.Length>96?action[..96]:action);
        audit.Parameters.AddWithValue(status);
        audit.Parameters.AddWithValue(Wire.BoardId);
        await audit.ExecuteNonQueryAsync();
    }
    public static bool Disabled(int id)=>!SwapPulse.StationCatalog.Active(id)||File.Exists("/registry/"+id+".off");
    public static void Internal(WebApplication app)
    {
        app.Use(async (c,next)=>{
            if(HttpMethods.IsPost(c.Request.Method) && !Matches(c.Request.Headers["X-Swap-Service"],"INTERNAL_KEY"))
            {c.Response.StatusCode=403;return;}
            await next(c);
        });
    }
    static async Task<string> Identify(HttpContext c,NpgsqlDataSource db)
    {
        if(KeyRing.Service(c.Request.Headers["X-Swap-Service"]))return "automation";
        if(!c.Request.Cookies.TryGetValue(Cookie,out var token))return "anonymous";
        await using var cmd=db.CreateCommand("SELECT principal,person,staff_version,issuer FROM web_sessions WHERE digest=$1 AND expires>now()");
        cmd.Parameters.AddWithValue(Digest(token));
        await using var r=await cmd.ExecuteReaderAsync();
        if(!await r.ReadAsync()||!Federation.Valid(r.GetString(3),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2)))return "anonymous";
        c.Items["person"]=r.GetString(1);
        return r.GetString(0);
    }
    public static async Task Issue(HttpContext c,NpgsqlDataSource db,string role,string person,string? version,string issuer)
    {
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var cmd=db.CreateCommand("INSERT INTO web_sessions(digest,principal,expires,person,staff_version,issuer) VALUES($1,$2,now()+interval '2 hours',$3,$4,$5)");
        cmd.Parameters.AddWithValue(Digest(token));cmd.Parameters.AddWithValue(role);cmd.Parameters.AddWithValue(person);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)version??DBNull.Value);
        cmd.Parameters.AddWithValue(issuer);await cmd.ExecuteNonQueryAsync();
        await Record(db,person,"sso/"+role,200);
        c.Response.Cookies.Append(Cookie,token,new CookieOptions{Secure=true,HttpOnly=true,Path="/",SameSite=SameSiteMode.Strict,MaxAge=TimeSpan.FromHours(2)});
    }
    static FixedWindowRateLimiter Budget(int n)=>new(new FixedWindowRateLimiterOptions{PermitLimit=n,Window=TimeSpan.FromSeconds(30),QueueLimit=0,AutoReplenishment=true});
    static readonly FixedWindowRateLimiter Logins=Budget(12),Commands=Budget(40);
    public static void Map(WebApplication app,NpgsqlDataSource db)
    {
        // HAProxy 会删除客户端的转发标头，管理路由只在 TLS 监听器开放。
        app.Use(async (c,next)=>{
            var r=c.Request;
            var path=r.Path;
            if(!path.StartsWithSegments("/api/ops") && !path.StartsWithSegments("/api/simulation"))
            {await next(c);return;}
            c.Response.Headers.CacheControl="no-store";
            if(r.Headers["X-Forwarded-Proto"]!="https"){c.Response.StatusCode=403;return;}
            var write=!HttpMethods.IsGet(r.Method);
            var who=await Identify(c,db);
            var actor=(string?)c.Items["person"]??who;
            c.Items["who"]=actor;
            var login=string.Equals(path.Value,"/api/ops/login",StringComparison.OrdinalIgnoreCase);
            var op=path.Value??"";
            if(write)
            {
                using var lease=(login?Logins:Commands).AttemptAcquire();
                if(!lease.IsAcquired){c.Response.Headers.RetryAfter="30";c.Response.StatusCode=429;return;}
            }
            if(write && (r.Headers["X-Swap-Intent"]!="control" ||
               (r.Headers.Origin.Count!=0 && r.Headers.Origin!="https://"+r.Host.Value)))
            {await Record(db,actor,op,403);c.Response.StatusCode=403;return;}
            var admin=who is "admin" or "automation";
            bool allowed=who!="anonymous" && (
                path.StartsWithSegments("/api/simulation") ? admin || who=="operator" :
                path.StartsWithSegments("/api/ops/logout") || path.StartsWithSegments("/api/ops/me") ||
                path.StartsWithSegments("/api/ops/status") || admin);
            if(!allowed)
            {
                int denied=who=="anonymous"?401:403;
                await Record(db,actor,op,denied);c.Response.StatusCode=denied;return;
            }
            if(write && !login)await Record(db,actor,op,102);
            try {await next(c);}
            catch {if(write)await Record(db,actor,op,500);throw;}
            if(write)await Record(db,(string)c.Items["who"]!,c.Items["action"] as string??op,c.Response.StatusCode);
        });
        app.MapPost("/api/ops/logout",async (HttpContext c)=>{
            await using var cmd=db.CreateCommand("DELETE FROM web_sessions WHERE digest=$1 OR expires<=now()");
            cmd.Parameters.AddWithValue(Digest(c.Request.Cookies[Cookie]??""));await cmd.ExecuteNonQueryAsync();
            c.Response.Cookies.Delete(Cookie,new CookieOptions{Secure=true,Path="/"});
            return Results.NoContent();
        });
        app.MapGet("/api/ops/me",async (HttpContext c)=>new{user=await Identify(c,db),person=c.Items["who"],board=Wire.BoardId});
        app.MapGet("/api/ops/audit",async ()=>{
            await using var cmd=db.CreateCommand("SELECT seq,occurred,principal,operation,outcome,board FROM operations ORDER BY seq DESC LIMIT 80");
            await using var rows=await cmd.ExecuteReaderAsync();var list=new List<object>();
            while(await rows.ReadAsync())list.Add(new{seq=rows.GetInt64(0),at=rows.GetDateTime(1),user=rows.GetString(2),action=rows.GetString(3),status=rows.GetInt32(4),board=rows.GetString(5)});
            return list;
        });
        Orders.Map(app,db);
    }
}
