using System.Text.Json;
using SwapPulse;

// 从项目根目录运行。直接调用生产代码，无需连接集群或写入原始账本。
static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidDataException(label);
}
int[] fleets = [2500, 2500, 2500, 2373];
int[] sites = new int[3], partitions = new int[2];
var stations = StationCatalog.Create(".");
var legacy = StationCatalog.Create(".", includeHistory: true);
Check(stations.Length == 9873 && legacy.Length == 10000, "目录长度");
Check(legacy.Take(stations.Length).SequenceEqual(stations), "站号和坐标保持不变");
Check(stations.Select(s=>s.Region).Distinct().Count()==31, "省份覆盖");
Check(stations.DistinctBy(s=>(s.City,s.Name)).Count()==9873, "站点名称重复");
var seen = new HashSet<int>();
var run = Guid.NewGuid();
var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var samples = new List<TraceSet>();
var nodes = new List<NodeReport>();
var template = new Swap(Guid.NewGuid(),1,started/1000,120,false,null,Gateway:0,OrderId:"QA",BatteryId:"BAT");
Check(!Orders.Valid(template with {StationId=0}) && !Orders.Valid(template with {StationId=9874}), "越界站号");
Environment.SetEnvironmentVariable("FLEET_ID","3");
using var lastFleet = new Fleet();
var lastStatus = lastFleet.Status();
Check(lastStatus.First==7501 && lastStatus.Last==9873 && lastStatus.OfflineIds.Length==2373, "末组初始化");
for (int i=0;i<fleets.Length;i++)
{
    var burst = new Burst(run,started,Burst.NowUs,i);
    var group = Wire.Stations(i).ToArray();
    Check(group.Length==fleets[i] && group.First()==Wire.FirstStation(i) && group.Last()==Wire.LastStation(i),"站组边界");
    foreach(int id in group)
    {
        Check(seen.Add(id) && Wire.FleetOf(id)==i && stations[id-1].Id==id, "站点路由");
        int lane=id%Wire.Lanes, partition=lane%Wire.Partitions;
        var row=template with {StationId=id,ViaSite=1};
        Check(Orders.Valid(row) && Reliability.Valid(row,partition) && !Reliability.Valid(row,1-partition), "入账校验");
        Check(Wire.Receipt(row)==$"backup/{i}/1/{id}/ack", "备用回执");
        sites[(id-1)%3]++;
        partitions[partition]++;
        burst.Launched(id);
        burst.PublishedResult(id,true);
        burst.Reply(id);
        burst.Reply(id);
    }
    Check(burst.Confirmed==fleets[i],"重复回执");
    samples.Add(burst.Samples());
    nodes.Add(lastStatus with {Index=i, First=group.First(), Last=group.Last(),Published=burst.Published,Errors=0});
}
Check(seen.SetEquals(Enumerable.Range(1,9873)), "站号缺口");
Check(sites.SequenceEqual([3291,3291,3291]) && partitions.SequenceEqual([4936,4937]),"机房及分区");
var merged=Burst.Merge(samples.ToArray(),nodes.ToArray());
Check(merged.Confirmed==9873 && merged.Attempts==9873 && merged.Published==9873, "批次聚合");
Console.WriteLine(JsonSerializer.Serialize(new{test="offline",stations=seen.Count,fleets,sites,partitions,confirmed=merged.Confirmed,passed=true}));
if (args.Contains("--fixture"))
{
    Directory.CreateDirectory(".run");
    File.WriteAllText(".run/layout-9873.json",JsonSerializer.Serialize(stations,JsonSerializerOptions.Web));
    File.WriteAllText(".run/layout-9873.sql",Ledger.Schema+";\n"+Access.Schema+";\n");
}
