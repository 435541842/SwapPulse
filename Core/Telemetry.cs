using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// 指标使用固定维度。流水号只进日志和链路，避免产生数百万条 Prometheus 时间序列。
public static class Telemetry
{
    const string Name = "SwapPulse.Flow";
    static readonly ActivitySource Source = new(Name);
    static readonly Meter Meter = new(Name);
    static readonly Counter<long> Stages = Meter.CreateCounter<long>("swap_stage_events");
    static readonly Histogram<double> Times = Meter.CreateHistogram<double>("swap_stage_duration_seconds");
    static readonly Histogram<double> ReceiptTimes = Meter.CreateHistogram<double>("swap_ack_seconds");
    static ILogger? Log;
    static string Instance = "";
    public static void Configure(WebApplicationBuilder builder, string role)
    {
        Instance = role switch {
            "fleet"=>"fleet"+Wire.Secret("FLEET_ID"), "ingress"=>"ingress"+Wire.Secret("GATEWAY_ID"),
            "worker"=>Wire.WorkerId, _=>Wire.BoardId
        };
        var url=Environment.GetEnvironmentVariable("OTLP_URL")??"http://collector:4318";
        void Export(OtlpExporterOptions options, string signal)
        {
            options.Endpoint=new Uri($"{url}/v1/{signal}");
            options.Protocol=OtlpExportProtocol.HttpProtobuf;
            options.TimeoutMilliseconds=4000;
        }
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r=>r.AddService("swap-"+role,serviceVersion:"14.0",serviceInstanceId:Instance))
            .WithTracing(t=>t.AddSource(Name).SetSampler(new AlwaysOnSampler()).AddOtlpExporter(o=>Export(o,"traces")))
            .WithMetrics(m=>m.AddMeter(Name)
                .AddView("swap_*_seconds",new ExplicitBucketHistogramConfiguration {
                    Boundaries=[.001,.005,.01,.025,.05,.1,.25,.5,1,2,5,10,20,30,60,120] })
                .AddPrometheusExporter());
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(Name,LogLevel.Information);
        builder.Logging.AddOpenTelemetry(o=>{
            o.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("swap-"+role,serviceInstanceId:Instance));
            o.IncludeFormattedMessage=true;
            o.AddOtlpExporter(e=>Export(e,"logs"));
        });
        Meter.CreateObservableGauge("swap_process_memory_bytes",()=>Environment.WorkingSet);
        Meter.CreateObservableGauge("swap_threadpool_queue",()=>ThreadPool.PendingWorkItemCount);
    }

    // 每个端点直接暴露本实例的状态。三台大屏看到同一账本，聚合时须使用 max 而非 sum。
    public static void Map(WebApplication app,string role)
    {
        Log=app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Name);
        app.MapPrometheusScrapingEndpoint();
        void Gauge(string name, Func<long> data) => Meter.CreateObservableGauge(name,data);
        switch(role)
        {
            case "fleet":
                var f=app.Services.GetRequiredService<Fleet>();
                Meter.CreateObservableGauge<long>("swap_station_connections",()=>{
                    var row=f.Status();
                    return row.Routes.Select((v,i)=>new Measurement<long>(v,new KeyValuePair<string,object?>("site",("ABC"[i]).ToString())));
                });
                Gauge("swap_outbox_pending",()=>f.Status().Pending);
                Gauge("swap_backup_connections",()=>f.Status().Standby.Sum());
                Gauge("swap_station_generated",()=>f.Status().Generated);
                Gauge("swap_station_receipts",()=>f.Status().Returns);
                Gauge("swap_station_failures",()=>f.Status().Failed);
                break;
            case "worker":
                Gauge("swap_commit_circuit_open",()=>Reliability.Breaker.Open?1:0);
                var w=app.Services.GetRequiredService<Worker>();
                Gauge("swap_consumer_ready",()=>w.Status().Consuming?1:0);
                break;
            case "ingress":
                Gauge("swap_ingress_throttled",()=>Interlocked.Read(ref Reliability.Limited));
                var g=app.Services.GetRequiredService<Ingress>();
                Gauge("swap_gateway_ready",()=>g.Status().Ready?1:0);
                Gauge("swap_gateway_published",()=>g.Status().Published);
                Gauge("swap_gateway_invalid",()=>g.Status().Invalid);
                Meter.CreateObservableGauge<long>("swap_queue_depth",()=>g.Status().Partitions.Select(
                    p=>new Measurement<long>(p.Queued,new KeyValuePair<string,object?>("partition",p.Index.ToString()))));
                break;
            case "dashboard":
                Gauge("swap_open_dead_letters",()=>Interlocked.Read(ref Reliability.Unresolved));
                Gauge("swap_reconcile_mismatch",()=>Interlocked.Read(ref Reliability.Mismatch));
                Gauge("swap_reconcile_timestamp",()=>Interlocked.Read(ref Reliability.LastCheck));
                var b=app.Services.GetRequiredService<Board>();
                var ha=app.Services.GetRequiredService<Availability>();
                Gauge("swap_board_fresh",()=>b.Healthy?1:0);
                Gauge("swap_ledger_rows",()=>Interlocked.Read(ref LedgerRows));
                Gauge("swap_ledger_duplicates",()=>Interlocked.Read(ref Duplicates));
                Meter.CreateObservableGauge<long>("swap_member_ready",()=>ha.Latest?.Groups.SelectMany(g=>g.Nodes.Select(
                    n=>new Measurement<long>(n.Up?1:0,new("component",g.Name),new("member",n.Name),new("state",n.Role=="主库"?"primary":n.Role=="同步备库"?"sync":"member"))))??[]);
                break;
        }
        Log.LogInformation("service_started instance={Instance}", Instance);
    }
    public static long LedgerRows, Duplicates;
    public static void Latency(long tick)
    {
        if (tick!=0) ReceiptTimes.Record(Stopwatch.GetElapsedTime(tick).TotalSeconds);
    }
    public static void Fault(string operation,Exception ex) =>
        Log?.LogWarning("operation={Operation} error={Error} instance={Instance}",operation,ex.GetType().Name,Instance);

    // 消息队列不会自动传递 .NET 的异步上下文。每条消息显式携带 W3C traceparent。
    // 立即还原 Activity.Current，避免同一数据库批次的相邻换电被误串成父子关系。
    public sealed class Step : IDisposable
    {
        readonly Swap row;
        readonly string name;
        readonly Activity? span;
        readonly long tick=Stopwatch.GetTimestamp();
        bool success;
        public Swap Next => span?.Id is string id ? row with {TraceParent=id} : row;
        public Step(Swap item, string stage, ActivityKind kind=ActivityKind.Internal)
        {
            row=item;
            name=stage;
            var prior=Activity.Current;
            try
            {
                Activity.Current=null;
                ActivityContext.TryParse(item.TraceParent,null,true,out var parent);
                span=Source.StartActivity(stage,kind,parent);
                span?.SetTag("swap.id",item.Id.ToString()).SetTag("station.id",item.StationId)
                    .SetTag("swap.gateway",item.Gateway).SetTag("swap.backup",item.ViaSite)
                    .SetTag("swap.instance",Instance);
                if(item.Run.HasValue) span?.SetTag("swap.batch",item.Run.Value.ToString());
            }
            finally { Activity.Current=prior; }
        }
        public void Ok()=>success=true;
        public void Dispose()
        {
            double seconds=Stopwatch.GetElapsedTime(tick).TotalSeconds;
            TagList tags=new(){{"stage",name},{"result",success?"ok":"error"}};
            Stages.Add(1,tags);
            Times.Record(seconds,tags);
            if(span==null)return;
            var prior=Activity.Current;
            try
            {
                Activity.Current=span;
                span.SetStatus(success?ActivityStatusCode.Ok:ActivityStatusCode.Error);
                // 保留每笔流水的关键日志。压测时减少逐段日志量，链路仍按全量记录。
                if(!success || row.Run==null || name is "postgres.commit" or "station.receipt")
                    Log?.Log(success?LogLevel.Information:LogLevel.Warning,
                        "stage={Stage} swap_id={SwapId} trace_id={TraceId} station={Station} instance={Instance} elapsed_ms={ElapsedMs} success={Success}",
                        name,row.Id.ToString(),span.TraceId.ToString(),row.StationId,Instance,Math.Round(seconds*1000,3),success);
            }
            finally { span.Dispose(); Activity.Current=prior; }
        }
    }

    public static Swap Mark(Swap row,string name)
    {
        using var step=new Step(row,name);
        step.Ok();
        return step.Next;
    }
    public static byte[] Ack(Swap row)
    {
        if(row.TraceParent is not {Length:55} parent)return row.Id.ToByteArray();
        var result=new byte[71];
        row.Id.TryWriteBytes(result);
        System.Text.Encoding.ASCII.GetBytes(parent,result.AsSpan(16));
        return result;
    }
}
