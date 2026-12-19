using DnsMonitor.Shared;
using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

/// <summary>Zdarzenie po zapisie — przekazywane do silnika alertów bez ponownego czytania bazy.</summary>
public readonly record struct IngestedEvent(
    long TimestampMs, long IpId, string ClientIp, string Domain, ushort QType, short RCode, DnsEventFlags Flags, bool NewDomain);

public sealed class IngestResult
{
    public long AckSeq { get; init; }
    public int Stored { get; init; }
    public int Duplicates { get; init; }
    public List<IngestedEvent> Events { get; init; } = new();
    public HashSet<long> ClientIpIds { get; init; } = new();
}

/// <summary>
/// Jedyny zapisujący do bazy. Wszystkie modyfikacje przechodzą przez jedno połączenie pod blokadą,
/// każda paczka jest zapisywana w jednej transakcji razem ze znacznikiem postępu strumienia.
/// </summary>
public sealed class EventStore : IDisposable
{
    private const int MaxCachedDomains = 300_000;
    private readonly SqliteConnection _conn;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _domainCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _ipCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(long Collector, Guid Stream), (long Id, long LastSeq)> _streams = new();
    private readonly Dictionary<long, (long ComputerId, long ValidFrom)> _assignments = new();

    public string DatabasePath { get; }

    public EventStore(string databasePath)
    {
        DatabasePath = databasePath;
        _conn = Database.OpenWrite(databasePath);
        LoadAssignments();
    }

    private void LoadAssignments()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT ip_id, computer_id, valid_from FROM ip_assignments WHERE valid_to IS NULL AND confirmed=1 AND computer_id IS NOT NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read()) _assignments[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
    }

    /// <summary>Wykonuje dowolną modyfikację w transakcji, pod tą samą blokadą co zapis zdarzeń.</summary>
    public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        lock (_lock)
        {
            using var tx = _conn.BeginTransaction();
            try
            {
                var result = action(_conn, tx);
                tx.Commit();
                return result;
            }
            catch
            {
                try { tx.Rollback(); } catch { /* połączenie mogło zostać zerwane */ }
                throw;
            }
        }
    }

    public void Write(Action<SqliteConnection, SqliteTransaction> action) =>
        Write<object?>((c, t) => { action(c, t); return null; });

    /// <summary>Operacja poza transakcją (np. PRAGMA incremental_vacuum, wal_checkpoint).</summary>
    public void Maintenance(Action<SqliteConnection> action)
    {
        lock (_lock) action(_conn);
    }

    public void SetAssignment(long ipId, long computerId, long validFromMs)
    {
        lock (_lock) _assignments[ipId] = (computerId, validFromMs);
    }

    public void ClearAssignment(long ipId)
    {
        lock (_lock) _assignments.Remove(ipId);
    }

    public void ClearDomainCache()
    {
        lock (_lock) _domainCache.Clear();
    }

    public IngestResult Ingest(long collectorId, EventBatch batch, string? remoteIp, long nowMs)
    {
        lock (_lock)
        {
            var addedDomains = new List<string>();
            var addedIps = new List<string>();
            var streamKey = (collectorId, batch.StreamId);
            bool streamWasCached = _streams.ContainsKey(streamKey);
            using var tx = _conn.BeginTransaction();
            try
            {
                var stream = GetOrCreateStream(streamKey, nowMs, tx);
                long watermark = stream.LastSeq;
                int duplicates = 0;
                var stored = new List<IngestedEvent>(batch.Events.Count);
                var clientIds = new HashSet<long>();

                var minuteAgg = new Dictionary<long, (long Total, long Errors)>();
                var clientAgg = new Dictionary<(long Hour, long Ip, long Computer), (long Total, long Errors)>();
                var domainAgg = new Dictionary<(long Day, long Domain), long>();

                using var insert = _conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO dns_events(ts, client_id, domain_id, qtype, rcode, flags, server_id, computer_id, stream_id, seq)
                    VALUES($ts, $client, $domain, $qtype, $rcode, $flags, $server, $computer, $stream, $seq)
                    """;
                var pTs = insert.Parameters.Add("$ts", SqliteType.Integer);
                var pClient = insert.Parameters.Add("$client", SqliteType.Integer);
                var pDomain = insert.Parameters.Add("$domain", SqliteType.Integer);
                var pQtype = insert.Parameters.Add("$qtype", SqliteType.Integer);
                var pRcode = insert.Parameters.Add("$rcode", SqliteType.Integer);
                var pFlags = insert.Parameters.Add("$flags", SqliteType.Integer);
                var pServer = insert.Parameters.Add("$server", SqliteType.Integer);
                var pComputer = insert.Parameters.Add("$computer", SqliteType.Integer);
                var pStream = insert.Parameters.Add("$stream", SqliteType.Integer);
                var pSeq = insert.Parameters.Add("$seq", SqliteType.Integer);
                pStream.Value = stream.Id;
                insert.Prepare();

                long maxFuture = nowMs + 5 * 60_000;
                foreach (var e in batch.Events)
                {
                    if (e.Seq <= watermark) { duplicates++; continue; }
                    watermark = e.Seq;

                    long ts = e.TimestampMs > maxFuture ? nowMs : e.TimestampMs;
                    string name = DnsNames.Normalize(e.QName);
                    long domainId = GetOrAddDomain(name, ts, tx, addedDomains, out bool newDomain);
                    long clientId = GetOrAddIp(e.ClientIp.Length == 0 ? "0.0.0.0" : e.ClientIp, tx, addedIps);
                    long serverId = GetOrAddIp(e.ServerIp.Length == 0 ? "0.0.0.0" : e.ServerIp, tx, addedIps);
                    long computerId = 0;
                    if (_assignments.TryGetValue(clientId, out var a) && ts >= a.ValidFrom) computerId = a.ComputerId;

                    pTs.Value = ts;
                    pClient.Value = clientId;
                    pDomain.Value = domainId;
                    pQtype.Value = (int)e.QType;
                    pRcode.Value = (int)e.RCode;
                    pFlags.Value = (int)e.Flags;
                    pServer.Value = serverId;
                    pComputer.Value = computerId == 0 ? DBNull.Value : computerId;
                    pSeq.Value = e.Seq;
                    insert.ExecuteNonQuery();

                    long err = e.RCode > 0 ? 1 : 0;
                    long minute = ts / 60_000;
                    minuteAgg[minute] = minuteAgg.TryGetValue(minute, out var m) ? (m.Total + 1, m.Errors + err) : (1, err);
                    var ck = (ts / 3_600_000, clientId, computerId);
                    clientAgg[ck] = clientAgg.TryGetValue(ck, out var c) ? (c.Total + 1, c.Errors + err) : (1, err);
                    var dk = (ts / 86_400_000, domainId);
                    domainAgg[dk] = domainAgg.TryGetValue(dk, out var d) ? d + 1 : 1;

                    clientIds.Add(clientId);
                    stored.Add(new IngestedEvent(ts, clientId, e.ClientIp, name, e.QType, e.RCode, e.Flags, newDomain));
                }

                WriteRollups(tx, minuteAgg, clientAgg, domainAgg);

                if (watermark != stream.LastSeq)
                {
                    using var up = _conn.CreateCommand();
                    up.Transaction = tx;
                    up.CommandText = "UPDATE streams SET last_seq=$s WHERE id=$id";
                    up.Parameters.AddWithValue("$s", watermark);
                    up.Parameters.AddWithValue("$id", stream.Id);
                    up.ExecuteNonQuery();
                }

                foreach (var l in batch.Losses)
                {
                    using var lc = _conn.CreateCommand();
                    lc.Transaction = tx;
                    lc.CommandText = """
                        INSERT OR IGNORE INTO data_loss(collector, stream_id, from_seq, to_seq, count, from_ts, to_ts, reason, received)
                        VALUES($c, $s, $f, $t, $n, $fts, $tts, $r, $now)
                        """;
                    lc.Parameters.AddWithValue("$c", collectorId);
                    lc.Parameters.AddWithValue("$s", stream.Id);
                    lc.Parameters.AddWithValue("$f", l.FromSeq);
                    lc.Parameters.AddWithValue("$t", l.ToSeq);
                    lc.Parameters.AddWithValue("$n", l.Count);
                    lc.Parameters.AddWithValue("$fts", l.FromTimestampMs);
                    lc.Parameters.AddWithValue("$tts", l.ToTimestampMs);
                    lc.Parameters.AddWithValue("$r", l.Reason);
                    lc.Parameters.AddWithValue("$now", nowMs);
                    lc.ExecuteNonQuery();
                }

                using (var cu = _conn.CreateCommand())
                {
                    cu.Transaction = tx;
                    cu.CommandText = """
                        UPDATE collectors SET last_seen=$now, host=$h, version=$v, remote_ip=$ip,
                            spool_bytes=$sb, spool_pending=$sp, etw_lost=$el WHERE id=$id
                        """;
                    cu.Parameters.AddWithValue("$now", nowMs);
                    cu.Parameters.AddWithValue("$h", batch.HostName);
                    cu.Parameters.AddWithValue("$v", batch.AgentVersion);
                    cu.Parameters.AddWithValue("$ip", (object?)remoteIp ?? DBNull.Value);
                    cu.Parameters.AddWithValue("$sb", batch.SpoolBytes);
                    cu.Parameters.AddWithValue("$sp", batch.SpoolPendingEvents);
                    cu.Parameters.AddWithValue("$el", batch.EtwEventsLost);
                    cu.Parameters.AddWithValue("$id", collectorId);
                    cu.ExecuteNonQuery();
                }

                tx.Commit();
                _streams[streamKey] = (stream.Id, watermark);
                if (_domainCache.Count > MaxCachedDomains) _domainCache.Clear();
                return new IngestResult
                {
                    AckSeq = watermark,
                    Stored = stored.Count,
                    Duplicates = duplicates,
                    Events = stored,
                    ClientIpIds = clientIds,
                };
            }
            catch
            {
                try { tx.Rollback(); } catch { /* ignoruj: pierwotny wyjątek jest ważniejszy */ }
                foreach (var d in addedDomains) _domainCache.Remove(d);
                foreach (var ip in addedIps) _ipCache.Remove(ip);
                if (!streamWasCached) _streams.Remove(streamKey);
                throw;
            }
        }
    }

    private (long Id, long LastSeq) GetOrCreateStream((long Collector, Guid Stream) key, long nowMs, SqliteTransaction tx)
    {
        if (_streams.TryGetValue(key, out var s)) return s;
        using var sel = _conn.CreateCommand();
        sel.Transaction = tx;
        sel.CommandText = "SELECT id, last_seq FROM streams WHERE collector=$c AND guid=$g";
        sel.Parameters.AddWithValue("$c", key.Collector);
        sel.Parameters.AddWithValue("$g", key.Stream.ToString("D"));
        using (var r = sel.ExecuteReader())
        {
            if (r.Read())
            {
                s = (r.GetInt64(0), r.GetInt64(1));
                _streams[key] = s;
                return s;
            }
        }
        using var ins = _conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO streams(collector, guid, last_seq, created) VALUES($c, $g, 0, $now); SELECT last_insert_rowid();";
        ins.Parameters.AddWithValue("$c", key.Collector);
        ins.Parameters.AddWithValue("$g", key.Stream.ToString("D"));
        ins.Parameters.AddWithValue("$now", nowMs);
        s = ((long)ins.ExecuteScalar()!, 0);
        _streams[key] = s;
        return s;
    }

    private long GetOrAddDomain(string name, long ts, SqliteTransaction tx, List<string> added, out bool isNew)
    {
        isNew = false;
        if (_domainCache.TryGetValue(name, out long id)) return id;
        using (var sel = _conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id FROM domains WHERE name=$n";
            sel.Parameters.AddWithValue("$n", name);
            var v = sel.ExecuteScalar();
            if (v != null && v is not DBNull)
            {
                id = (long)v;
                _domainCache[name] = id;
                added.Add(name);
                return id;
            }
        }
        using var ins = _conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO domains(name, first_seen) VALUES($n, $t); SELECT last_insert_rowid();";
        ins.Parameters.AddWithValue("$n", name);
        ins.Parameters.AddWithValue("$t", ts);
        id = (long)ins.ExecuteScalar()!;
        _domainCache[name] = id;
        added.Add(name);
        isNew = true;
        return id;
    }

    private long GetOrAddIp(string ip, SqliteTransaction tx, List<string> added)
    {
        if (_ipCache.TryGetValue(ip, out long id)) return id;
        using (var sel = _conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id FROM ips WHERE ip=$n";
            sel.Parameters.AddWithValue("$n", ip);
            var v = sel.ExecuteScalar();
            if (v != null && v is not DBNull)
            {
                id = (long)v;
                _ipCache[ip] = id;
                added.Add(ip);
                return id;
            }
        }
        using var ins = _conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO ips(ip) VALUES($n); SELECT last_insert_rowid();";
        ins.Parameters.AddWithValue("$n", ip);
        id = (long)ins.ExecuteScalar()!;
        _ipCache[ip] = id;
        added.Add(ip);
        return id;
    }

    private void WriteRollups(
        SqliteTransaction tx,
        Dictionary<long, (long Total, long Errors)> minuteAgg,
        Dictionary<(long Hour, long Ip, long Computer), (long Total, long Errors)> clientAgg,
        Dictionary<(long Day, long Domain), long> domainAgg)
    {
        if (minuteAgg.Count > 0)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO stats_minute(minute, total, errors) VALUES($m, $t, $e)
                ON CONFLICT(minute) DO UPDATE SET total=total+excluded.total, errors=errors+excluded.errors
                """;
            var m = cmd.Parameters.Add("$m", SqliteType.Integer);
            var t = cmd.Parameters.Add("$t", SqliteType.Integer);
            var e = cmd.Parameters.Add("$e", SqliteType.Integer);
            cmd.Prepare();
            foreach (var kv in minuteAgg)
            {
                m.Value = kv.Key; t.Value = kv.Value.Total; e.Value = kv.Value.Errors;
                cmd.ExecuteNonQuery();
            }
        }
        if (clientAgg.Count > 0)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO stats_hour_client(hour, ip_id, computer_id, total, errors) VALUES($h, $ip, $c, $t, $e)
                ON CONFLICT(hour, ip_id, computer_id) DO UPDATE SET total=total+excluded.total, errors=errors+excluded.errors
                """;
            var h = cmd.Parameters.Add("$h", SqliteType.Integer);
            var ip = cmd.Parameters.Add("$ip", SqliteType.Integer);
            var c = cmd.Parameters.Add("$c", SqliteType.Integer);
            var t = cmd.Parameters.Add("$t", SqliteType.Integer);
            var e = cmd.Parameters.Add("$e", SqliteType.Integer);
            cmd.Prepare();
            foreach (var kv in clientAgg)
            {
                h.Value = kv.Key.Hour; ip.Value = kv.Key.Ip; c.Value = kv.Key.Computer;
                t.Value = kv.Value.Total; e.Value = kv.Value.Errors;
                cmd.ExecuteNonQuery();
            }
        }
        if (domainAgg.Count > 0)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO stats_day_domain(day, domain_id, total) VALUES($d, $dom, $t)
                ON CONFLICT(day, domain_id) DO UPDATE SET total=total+excluded.total
                """;
            var d = cmd.Parameters.Add("$d", SqliteType.Integer);
            var dom = cmd.Parameters.Add("$dom", SqliteType.Integer);
            var t = cmd.Parameters.Add("$t", SqliteType.Integer);
            cmd.Prepare();
            foreach (var kv in domainAgg)
            {
                d.Value = kv.Key.Day; dom.Value = kv.Key.Domain; t.Value = kv.Value;
                cmd.ExecuteNonQuery();
            }
        }
    }

    /// <summary>Zwraca identyfikator adresu IP, tworząc wpis w słowniku w razie potrzeby.</summary>
    public long GetOrAddIp(string ip)
    {
        var added = new List<string>();
        try
        {
            return Write((_, tx) => GetOrAddIp(ip, tx, added));
        }
        catch
        {
            lock (_lock) foreach (var a in added) _ipCache.Remove(a);
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { Database.Exec(_conn, "PRAGMA wal_checkpoint(TRUNCATE);"); } catch { /* najlepszy wysiłek przy zamykaniu */ }
            _conn.Dispose();
        }
    }
}
