using DnsMonitor.Collector;
using DnsMonitor.Shared;
using Xunit;

namespace DnsMonitor.Tests;

public class CodecTests
{
    [Fact]
    public void Batch_roundtrip_preserves_all_fields()
    {
        var batch = T.Batch(Guid.NewGuid(), T.Ev(7, 1700000000123, "10.0.0.5", "www.przykład.pl", 28, 3));
        batch.CollectorId = Guid.NewGuid();
        batch.Events[0].Flags = DnsEventFlags.Tcp | DnsEventFlags.NoResponse;
        batch.Losses.Add(new LossNotice { FromSeq = 1, ToSeq = 6, Count = 6, FromTimestampMs = 5, ToTimestampMs = 9, Reason = "spool-overflow" });
        batch.SpoolBytes = 123; batch.SpoolPendingEvents = 4; batch.EtwEventsLost = 2;

        var decoded = BatchCodec.Decode(new MemoryStream(BatchCodec.Encode(batch)));

        Assert.Equal(batch.CollectorId, decoded.CollectorId);
        Assert.Equal(batch.StreamId, decoded.StreamId);
        var e = Assert.Single(decoded.Events);
        Assert.Equal((7L, 1700000000123L, "10.0.0.5", "www.przykład.pl", (ushort)28, (short)3), (e.Seq, e.TimestampMs, e.ClientIp, e.QName, e.QType, e.RCode));
        Assert.Equal(DnsEventFlags.Tcp | DnsEventFlags.NoResponse, e.Flags);
        Assert.Equal(6, Assert.Single(decoded.Losses).Count);
        Assert.Equal((123L, 4L, 2L), (decoded.SpoolBytes, decoded.SpoolPendingEvents, decoded.EtwEventsLost));
    }

    [Fact]
    public void Corrupted_or_truncated_batch_is_rejected()
    {
        var bytes = BatchCodec.Encode(T.Batch(Guid.NewGuid(), T.Ev(1, 1, "10.0.0.1", "a.pl")));
        Assert.Throws<InvalidDataException>(() => BatchCodec.Decode(new MemoryStream(bytes, 0, bytes.Length / 2)));
        Assert.Throws<InvalidDataException>(() => BatchCodec.Decode(new MemoryStream(new byte[] { 1, 2, 3, 4, 5 })));
    }

    [Theory]
    [InlineData("WWW.Example.COM.", "www.example.com")]
    [InlineData("", ".")]
    [InlineData(".", ".")]
    public void Names_are_normalized(string input, string expected) => Assert.Equal(expected, DnsNames.Normalize(input));

    [Theory]
    [InlineData("a.b.example.com", "example.com")]
    [InlineData("x.firma.com.pl", "firma.com.pl")]
    [InlineData("example.com", "example.com")]
    public void Parent_domain_heuristic(string name, string parent) => Assert.Equal(parent, DnsNames.ParentDomain(name));
}

/// <summary>Poprawność odczytu DNS: zamiana surowych zdarzeń dostawcy (256/257/258/259) na rekordy zapytań.</summary>
public class CorrelatorTests
{
    private static RawDnsEvent Raw(RawKind kind, string name, short rcode = -1, int xid = 100, string ip = "192.168.10.50") =>
        new(kind, 1000, ip, 50000, xid, name, 1, rcode, false, "192.168.10.2");

    [Fact]
    public void Query_and_response_become_one_event_with_rcode()
    {
        var c = new QueryCorrelator(3000, 100);
        var output = new List<DnsEvent>();
        c.Process(Raw(RawKind.Query, "WWW.Example.com."), 0, output);
        Assert.Empty(output);
        c.Process(Raw(RawKind.Response, "www.example.com.", 3), 10, output);

        var e = Assert.Single(output);
        Assert.Equal("www.example.com", e.QName);
        Assert.Equal("192.168.10.50", e.ClientIp);
        Assert.Equal(3, e.RCode);
        Assert.Equal(DnsEventFlags.None, e.Flags);
        Assert.Equal(0, c.PendingCount);
    }

    [Fact]
    public void Query_without_response_is_emitted_after_timeout_with_unknown_status()
    {
        var c = new QueryCorrelator(3000, 100);
        var output = new List<DnsEvent>();
        c.Process(Raw(RawKind.Query, "slow.example.com"), 0, output);
        c.Sweep(2999, output);
        Assert.Empty(output);
        c.Sweep(3000, output);
        var e = Assert.Single(output);
        Assert.Equal(-1, e.RCode);
        Assert.True(e.Flags.HasFlag(DnsEventFlags.NoResponse));
    }

    [Fact]
    public void Response_without_seen_query_still_produces_event()
    {
        var c = new QueryCorrelator(3000, 100);
        var output = new List<DnsEvent>();
        c.Process(Raw(RawKind.Response, "late.example.com", 0), 0, output);
        var e = Assert.Single(output);
        Assert.True(e.Flags.HasFlag(DnsEventFlags.ResponseOnly));
        Assert.Equal(0, e.RCode);
    }

    [Fact]
    public void Ignored_query_is_flagged()
    {
        var c = new QueryCorrelator(3000, 100);
        var output = new List<DnsEvent>();
        c.Process(Raw(RawKind.Query, "x.example.com"), 0, output);
        c.Process(Raw(RawKind.Ignored, "x.example.com"), 1, output);
        Assert.True(Assert.Single(output).Flags.HasFlag(DnsEventFlags.Ignored));
    }

    [Fact]
    public void Pending_limit_bounds_memory_without_losing_events()
    {
        var c = new QueryCorrelator(3000, 10);
        var output = new List<DnsEvent>();
        for (int i = 0; i < 25; i++) c.Process(Raw(RawKind.Query, $"h{i}.example.com", xid: i), 0, output);
        Assert.Equal(10, c.PendingCount);
        Assert.Equal(15, output.Count);
        c.Drain(output);
        Assert.Equal(25, output.Count);
    }
}

/// <summary>Buforowanie zdarzeń w kolektorze.</summary>
public class SpoolTests
{
    private static List<DnsEvent> Make(int n, int start = 0) =>
        Enumerable.Range(start, n).Select(i => T.Ev(0, 1_700_000_000_000 + i, "10.0.0.1", $"host{i}.example.com")).ToList();

    [Fact]
    public void Append_assigns_monotonic_sequence_and_read_returns_in_order()
    {
        using var dir = new TempDir();
        using var spool = new Spool(dir.Path, 10 << 20, 1 << 20);
        spool.Append(Make(500));
        spool.Append(Make(500, 500));

        var batch = spool.ReadBatch(300);
        Assert.Equal(Enumerable.Range(1, 300).Select(i => (long)i), batch.Select(e => e.Seq));
        Assert.Equal("host0.example.com", batch[0].QName);
        spool.Ack(300);
        var next = spool.ReadBatch(10_000);
        Assert.Equal(700, next.Count);
        Assert.Equal(301, next[0].Seq);
        Assert.Equal(1000, next[^1].Seq);
    }

    [Fact]
    public void Unacked_events_are_returned_again()
    {
        using var dir = new TempDir();
        using var spool = new Spool(dir.Path, 10 << 20, 1 << 20);
        spool.Append(Make(100));
        var first = spool.ReadBatch(50);
        var again = spool.ReadBatch(50);
        Assert.Equal(first.Select(e => e.Seq), again.Select(e => e.Seq));
    }

    [Fact]
    public void Survives_restart_and_continues_numbering()
    {
        using var dir = new TempDir();
        Guid stream;
        using (var spool = new Spool(dir.Path, 10 << 20, 64 * 1024))
        {
            spool.Append(Make(3000));
            spool.Ack(1200);
            stream = spool.StreamId;
        }
        using (var spool = new Spool(dir.Path, 10 << 20, 64 * 1024))
        {
            Assert.Equal(stream, spool.StreamId);
            Assert.Equal(1200, spool.AckedSeq);
            Assert.Equal(3000, spool.LastSeq);
            spool.Append(Make(10, 3000));
            var all = spool.ReadBatch(100_000);
            Assert.Equal(Enumerable.Range(1201, 1810).Select(i => (long)i), all.Select(e => e.Seq));
        }
    }

    [Fact]
    public void Torn_tail_after_crash_is_truncated()
    {
        using var dir = new TempDir();
        using (var spool = new Spool(dir.Path, 10 << 20, 1 << 20)) spool.Append(Make(100));
        var seg = Directory.GetFiles(dir.Path, "seg-*.dat").Single();
        using (var fs = new FileStream(seg, FileMode.Append)) fs.Write(new byte[] { 40, 0, 0, 0, 1, 2, 3 }); // niedokończony rekord
        using (var spool = new Spool(dir.Path, 10 << 20, 1 << 20))
        {
            Assert.Equal(100, spool.LastSeq);
            spool.Append(Make(1, 100));
            Assert.Equal(101, spool.ReadBatch(1000).Count);
        }
    }

    [Fact]
    public void Lost_state_file_resends_everything_under_same_stream()
    {
        using var dir = new TempDir();
        Guid stream;
        using (var spool = new Spool(dir.Path, 10 << 20, 1 << 20))
        {
            spool.Append(Make(50));
            spool.Ack(20);
            stream = spool.StreamId;
        }
        File.Delete(Path.Combine(dir.Path, "spool.json"));
        using (var spool = new Spool(dir.Path, 10 << 20, 1 << 20))
        {
            Assert.Equal(stream, spool.StreamId);
            Assert.Equal(50, spool.ReadBatch(1000).Count); // odbiornik odrzuci 1..20 jako duplikaty
        }
    }

    [Fact]
    public void Overflow_drops_oldest_and_reports_loss()
    {
        using var dir = new TempDir();
        using var spool = new Spool(dir.Path, maxBytes: 1 << 20, segmentBytes: 128 * 1024);
        for (int i = 0; i < 40; i++) spool.Append(Make(1000, i * 1000));

        Assert.True(spool.TotalBytes <= (1 << 20) + 200 * 1024);
        var losses = spool.PendingLosses();
        var loss = Assert.Single(losses);
        Assert.Equal("spool-overflow", loss.Reason);
        Assert.Equal(1, loss.FromSeq);
        Assert.True(loss.Count > 0);

        var remaining = spool.ReadBatch(100_000);
        Assert.Equal(loss.ToSeq + 1, remaining[0].Seq);
        Assert.Equal(40_000, remaining[^1].Seq);
        Assert.Equal(40_000, loss.Count + remaining.Count); // nic nie znika bez zgłoszenia

        spool.AckLosses(losses);
        Assert.Empty(spool.PendingLosses());
    }

    [Fact]
    public void Acked_segments_are_deleted_from_disk()
    {
        using var dir = new TempDir();
        using var spool = new Spool(dir.Path, 50 << 20, 64 * 1024);
        spool.Append(Make(20_000));
        int before = Directory.GetFiles(dir.Path, "seg-*.dat").Length;
        Assert.True(before > 5);
        spool.ReadBatch(20_000);
        spool.Ack(20_000);
        Assert.True(Directory.GetFiles(dir.Path, "seg-*.dat").Length <= 1);
        Assert.Equal(0, spool.PendingEvents);
        spool.Append(Make(5, 20_000));
        Assert.Equal(new long[] { 20001, 20002, 20003, 20004, 20005 }, spool.ReadBatch(100).Select(e => e.Seq));
    }
}
