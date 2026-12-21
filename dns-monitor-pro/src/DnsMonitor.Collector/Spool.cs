using System.Text;
using System.Text.Json;
using DnsMonitor.Shared;

namespace DnsMonitor.Collector;

/// <summary>
/// Trwały bufor dyskowy kolektora: pliki segmentów „tylko dopisywanie” z sumą kontrolną każdego rekordu.
/// Zdarzenia dostają tu monotoniczny numer sekwencyjny. Segment jest usuwany dopiero po potwierdzeniu
/// przez odbiornik. Po przekroczeniu limitu rozmiaru usuwane są najstarsze segmenty, a utrata jest
/// rejestrowana jako <see cref="LossNotice"/> i zgłaszana odbiornikowi.
/// </summary>
public sealed class Spool : IDisposable
{
    private static readonly byte[] SegmentMagic = "DMSP1"u8.ToArray();
    private const int HeaderSize = 5 + 16 + 8;
    private const int MaxRecordSize = 8 * 1024;

    private sealed class Segment
    {
        public required string Path;
        public long FirstSeq;
        public long LastSeq;      // FirstSeq - 1 gdy pusty
        public long Bytes;        // długość poprawnych danych łącznie z nagłówkiem
        public long MinTs = long.MaxValue;
        public long MaxTs;
        public long Count => LastSeq - FirstSeq + 1;
    }

    private sealed class State
    {
        public Guid StreamId { get; set; }
        public long AckedSeq { get; set; }
    }

    private readonly object _lock = new();
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly int _segmentBytes;
    private readonly List<Segment> _segments = new();
    private readonly List<LossNotice> _losses = new();
    private FileStream? _writer;
    private State _state = new();
    private long _lastSeq;
    private long _totalBytes;
    private bool _dirtySinceSync;

    // Pozycja odczytu tuż za ostatnio przeczytaną paczką: pozwala kontynuować bez ponownego skanowania.
    private (long SegFirstSeq, long Offset, long LastReadSeq) _readEnd;
    private (long SegFirstSeq, long Offset, long AckedSeq) _ackCursor;

    public Guid StreamId { get { lock (_lock) return _state.StreamId; } }
    public long LastSeq { get { lock (_lock) return _lastSeq; } }
    public long AckedSeq { get { lock (_lock) return _state.AckedSeq; } }
    public long TotalBytes { get { lock (_lock) return _totalBytes; } }
    public long PendingEvents { get { lock (_lock) return Math.Max(0, _lastSeq - _state.AckedSeq); } }

    public Spool(string directory, long maxBytes, int segmentBytes)
    {
        _dir = directory;
        _maxBytes = Math.Max(maxBytes, 1024 * 1024);
        _segmentBytes = (int)Math.Clamp(segmentBytes, 64 * 1024, Math.Max(64 * 1024, _maxBytes / 4));
        Directory.CreateDirectory(_dir);
        Recover();
    }

    private string StatePath => Path.Combine(_dir, "spool.json");
    private string LossPath => Path.Combine(_dir, "loss.json");

    private void Recover()
    {
        State? state = null;
        try
        {
            if (File.Exists(StatePath)) state = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
        }
        catch (Exception ex) when (ex is JsonException or IOException) { state = null; }

        try
        {
            if (File.Exists(LossPath))
                _losses.AddRange(JsonSerializer.Deserialize<List<LossNotice>>(File.ReadAllText(LossPath)) ?? new());
        }
        catch (Exception ex) when (ex is JsonException or IOException) { /* utracone powiadomienia nie blokują startu */ }

        Guid? streamFromSegments = null;
        foreach (var file in Directory.GetFiles(_dir, "seg-*.dat").OrderBy(f => f, StringComparer.Ordinal))
        {
            var seg = ScanSegment(file, out Guid streamId);
            if (seg == null)
            {
                TryDelete(file);
                continue;
            }
            streamFromSegments ??= streamId;
            if (streamId != streamFromSegments)
            {
                TryDelete(file);
                continue;
            }
            _segments.Add(seg);
            _totalBytes += seg.Bytes;
        }

        if (state != null && state.StreamId != Guid.Empty && (streamFromSegments == null || streamFromSegments == state.StreamId))
        {
            _state = state;
        }
        else if (streamFromSegments != null)
        {
            // Plik stanu utracony: wysyłamy wszystko od początku — odbiornik odrzuci duplikaty po numerach sekwencyjnych.
            _state = new State { StreamId = streamFromSegments.Value, AckedSeq = _segments[0].FirstSeq - 1 };
        }
        else
        {
            _state = new State { StreamId = Guid.NewGuid(), AckedSeq = 0 };
        }

        _lastSeq = _segments.Count > 0 ? Math.Max(_segments[^1].LastSeq, _state.AckedSeq) : _state.AckedSeq;
        if (_state.AckedSeq > _lastSeq) _state.AckedSeq = _lastSeq;
        SaveState();
    }

    /// <summary>Czyta segment do pierwszego uszkodzonego rekordu i obcina plik w tym miejscu.</summary>
    private static Segment? ScanSegment(string path, out Guid streamId)
    {
        streamId = Guid.Empty;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var header = new byte[HeaderSize];
            if (fs.Read(header, 0, HeaderSize) != HeaderSize || !header.AsSpan(0, 5).SequenceEqual(SegmentMagic)) return null;
            streamId = new Guid(header.AsSpan(5, 16));
            long firstSeq = BitConverter.ToInt64(header, 21);
            var seg = new Segment { Path = path, FirstSeq = firstSeq, LastSeq = firstSeq - 1, Bytes = HeaderSize };
            var buf = new byte[MaxRecordSize];
            var lenBuf = new byte[4];
            while (true)
            {
                if (fs.Read(lenBuf, 0, 4) != 4) break;
                int len = BitConverter.ToInt32(lenBuf, 0);
                if (len <= 0 || len > MaxRecordSize) break;
                if (ReadFully(fs, buf, len) != len) break;
                if (fs.Read(lenBuf, 0, 4) != 4) break;
                if (BitConverter.ToUInt32(lenBuf, 0) != Checksum(buf.AsSpan(0, len))) break;
                long seq = BitConverter.ToInt64(buf, 0);
                long ts = BitConverter.ToInt64(buf, 8);
                if (seq != seg.LastSeq + 1) break;
                seg.LastSeq = seq;
                seg.MinTs = Math.Min(seg.MinTs, ts);
                seg.MaxTs = Math.Max(seg.MaxTs, ts);
                seg.Bytes += 8 + len;
            }
            if (fs.Length != seg.Bytes) fs.SetLength(seg.Bytes);
            return seg;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int ReadFully(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint h = 2166136261;
        foreach (byte b in data) { h ^= b; h *= 16777619; }
        return h;
    }

    private void SaveState()
    {
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
        File.Move(tmp, StatePath, overwrite: true);
    }

    private void SaveLosses()
    {
        var tmp = LossPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_losses));
        File.Move(tmp, LossPath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Dopisuje zdarzenia, nadając im kolejne numery sekwencyjne.</summary>
    public void Append(IReadOnlyList<DnsEvent> events)
    {
        if (events.Count == 0) return;
        lock (_lock)
        {
            using var ms = new MemoryStream(256);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            Span<byte> frame = stackalloc byte[4];
            foreach (var e in events)
            {
                var seg = _segments.Count > 0 ? _segments[^1] : null;
                if (_writer == null || seg == null || seg.Bytes >= _segmentBytes)
                    seg = StartSegment();

                e.Seq = ++_lastSeq;
                ms.SetLength(0);
                BatchCodec.WriteEvent(bw, e);
                bw.Flush();
                int len = (int)ms.Length;
                if (len > MaxRecordSize)
                {
                    // Nie powinno się zdarzyć (nazwy są przycinane); pomijamy rekord, zachowując ciągłość numeracji.
                    e.QName = e.QName[..Math.Min(e.QName.Length, 255)];
                    ms.SetLength(0);
                    BatchCodec.WriteEvent(bw, e);
                    bw.Flush();
                    len = (int)ms.Length;
                }
                var payload = ms.GetBuffer().AsSpan(0, len);
                BitConverter.TryWriteBytes(frame, len);
                _writer!.Write(frame);
                _writer.Write(payload);
                BitConverter.TryWriteBytes(frame, Checksum(payload));
                _writer.Write(frame);

                seg.LastSeq = e.Seq;
                seg.Bytes += 8 + len;
                seg.MinTs = Math.Min(seg.MinTs, e.TimestampMs);
                seg.MaxTs = Math.Max(seg.MaxTs, e.TimestampMs);
                _totalBytes += 8 + len;
            }
            _writer!.Flush();
            _dirtySinceSync = true;
            EnforceLimit();
        }
    }

    private Segment StartSegment()
    {
        if (_writer != null)
        {
            _writer.Flush(true);
            _writer.Dispose();
            _writer = null;
        }
        long first = _lastSeq + 1;
        var seg = new Segment
        {
            Path = Path.Combine(_dir, $"seg-{first:D20}.dat"),
            FirstSeq = first,
            LastSeq = first - 1,
            Bytes = HeaderSize,
        };
        _writer = new FileStream(seg.Path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024);
        _writer.Write(SegmentMagic);
        _writer.Write(_state.StreamId.ToByteArray());
        _writer.Write(BitConverter.GetBytes(first));
        _segments.Add(seg);
        _totalBytes += HeaderSize;
        return seg;
    }

    private void EnforceLimit()
    {
        bool lost = false;
        while (_totalBytes > _maxBytes && _segments.Count > 1)
        {
            var seg = _segments[0];
            long from = Math.Max(seg.FirstSeq, _state.AckedSeq + 1);
            if (seg.LastSeq >= from)
            {
                AddLossLocked(new LossNotice
                {
                    FromSeq = from,
                    ToSeq = seg.LastSeq,
                    Count = seg.LastSeq - from + 1,
                    FromTimestampMs = seg.MinTs == long.MaxValue ? 0 : seg.MinTs,
                    ToTimestampMs = seg.MaxTs,
                    Reason = "spool-overflow",
                });
                _state.AckedSeq = seg.LastSeq;
                lost = true;
            }
            _segments.RemoveAt(0);
            _totalBytes -= seg.Bytes;
            TryDelete(seg.Path);
        }
        if (lost)
        {
            _ackCursor = default;
            _readEnd = default;
            SaveState();
            SaveLosses();
        }
    }

    private void AddLossLocked(LossNotice n)
    {
        var last = _losses.Count > 0 ? _losses[^1] : null;
        if (last != null && last.Reason == n.Reason && last.ToSeq + 1 == n.FromSeq && n.Reason == "spool-overflow")
        {
            // Scalanie zmienia treść powiadomienia, więc tworzymy nowy obiekt (stary mógł już zostać wysłany).
            _losses[^1] = new LossNotice
            {
                FromSeq = last.FromSeq, ToSeq = n.ToSeq, Count = last.Count + n.Count,
                FromTimestampMs = Math.Min(last.FromTimestampMs, n.FromTimestampMs),
                ToTimestampMs = Math.Max(last.ToTimestampMs, n.ToTimestampMs), Reason = n.Reason,
            };
        }
        else
        {
            _losses.Add(n);
        }
        if (_losses.Count > 5000) _losses.RemoveRange(0, _losses.Count - 5000);
    }

    /// <summary>Rejestruje utratę danych wykrytą poza buforem (np. zgubione zdarzenia ETW).</summary>
    public void AddLoss(string reason, long count, long timestampMs)
    {
        lock (_lock)
        {
            AddLossLocked(new LossNotice
            {
                FromSeq = _lastSeq + 1, ToSeq = _lastSeq, Count = count,
                FromTimestampMs = timestampMs, ToTimestampMs = timestampMs, Reason = reason,
            });
            SaveLosses();
        }
    }

    public List<LossNotice> PendingLosses()
    {
        lock (_lock) return _losses.ToList();
    }

    /// <summary>Usuwa powiadomienia potwierdzone przez odbiornik (te same obiekty, które zwróciło PendingLosses).</summary>
    public void AckLosses(IReadOnlyCollection<LossNotice> sent)
    {
        if (sent.Count == 0) return;
        lock (_lock)
        {
            int before = _losses.Count;
            _losses.RemoveAll(l => sent.Any(s => ReferenceEquals(s, l)));
            if (_losses.Count != before) SaveLosses();
        }
    }

    /// <summary>Zwraca do <paramref name="max"/> niepotwierdzonych zdarzeń w kolejności numerów sekwencyjnych.</summary>
    public List<DnsEvent> ReadBatch(int max)
    {
        lock (_lock)
        {
            var result = new List<DnsEvent>(Math.Min(max, 4096));
            long target = _state.AckedSeq + 1;
            if (target > _lastSeq) return result;

            int segIndex;
            long offset;
            if (_ackCursor.AckedSeq == _state.AckedSeq && _ackCursor.Offset > 0
                && (segIndex = _segments.FindIndex(s => s.FirstSeq == _ackCursor.SegFirstSeq)) >= 0)
            {
                offset = _ackCursor.Offset;
            }
            else
            {
                segIndex = _segments.FindLastIndex(s => s.FirstSeq <= target);
                if (segIndex < 0) segIndex = 0;
                offset = HeaderSize;
            }

            var buf = new byte[MaxRecordSize];
            var lenBuf = new byte[4];
            long lastRead = _state.AckedSeq;
            long endSegFirst = 0, endOffset = 0;
            for (; segIndex < _segments.Count && result.Count < max; segIndex++, offset = HeaderSize)
            {
                var seg = _segments[segIndex];
                if (seg.LastSeq < target) continue;
                using var fs = new FileStream(seg.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
                fs.Position = offset;
                while (fs.Position < seg.Bytes && result.Count < max)
                {
                    if (fs.Read(lenBuf, 0, 4) != 4) break;
                    int len = BitConverter.ToInt32(lenBuf, 0);
                    if (len <= 0 || len > MaxRecordSize || ReadFully(fs, buf, len) != len) break;
                    if (fs.Read(lenBuf, 0, 4) != 4) break;
                    if (BitConverter.ToUInt32(lenBuf, 0) != Checksum(buf.AsSpan(0, len))) break;
                    long seq = BitConverter.ToInt64(buf, 0);
                    if (seq >= target)
                    {
                        using var ms = new MemoryStream(buf, 0, len, writable: false);
                        using var br = new BinaryReader(ms, Encoding.UTF8);
                        result.Add(BatchCodec.ReadEvent(br));
                        lastRead = seq;
                    }
                    endSegFirst = seg.FirstSeq;
                    endOffset = fs.Position;
                }
            }
            _readEnd = (endSegFirst, endOffset, lastRead);
            return result;
        }
    }

    /// <summary>Potwierdza trwały zapis po stronie odbiornika; zwalnia w pełni potwierdzone segmenty.</summary>
    public void Ack(long seq)
    {
        lock (_lock)
        {
            if (seq <= _state.AckedSeq) return;
            if (seq > _lastSeq) seq = _lastSeq;
            _state.AckedSeq = seq;
            _ackCursor = _readEnd.LastReadSeq == seq ? (_readEnd.SegFirstSeq, _readEnd.Offset, seq) : default;

            while (_segments.Count > 1 && _segments[0].LastSeq <= seq)
            {
                var seg = _segments[0];
                _segments.RemoveAt(0);
                _totalBytes -= seg.Bytes;
                TryDelete(seg.Path);
            }
            // Ostatni (aktywny) segment zwalniamy dopiero, gdy jest w całości potwierdzony i wystarczająco duży.
            if (_segments.Count == 1 && _segments[0].LastSeq <= seq && _segments[0].Bytes >= _segmentBytes / 2)
            {
                var seg = _segments[0];
                _writer?.Dispose();
                _writer = null;
                _segments.Clear();
                _totalBytes -= seg.Bytes;
                TryDelete(seg.Path);
                _ackCursor = default;
            }
            SaveState();
        }
    }

    /// <summary>Wymusza zapis na nośnik (ograniczenie strat przy awarii zasilania serwera).</summary>
    public void Sync()
    {
        lock (_lock)
        {
            if (!_dirtySinceSync || _writer == null) return;
            _writer.Flush(true);
            _dirtySinceSync = false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _writer?.Flush(true); } catch (IOException) { }
            _writer?.Dispose();
            _writer = null;
            try { SaveState(); } catch (IOException) { }
        }
    }
}
