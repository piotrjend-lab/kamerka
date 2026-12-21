using System.IO.Compression;
using System.Text;

namespace DnsMonitor.Shared;

/// <summary>
/// Binarny format paczek zdarzeń (gzip). Wspólny dla bufora dyskowego kolektora i transmisji.
/// </summary>
public static class BatchCodec
{
    private const uint Magic = 0x31424D44; // "DMB1"
    public const int MaxEventsPerBatch = 20_000;
    public const int MaxStringBytes = 1024;

    public static void WriteEvent(BinaryWriter w, DnsEvent e)
    {
        w.Write(e.Seq);
        w.Write(e.TimestampMs);
        w.Write(e.QType);
        w.Write(e.RCode);
        w.Write((byte)e.Flags);
        w.Write(Limit(e.ClientIp));
        w.Write(Limit(e.QName));
        w.Write(Limit(e.ServerIp));
    }

    public static DnsEvent ReadEvent(BinaryReader r) => new()
    {
        Seq = r.ReadInt64(),
        TimestampMs = r.ReadInt64(),
        QType = r.ReadUInt16(),
        RCode = r.ReadInt16(),
        Flags = (DnsEventFlags)r.ReadByte(),
        ClientIp = r.ReadString(),
        QName = r.ReadString(),
        ServerIp = r.ReadString(),
    };

    private static string Limit(string? s)
    {
        s ??= "";
        return s.Length > 512 ? s[..512] : s;
    }

    public static byte[] Encode(EventBatch batch)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(gz, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(batch.CollectorId.ToByteArray());
            w.Write(batch.StreamId.ToByteArray());
            w.Write(Limit(batch.HostName));
            w.Write(Limit(batch.AgentVersion));
            w.Write(batch.SpoolBytes);
            w.Write(batch.SpoolPendingEvents);
            w.Write(batch.EtwEventsLost);
            w.Write(batch.Events.Count);
            foreach (var e in batch.Events) WriteEvent(w, e);
            w.Write(batch.Losses.Count);
            foreach (var l in batch.Losses)
            {
                w.Write(l.FromSeq);
                w.Write(l.ToSeq);
                w.Write(l.Count);
                w.Write(l.FromTimestampMs);
                w.Write(l.ToTimestampMs);
                w.Write(Limit(l.Reason));
            }
        }
        return ms.ToArray();
    }

    /// <exception cref="InvalidDataException">Gdy dane są uszkodzone lub przekraczają limity.</exception>
    public static EventBatch Decode(Stream compressed, long maxDecompressedBytes = 64L * 1024 * 1024)
    {
        try
        {
            using var gz = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
            using var limited = new LimitedReadStream(gz, maxDecompressedBytes);
            using var r = new BinaryReader(limited, Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic) throw new InvalidDataException("Nieprawidłowy nagłówek paczki.");
            var batch = new EventBatch
            {
                CollectorId = new Guid(r.ReadBytes(16)),
                StreamId = new Guid(r.ReadBytes(16)),
                HostName = r.ReadString(),
                AgentVersion = r.ReadString(),
                SpoolBytes = r.ReadInt64(),
                SpoolPendingEvents = r.ReadInt64(),
                EtwEventsLost = r.ReadInt64(),
            };
            int n = r.ReadInt32();
            if (n < 0 || n > MaxEventsPerBatch) throw new InvalidDataException("Nieprawidłowa liczba zdarzeń w paczce.");
            batch.Events.Capacity = n;
            for (int i = 0; i < n; i++) batch.Events.Add(ReadEvent(r));
            int ln = r.ReadInt32();
            if (ln < 0 || ln > 10_000) throw new InvalidDataException("Nieprawidłowa liczba powiadomień o utracie danych.");
            for (int i = 0; i < ln; i++)
            {
                batch.Losses.Add(new LossNotice
                {
                    FromSeq = r.ReadInt64(),
                    ToSeq = r.ReadInt64(),
                    Count = r.ReadInt64(),
                    FromTimestampMs = r.ReadInt64(),
                    ToTimestampMs = r.ReadInt64(),
                    Reason = r.ReadString(),
                });
            }
            return batch;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Paczka jest niekompletna.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Paczka jest uszkodzona.", ex);
        }
    }

    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            _read += n;
            if (_read > limit) throw new InvalidDataException("Paczka przekracza dozwolony rozmiar.");
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
