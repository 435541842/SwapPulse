using System.Text.Json;
using Microsoft.Data.Sqlite;

// 只由模拟器的主循环读写 SQLite。一个事务落盘整轮记录后才启动网络上报。
sealed class Outbox : IDisposable
{
    readonly SqliteConnection _db = new("Data Source=/edge/outbox.db;Pooling=false");

    /// <summary>启动时恢复尚未收到业务回执的事件，保留原 ID，交给主循环重新发送。</summary>
    public IEnumerable<Swap> Open()
    {
        _db.Open();
        using var init = _db.CreateCommand();
        // WAL 保存提交日志，FULL 要求 SQLite 在提交时同步写盘。数据库文件位于 各模拟器独立卷。
        init.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS staged(slot INTEGER PRIMARY KEY CHECK(slot=1), payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pending(id text PRIMARY KEY, payload text NOT NULL);
            """;
        init.ExecuteNonQuery();
        using var get = _db.CreateCommand();
        get.CommandText = "SELECT payload FROM pending ORDER BY rowid";
        using var r = get.ExecuteReader();
        while (r.Read()) yield return JsonSerializer.Deserialize<Swap>(r.GetString(0))!;
    }

    /// <summary>同一事务中清除已回执记录并写入本轮新记录。事务返回后才允许发送。</summary>
    public void Store(List<Swap> added, List<Guid> done, bool clearStage = false)
    {
        if (!clearStage && added.Count + done.Count == 0) return;
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        // 先删后插，允许“重复一笔”在同一轮重新放入刚刚收到回执的 ID。
        cmd.CommandText = "DELETE FROM pending WHERE id=$id";
        foreach (var key in done)
        {
            id.Value = key.ToString();
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "INSERT INTO pending(id,payload) VALUES($id,$data)";
        var data = cmd.Parameters.Add("$data", SqliteType.Text);
        foreach (var item in added)
        {
            id.Value = item.Id.ToString();
            data.Value = JsonSerializer.Serialize(item);
            cmd.ExecuteNonQuery();
        }
        if (clearStage)
        {
            cmd.CommandText = "DELETE FROM staged WHERE slot=1";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    // 预备记录独立存放，未获得全局发令决定前绝不能由普通补传扫描发送。
    public void Stage(List<Swap> rows)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO staged(slot,payload) VALUES(1,$data)";
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(rows));
        cmd.ExecuteNonQuery();
    }
    public List<Swap>? LoadStage()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT payload FROM staged WHERE slot=1";
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<List<Swap>>(json) : null;
    }
    public void Dispose() => _db.Dispose();
}
