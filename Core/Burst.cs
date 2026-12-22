using System.Diagnostics;

/// <summary>每个站占一行，记录首发开始、发布返回和第一次收到入库回执。单位为相对统一发令时间的微秒。</summary>
public record TraceSet(Guid Run, long Started, long[] Begin, long[] End, long[] Receipt, long ClockDriftUs, long LastUtcUs, int Retries);

sealed class Burst(Guid id, long started, long targetUs, int fleet)
{
    public Guid Id => id;
    public long Started => started;
    readonly long[] _begin = new long[Wire.FleetSize(fleet)];
    readonly long[] _end = new long[Wire.FleetSize(fleet)];
    readonly long[] _receipt = new long[Wire.FleetSize(fleet)];
    int _attempts, _success, _failed, _confirmed;
    public int Attempts => Volatile.Read(ref _attempts);
    public int Published => Volatile.Read(ref _success);
    public int Failed => Volatile.Read(ref _failed);
    public int Confirmed => Volatile.Read(ref _confirmed);

    // V14 的四个站端与协调器共用一个 Linux 内核时钟。UTC 只用于按日期入账，以及与数据库核对。
    // 同一个时钟域内以单调时间计算延迟和区间交叠。换成多台物理机须改用各机校准后的时基。
    public static long NowUs => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()).Ticks / 10;
    public long TargetUs => targetUs;
    long _drift, _lastUtc;
    int _retries;
    public void Retry() => Interlocked.Increment(ref _retries);
    static void KeepMax(ref long slot, long value)
    {
        long old;
        while ((old=Interlocked.Read(ref slot))<value && Interlocked.CompareExchange(ref slot,value,old)!=old) { }
    }
    long Sample(bool receipt = false)
    {
        long before = NowUs;
        long utc = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10 - Started * 1000;
        long after = NowUs;
        long mono = before - TargetUs;
        if (after-before < 1000) KeepMax(ref _drift, Math.Abs(utc-mono));
        if (receipt) KeepMax(ref _lastUtc, utc);
        return Math.Max(1, mono);
    }
    int Slot(int station) => station - Wire.FirstStation(fleet);

    public void Launched(int station)
    {
        Volatile.Write(ref _begin[Slot(station)], Sample());
        Interlocked.Increment(ref _attempts);
    }
    public void PublishedResult(int station, bool success)
    {
        Volatile.Write(ref _end[Slot(station)], Sample());
        if (success) Interlocked.Increment(ref _success);
        else Interlocked.Increment(ref _failed);
    }
    public void Reply(int station)
    {
        if (Interlocked.CompareExchange(ref _receipt[Slot(station)], Sample(true), 0L) == 0)
            Interlocked.Increment(ref _confirmed);
    }
    public TraceSet Samples() => new(Id, Started, _begin, _end, _receipt, Interlocked.Read(ref _drift), Interlocked.Read(ref _lastUtc), Volatile.Read(ref _retries));

    /// <summary>合并四台模拟器的原始样本，按首发区间交叠计算并发峰值。各进程局部峰值的和会高估并发。</summary>
    public static RunInfo Merge(TraceSet[] samples, NodeReport[] nodes)
    {
        var first = samples[0];
        var starts = samples.SelectMany(x => x.Begin).Where(t => t > 0).Order().ToArray();
        var stops = samples.SelectMany(x => x.End).Where(t => t > 0).Order().ToArray();
        var replies = samples.SelectMany(x => x.Receipt).Where(t => t > 0).Order().ToArray();
        var leading = samples.Select(x => x.Begin.Where(t => t > 0).DefaultIfEmpty().Min()).ToArray();
        int peak = 0, ended = 0;
        for (int i = 0; i < starts.Length; i++)
        {
            while (ended < stops.Length && stops[ended] <= starts[i]) ended++;
            peak = Math.Max(peak, i + 1 - ended);
        }
        static double Ms(long us) => Math.Round(us / 1000d, 2);
        double P(double p) => replies.Length > 0 ? Ms(replies[(int)Math.Ceiling(p * replies.Length) - 1]) : 0;
        var begin = starts.FirstOrDefault();
        var last = starts.LastOrDefault();
        return new(first.Run, first.Started, starts.Length, nodes.Sum(n => n.Published), replies.Length,
            nodes.Sum(n => n.Errors), peak, Ms(last), Ms(stops.LastOrDefault()), P(1), P(.50), P(.95), P(.99),
            Ms(begin), Ms(leading.Max() - leading.Min()), Ms(last - begin), Ms(samples.Max(t => t.ClockDriftUs)),
            Ms(samples.Max(t => t.LastUtcUs)), samples.Sum(t => t.Retries));
    }
}
