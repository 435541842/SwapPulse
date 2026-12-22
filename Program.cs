using Npgsql;
using SwapPulse;

// 从这里了解程序如何启动。完整的上报和统计流程集中在 Core/SwapFlow.cs。
// Compose 用同一个程序集启动多种进程，首个参数决定当前进程承担的工作。
var role = args.FirstOrDefault() ?? "dashboard";
if (role=="check-revocation") { await KeyRing.CheckRevocation();return; }
if (role=="update-service") { KeyRing.UpdateService();return; }
if (role=="crl") { KeyRing.Serve();return; }
if (role=="identity") { await IdentityHub.Run();return; }
if (role=="account") { IdentityHub.Account();return; }
if (role=="station-probe") { await StationProbe.Run(int.Parse(args[1]));return; }
if (role=="queue-test") { await Reliability.Exercise(args[1]);return; }
if (role=="cert-test") { await Certificates.Test();return; }
if (role=="pki") { Certificates.Provision(args.Length>1?int.Parse(args[1]):0); return; }
if (role=="receiver") { Delivery.Run();return; }
if (role=="observer") { Observer.Run(); return; }
if (role == "probe")
{
    Environment.ExitCode = await Availability.WaitForCluster();
    return;
}
var builder = WebApplication.CreateBuilder([]);
builder.Services.AddSignalR();
if(role=="dashboard")Federation.Configure(builder);
Telemetry.Configure(builder,role);
// 只有消费者和大屏访问 PostgreSQL。通过容器环境变量注入密码，每个进程复用自己的连接池。
if (role is "dashboard" or "worker")
{
    var cs = new NpgsqlConnectionStringBuilder
    {
        Host = "pg1,pg2,pg3",
        HostRecheckSeconds = 1,
        Username = "swaps",
        Database = "swaps",
        Password = Wire.Secret("DB_PASSWORD"),
        Timeout = 4,
        CommandTimeout = 10,
        MaxPoolSize = 10,
        GssEncryptionMode = GssEncryptionMode.Disable,
        ApplicationName = role
    };
    // 多主机池只接受当前可写主库。重连时重新核对角色，避免固定绑定首台数据库。
    builder.Services.AddSingleton<NpgsqlDataSource>(_ => new NpgsqlDataSourceBuilder(cs.ConnectionString)
        .BuildMultiHost().WithTargetSession(TargetSessionAttributes.ReadWrite));
}

// 后台任务和 HTTP 端点要共享同一个实例，否则 HTTP 看到的连接数、待回执数会与后台任务分离。
if (role == "fleet") builder.Services.AddSingleton<Fleet>().AddHostedService(p => p.GetRequiredService<Fleet>());
else if (role == "ingress") builder.Services.AddSingleton<Ingress>().AddHostedService(p => p.GetRequiredService<Ingress>());
else if (role == "worker") builder.Services.AddSingleton<Worker>().AddHostedService(p => p.GetRequiredService<Worker>());
else if (role == "dashboard")
{
    builder.Services.AddHostedService<Reliability>();
    builder.Services.AddSingleton<Availability>().AddHostedService(p => p.GetRequiredService<Availability>());
    builder.Services.AddSingleton<Board>().AddHostedService(p => p.GetRequiredService<Board>());
}
else throw new ArgumentException("role: dashboard | fleet | ingress | worker");

var app = builder.Build();
Telemetry.Map(app,role);
if(role is "fleet" or "ingress")Access.Internal(app);
switch (role)
{
    // fleet 和 ingress 的 HTTP 接口只在容器网络中使用。浏览器请求统一发给 dashboard。
    case "fleet":
        app.MapGet("/status", (Fleet f) => f.Status());
        app.MapGet("/trace", (Fleet f) => f.Trace());
        app.MapPost("/prepare/{id:guid}", (Guid id, Fleet f, CancellationToken ct) => f.Prepare(id,ct));
        app.MapPost("/control", (Operation op, Fleet f) => f.Control(op));
        break;
    case "ingress":
        app.MapPost("/drill", (Operation op, Ingress i) => i.Drill(op));
        app.MapGet("/status", (Ingress i) => i.Status());
        break;
    case "worker":
        app.MapGet("/status", (Worker w) => w.Status());
        break;
    case "dashboard":
        // 先准备表和索引，再开放大屏接口。重复执行建表语句不会清空已有流水。
        var db = app.Services.GetRequiredService<NpgsqlDataSource>();
        // 三个实例可同时启动，建表和索引用事务级锁串行，避免系统目录竞争。
        await using (var conn = await db.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(6000001); " + Partitions.Before+Ledger.Schema+";"+Access.Schema+Orders.Schema+Reliability.Schema+Reliability.Tables+Partitions.Schema, conn, tx);
            await cmd.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        Federation.Map(app);
        Access.Map(app,db);
        Reliability.Map(app,db);
        Observer.Map(app,db);
        Partitions.Map(app,db);
        var stations = StationCatalog.Create(Directory.GetCurrentDirectory());
        // 分开存活探测与账本就绪。主库切换时健康面板和站端遥测仍可用。
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Swap-Board"] = Wire.BoardId;
            await next();
        });
        app.MapGet("/alive", () => new { id = Wire.BoardId });
        app.MapGet("/api/edge", (Board b) => b.Edge());
        app.UseDefaultFiles();
        app.UseStaticFiles();
        // 未安装可选底图时，告诉前端使用站点分组视图。
        if (!File.Exists(Path.Combine(app.Environment.WebRootPath, "china.json")))
            app.MapGet("/china.json", () => Results.NoContent());
        // SignalR 推送完整快照，overview 供脚本轮询，batches 按批次直接查库对账。
        app.MapHub<ScreenHub>("/live");
        app.MapGet("/api/stations", () => stations);
        app.MapGet("/api/releases/{run:guid}", (Guid run, Board board) => board.Decision(run));
        app.MapGet("/api/overview", (Board b) => b.Read());
        app.MapGet("/api/ha", (Availability ha) => ha.Read());
        app.MapGet("/api/history", () => History.List(db));
        app.MapGet("/api/batches/{run:guid}", (Guid run) => Ledger.Batch(db, run));
        app.MapPost("/api/simulation", (Operation op, Board b,HttpContext ctx) => {ctx.Items["action"]="command/"+op.Action+"/"+op.Speed;return b.Control(op);});
        // 健康检查只说明近期读到了统计快照。全站压测还需检查在线数和消费者数。
        app.MapGet("/health", (Board b) => b.Healthy ? Results.Ok("ready") : Results.StatusCode(503));
        break;
}
app.Run();
