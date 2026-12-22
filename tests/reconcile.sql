-- 只读同一快照，核对全量明细与各汇总。压测结束后运行以免看到仍在提交的批次。
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT count(*) AS ledger, count(DISTINCT id) AS unique_ids,
       (SELECT sum(n) FROM minutes) AS minute_total,
       (SELECT sum(n) FROM station_day) AS station_total,
       (SELECT sum(accepted) FROM counters) AS accepted,
       (SELECT sum(duplicates) FROM counters) AS ignored
FROM swaps;

SELECT l.id, count(s.id) AS rows, count(DISTINCT s.station_id) AS stations,
       count(DISTINCT s.id) AS unique_ids, count(DISTINCT worker) AS workers,
       count(*) FILTER(WHERE station_id%2=0) AS part0, count(*) FILTER(WHERE station_id%2=1) AS part1,
       count(*) FILTER(WHERE gateway=0) AS gate_a, count(*) FILTER(WHERE gateway=1) AS gate_b,
       (l.metrics->>'confirmed')::int AS receipts, round(extract(epoch FROM max(recorded))*1000-l.start_ms,2) AS last_write_ms
FROM launches l LEFT JOIN swaps s ON l.id=s.run_id WHERE l.start_ms>0
GROUP BY l.id,l.start_ms ORDER BY l.start_ms;

-- 两个分区分别处理偶数站和奇数站。按批次分组避免容器重建带来的名称变化。
SELECT count(*) AS mixed_partition_workers
FROM (SELECT run_id, worker FROM swaps WHERE run_id IS NOT NULL
      GROUP BY run_id,worker HAVING count(DISTINCT station_id%2)>1) t;
COMMIT;
