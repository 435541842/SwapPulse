using System.Globalization;
using System.Text.Json;

namespace SwapPulse;

/// <summary>只读站点目录项。业务消息携带站号，大屏通过目录补全地区、名称和经纬度。</summary>
public record Station(int Id, int Region, string Province, string City, string Name, double Lon, double Lat);

public static class StationCatalog
{
    // 保留原站号、城市、坐标和证书归属。末尾 127 个站只用于历史账本。
    public const int Count = 9_873;
    public const int Capacity = 10_000;
    public static bool Active(int id) => id is >= 1 and <= Count;
    private record City(int Region, string Province, string Name, double Lon, double Lat, int Weight);
    private static readonly string[] Roads = "滨江 星河 新城 人民 中山 科创 云谷 迎宾 长安 望湖 交通 东风 新港 青年 文华 中央 和平 海棠 金桥 远景".Split();
    private static readonly string[] Venues = "广场 公园 东路 南路 中心 北路 西路 大道 商城 园区".Split();

    /// <summary>按城市权重生成固定顺序的模拟站点。相同输入和随机种子让站号能跨进程对应同一地点。</summary>
    public static Station[] Create(string root, bool includeHistory = false)
    {
        // 公开版默认用省份分组示意图。仅在本地提供底图时才对模拟坐标做边界校验。
        var path = Path.Combine(root, "wwwroot", "china.json");
        var shapes = File.Exists(path) ? LoadShapes(path) : null;
        var cities = new List<City>();
        foreach (var line in File.ReadLines(Path.Combine(root, "cities.txt")))
        {
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line)) continue;
            // 每行以省级编码和简称开头，后面按“城市、经度、纬度、权重”四列一组。
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int k = 2; k < tokens.Length; k += 4)
                cities.Add(new City(int.Parse(tokens[0]), tokens[1], tokens[k],
                    double.Parse(tokens[k + 1], CultureInfo.InvariantCulture),
                    double.Parse(tokens[k + 2], CultureInfo.InvariantCulture), int.Parse(tokens[k + 3])));
        }

        // 仍按原目录权重生成，缩容时不能让同一站号映射到其他城市。
        var random = new Random(419);
        var stations = new List<Station>(Capacity);
        int sum = cities.Sum(c => c.Weight), weight = 0;
        foreach (var c in cities)
        {
            weight += c.Weight;
            // 计算截至当前城市的应分配总数，再扣掉已生成数量，避免每个城市单独取整带来的累计误差。
            int n = (int)Math.Round((double)Capacity * weight / sum) - stations.Count;
            var names = (from road in Roads from venue in Venues select road + venue + "站").ToArray();
            random.Shuffle(names);
            for (int i = 0; i < n; i++)
            {
                double x, y;
                int retries = 0;
                do
                {
                    if (++retries > 500) throw new InvalidDataException("坐标超出省界 " + c.Name);
                    var a = random.NextDouble() * Math.Tau;
                    var r = Math.Pow(random.NextDouble(), 0.74) * (c.Lon < 102 ? 2.3 : 1.18);
                    x = Math.Round(c.Lon + Math.Cos(a) * r / Math.Cos(c.Lat * Math.PI / 180), 5);
                    y = Math.Round(c.Lat + Math.Sin(a) * r, 5);
                    // 落在省级外轮廓之外就重采样。坐标仅用于模拟，不能用于导航。
                } while (shapes != null && !shapes[c.Region].Any(ring => ring.Contains(x, y)));
                stations.Add(new(stations.Count + 1, c.Region, c.Province, c.Name, names[i % names.Length] + (i >= names.Length ? $"·{1+i/names.Length}" : ""), x, y));
            }
        }
        return includeHistory ? stations.ToArray() : stations.Take(Count).ToArray();
    }

    // 将 Polygon 与 MultiPolygon 统一为多个外环，按行政区代码前两位索引。
    private static Dictionary<int, Ring[]> LoadShapes(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var result = new Dictionary<int, Ring[]>();
        foreach (var feature in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            var code = feature.GetProperty("properties").GetProperty("adcode");
            if (code.ValueKind != JsonValueKind.Number) continue;
            var geometry = feature.GetProperty("geometry");
            var coords = geometry.GetProperty("coordinates");
            JsonElement[] parts = geometry.GetProperty("type").GetString() == "Polygon" ? [coords] : coords.EnumerateArray().ToArray();
            result[code.GetInt32() / 10000] = parts.Select(p => new Ring(p[0].EnumerateArray().Select(point =>
                (point[0].GetDouble(), point[1].GetDouble())).ToArray())).ToArray();
        }
        return result;
    }

    private class Ring((double X, double Y)[] points)
    {
        readonly double minX = points.Min(p => p.X), maxX = points.Max(p => p.X);
        readonly double minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
        // 先用外接矩形排除远点，再判断水平射线与边界相交的次数是否为奇数。
        public bool Contains(double x, double y)
        {
            if (x < minX || x > maxX || y < minY || y > maxY) return false;
            bool inside = false;
            var a = points[^1];
            foreach (var b in points)
            {
                if ((a.Y > y) != (b.Y > y) && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
                a = b;
            }
            return inside;
        }
    }
}
