using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;

// 监控单独运行。即使账本主库正在选举，/api/ha 仍能返回探测结果，不依赖 Redis 或业务快照。
public sealed class Availability : BackgroundService
{
    public record Node(string Name, bool Up, string Role);
    public record Group(string Name, Node[] Nodes, bool Ready, string Detail);
    public record Host(int Server, string Board, bool Reachable, int Online, int Expected, string[] Services);
    public record Health(long Sampled, Group[] Groups, bool Ready, string Via, Host[] Hosts);
    static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime=TimeSpan.FromSeconds(15) })
        { Timeout=TimeSpan.FromSeconds(2) };
    volatile Health? _latest;
    public Health? Latest => _latest;
    public IResult Read() => _latest is { } h ? Results.Ok(h) : Results.StatusCode(503);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { _latest=await Collect(); }
            catch (Exception e) { Console.Error.WriteLine($"集群探测失败 {e.GetType().Name}"); }
            await Task.Delay(4000,ct);
        }
    }

    // 只有集群已组建才允许首次声明三副本队列。重启时不重建数据库、队列或缓存槽位。
    public static async Task<int> WaitForCluster()
    {
        // 空卷初始化的备库可能要等 PostgreSQL 完成首轮检查点，再开始复制。
        for (int i=0;i<160;i++)
        {
            var h=await Collect(bootstrap:true);
            Console.WriteLine(string.Join("  ",h.Groups.Select(g=>$"{g.Name} {g.Nodes.Count(n=>n.Up)}/{g.Nodes.Length} {g.Detail}")));
            if (h.Ready) return 0;
            await Task.Delay(3000);
        }
        return 1;
    }

    static async Task<Health> Collect(bool bootstrap=false)
    {
        var checks = new List<Task<Group>> { Postgres(),Etcd(),Rabbit(bootstrap),Mqtt(),Cache() };
        if (!bootstrap) checks.Add(Boards());
        var groups=await Task.WhenAll(checks);
        var nodes=groups.SelectMany(g=>g.Nodes).ToDictionary(n=>n.Name);
        var hosts=Enumerable.Range(1,3).Select(i=>{
            string[] services=[$"board{i}",$"pg{i}",$"mq{i}",$"broker{i}",$"etcd{i}",$"rc{i}",$"rc{(i+1)%3+4}"];
            int online=services.Count(name=>nodes.TryGetValue(name,out var node) && node.Up);
            return new Host(i,$"board{i}",online>0,online,services.Length,services);
        }).ToArray();
        return new(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),groups,groups.All(g=>g.Ready),Wire.BoardId,hosts);
    }

    static async Task<Group> Boards()
    {
        var nodes=await Task.WhenAll(Enumerable.Range(1,3).Select(async i=>{
            string id=$"board{i}";
            bool up=Field(await Fetch($"http://server{i}:8080/alive"),"id")==id;
            return new Node(id,up,up?"可访问":"未就绪");
        }));
        return new("Board",nodes,nodes.All(n=>n.Up),$"{nodes.Count(n=>n.Up)} / 3 协调器可访问");
    }

    static async Task<JsonElement> Fetch(string url,string? user=null,string? password=null)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            if(user!=null) request.Headers.Authorization=new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
            using var response=await Http.SendAsync(request);
            if(response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        catch(Exception e) when(e is HttpRequestException or TaskCanceledException or JsonException) {}
        return default;
    }
    static string Field(JsonElement value,string name) =>
        value.ValueKind==JsonValueKind.Object && value.TryGetProperty(name,out var p) ? p.ToString() : "";
    static JsonElement[] Items(JsonElement obj,string? key=null)
    {
        if(key!=null && (obj.ValueKind!=JsonValueKind.Object || !obj.TryGetProperty(key,out obj))) return [];
        return obj.ValueKind==JsonValueKind.Array ? obj.EnumerateArray().ToArray() : [];
    }

    static async Task<Group> Postgres()
    {
        var rows=await Task.WhenAll(Enumerable.Range(1,3).Select(i=>Fetch($"http://pg{i}:8008/patroni")));
        bool IsPrimary(JsonElement r) => (Field(r,"role") is "primary" or "master") && Field(r,"state")=="running";
        var master=rows.Count(IsPrimary)==1 ? Array.FindIndex(rows,IsPrimary) : -1;
        var replicas=master<0 ? [] : Items(rows[master],"replication");
        var nodes=rows.Select((r,i)=>{
            var name=$"pg{i+1}";
            var replica=replicas.FirstOrDefault(a=>Field(a,"application_name")==name);
            var sync=Field(replica,"sync_state");
            bool ok=Field(r,"state")=="running" && (i==master || Field(replica,"state")=="streaming");
            return new Node(name,ok,i==master?"主库":ok?(sync=="sync"?"同步备库":"流复制"):"未就绪");
        }).ToArray();
        bool ready=nodes.All(n=>n.Up) && nodes.Any(n=>n.Role=="同步备库");
        return new("PostgreSQL",nodes,ready,master<0?"选主中":$"pg{master+1} 主库 · {nodes.Count(n=>n.Up)-1} 个副本");
    }

    static async Task<Group> Etcd()
    {
        var nodes=await Task.WhenAll(Enumerable.Range(1,3).Select(async i=>{
            var n=$"etcd{i}";
            var ok=Field(await Fetch($"http://{n}:2379/health"),"health").Equals("true",StringComparison.OrdinalIgnoreCase);
            return new Node(n,ok,ok?"健康":"未就绪");
        }));
        return new("etcd",nodes,nodes.All(n=>n.Up),nodes.Count(n=>n.Up)>=2?"可达多数派":"仲裁不足");
    }

    static async Task<Group> Rabbit(bool bootstrap)
    {
        var secret=Wire.Secret("MQ_PASSWORD");
        JsonElement[] members=[],queues=[];
        bool listed=false;
        foreach(var i in new[]{1,2,3})
        {
            string root=$"http://mq{i}:15672/api/";
            members=Items(await Fetch(root+"nodes","swaps",secret));
            if(members.Length==0) continue;
            var list=await Fetch(root+"queues/%2F","swaps",secret);
            if (list.ValueKind!=JsonValueKind.Array) continue;
            listed=true;
            queues=Items(list)
                .Where(q=>Field(q,"name").StartsWith("swap.completed.v14.")).ToArray();
            break;
        }
        var nodes=Enumerable.Range(1,3).Select(i=>{
            string n=$"mq{i}";
            bool ok=members.Any(m=>Field(m,"name")=="rabbit@"+n && Field(m,"running")=="True");
            int leaders=queues.Count(q=>Field(q,"leader")=="rabbit@"+n);
            return new Node(n,ok,!ok?"未就绪":leaders>0?$"主队列 ×{leaders}":"副本");
        }).ToArray();
        // 首次启动由应用声明队列，运行期间缺任一队列都不能视为集群就绪。
        bool full=Enumerable.Range(0,Wire.Partitions).All(p=>queues.Any(q=>
            Field(q,"name")==Wire.QueueFor(p) && Field(q,"type")=="quorum" &&
            Items(q,"online").Length==3 && Field(q,"leader").Length>0));
        return new("RabbitMQ",nodes,listed && nodes.All(n=>n.Up) && (bootstrap || full),
            !listed?"探测失败":queues.Length==0?"等待队列":string.Join(" · ",queues.OrderBy(q=>Field(q,"name")).Select(q=>$"Q{Field(q,"name").Last()} {Items(q,"online").Length}/3")));
    }

    static async Task<Group> Mqtt()
    {
        JsonElement[] members=[];
        for(int i=1;i<=3 && members.Length==0;i++)
            members=Items(await Fetch($"http://broker{i}:18083/api/v5/nodes","swapobserver",Wire.Secret("MONITOR_KEY")));
        var nodes=Enumerable.Range(1,3).Select(i=>{
            var name=$"broker{i}";
            var member=members.FirstOrDefault(m=>Field(m,"node")=="emqx@"+name+".internal");
            bool ok=Field(member,"node_status")=="running";
            return new Node(name,ok,ok?Field(member,"live_connections")+" 连接":"未就绪");
        }).ToArray();
        return new("EMQX",nodes,nodes.All(n=>n.Up),"MQTT 共享订阅");
    }

    // 直接读每台 Redis 的 INFO，独立于客户端连通性；只有主从连接已建立的副本才计入就绪。
    static async Task<Node> RedisNode(int i)
    {
        var name=$"rc{i}";
        try
        {
            using var stop=new CancellationTokenSource(2000);
            var ct=stop.Token;
            using var socket=new TcpClient();
            await socket.ConnectAsync(name,Wire.CachePort(i),ct);
            var stream=socket.GetStream();
            using var reader=new StreamReader(stream,Encoding.ASCII);
            var password=Wire.Secret("CACHE_PASSWORD");
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"AUTH {password}\r\nINFO replication\r\nCLUSTER INFO\r\nCLUSTER NODES\r\n"),ct);
            if(await reader.ReadLineAsync(ct)!="+OK") throw new IOException();
            async Task<string> Bulk()
            {
                var h=await reader.ReadLineAsync(ct);
                if(h==null || !h.StartsWith('$') || !int.TryParse(h.AsSpan(1),out int len) || len<0 || len>65536)
                    throw new IOException();
                char[] buf=new char[len+2];
                if(await reader.ReadBlockAsync(buf,ct)!=buf.Length) throw new IOException();
                // RESP 的最后两个字节是帧终止符，不能多算成一行节点。
                if(buf[len]!='\r' || buf[len+1]!='\n') throw new IOException();
                return new string(buf,0,len);
            }
            string role=await Bulk(), cluster=await Bulk(), peers=await Bulk();
            // noaddr 可能与 cluster_state:ok 同时出现。成员地址不完整会影响下一次多数票。
            if (peers.Contains("noaddr") || peers.Split('\n',StringSplitOptions.RemoveEmptyEntries).Length != 6)
                return new(name,false,"核对地址");
            bool master=role.Contains("role:master");
            bool healthy=cluster.Contains("cluster_state:ok") && cluster.Contains("cluster_slots_ok:16384") && (master || role.Contains("master_link_status:up"));
            return new(name,healthy,master?"主分片":healthy?"副本":"同步中");
        }
        catch(Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { return new(name,false,"未就绪"); }
    }
    static async Task<Group> Cache()
    {
        var nodes=await Task.WhenAll(new[]{1,2,3,6,4,5}.Select(RedisNode));
        var leaders=nodes.Count(n=>n.Up && n.Role=="主分片");
        return new("Redis",nodes,leaders==3 && nodes.All(n=>n.Up),$"{leaders} 主分片 · {nodes.Count(n=>n.Up && n.Role=="副本")} 副本");
    }
}
