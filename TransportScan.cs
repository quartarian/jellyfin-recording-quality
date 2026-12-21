namespace Jellyfin.Plugin.RecordingHealth;

// Incremental MPEG transport stream checker. Fed arbitrary byte chunks (e.g. while the DVR is
// still writing the file), it reports per-second packet statistics on the program's own clock.
// Jellyfin-independent so it can be unit tested with synthetic streams.

/// <summary>Packet statistics for one second of broadcast time.</summary>
public sealed class TransportSecond
{
    public long Packets { get; set; }
    public long Tei { get; set; }
    public long Continuity { get; set; }
    public long SyncLosses { get; set; }
}

/// <summary>A forward jump in the program clock: broadcast time missing from the file.</summary>
public sealed record TransportGap(long Second, double Seconds);

public sealed class TransportScanner
{
    public const int PacketSize = 188;
    private const byte Sync = 0x47;
    private const double ClockHz = 27_000_000.0;
    private const long PcrWrap = (1L << 33) * 300;

    // Unconsumed bytes carried between chunks (a partial packet or a resync window).
    private byte[] _buffer = new byte[1 << 16];
    private int _length;

    private readonly Dictionary<int, int> _lastCc = new();
    private readonly HashSet<int> _duplicateSeen = new();
    private readonly HashSet<int> _pmtPids = new();
    private readonly HashSet<int> _streamPids = new();
    private int _pcrPid = -1;

    private long? _firstPcr;          // start of the current clock segment
    private long? _lastPcr;
    private double _segmentOffset;    // seconds accumulated from earlier clock segments
    private long _segmentTicks;       // 27 MHz ticks elapsed in the current segment (exact)
    private double _currentSecond;    // last known position on the media timeline
    private double _typicalSpacing = 0.04;
    private bool _synced;

    /// <summary>Statistics per media second; the caller drains and persists them periodically.</summary>
    public SortedDictionary<long, TransportSecond> Seconds { get; } = new();

    public List<TransportGap> Gaps { get; } = new();

    public long Bytes { get; private set; }

    public long PacketCount { get; private set; }

    public long TeiTotal { get; private set; }

    public long ContinuityTotal { get; private set; }

    public long SyncLossTotal { get; private set; }

    public int ClockResets { get; private set; }

    /// <summary>True once the stream has proven to be a transport stream.</summary>
    public bool Recognized => _synced && PacketCount >= 8;

    /// <summary>Media time (seconds) of the most recent packet.</summary>
    public double Position => _currentSecond;

    public void Feed(ReadOnlySpan<byte> data)
    {
        Bytes += data.Length;
        if (_length + data.Length > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + data.Length));
        data.CopyTo(_buffer.AsSpan(_length));
        _length += data.Length;
        var used = Consume(_buffer.AsSpan(0, _length));
        _buffer.AsSpan(used, _length - used).CopyTo(_buffer);
        _length -= used;
    }

    // Returns bytes consumed. Locks onto the stream only when two consecutive packets start with
    // the sync byte; stops early when more data is needed to decide.
    private int Consume(ReadOnlySpan<byte> buffer)
    {
        var offset = 0;
        while (buffer.Length - offset >= PacketSize)
        {
            if (_synced)
            {
                if (buffer[offset] == Sync)
                {
                    Packet(buffer.Slice(offset, PacketSize));
                    offset += PacketSize;
                    continue;
                }

                _synced = false;
                SyncLossTotal++;
                Bucket().SyncLosses++;
            }

            if (buffer.Length - offset < PacketSize * 2) break;
            if (buffer[offset] == Sync && buffer[offset + PacketSize] == Sync)
            {
                _synced = true;
                continue;
            }

            offset++;
        }

        return offset;
    }

    private TransportSecond Bucket()
    {
        var key = (long)Math.Floor(Math.Max(0, _currentSecond));
        if (!Seconds.TryGetValue(key, out var bucket)) Seconds[key] = bucket = new TransportSecond();
        return bucket;
    }

    private void Packet(ReadOnlySpan<byte> p)
    {
        PacketCount++;
        var tei = (p[1] & 0x80) != 0;
        var start = (p[1] & 0x40) != 0;
        var pid = ((p[1] & 0x1F) << 8) | p[2];
        var control = (p[3] >> 4) & 0x3;
        var cc = p[3] & 0x0F;
        var hasPayload = (control & 0x1) != 0;
        var hasAdaptation = (control & 0x2) != 0;
        var discontinuity = false;
        var payloadStart = 4;

        if (hasAdaptation && !tei)
        {
            var length = p[4];
            payloadStart = 5 + length;
            if (length > 0 && length <= 183)
            {
                discontinuity = (p[5] & 0x80) != 0;
                if ((p[5] & 0x10) != 0 && length >= 7 && pid == _pcrPid) Clock(p.Slice(6, 6), discontinuity);
            }
        }

        var bucket = Bucket();
        bucket.Packets++;
        if (tei)
        {
            // The tuner flagged this packet as uncorrectable; its header can't be trusted.
            TeiTotal++;
            bucket.Tei++;
            return;
        }

        if (pid == 0x1FFF) return;
        if (pid == 0 && start && hasPayload && payloadStart < PacketSize) Pat(p[payloadStart..]);
        else if (_pmtPids.Contains(pid) && start && hasPayload && payloadStart < PacketSize) Pmt(p[payloadStart..]);

        if (!_streamPids.Contains(pid)) return;
        if (_lastCc.TryGetValue(pid, out var last) && !discontinuity)
        {
            var expected = hasPayload ? (last + 1) & 0xF : last;
            if (cc != expected)
            {
                // One repeated packet with the same counter is legal.
                if (hasPayload && cc == last && _duplicateSeen.Add(pid)) return;
                ContinuityTotal++;
                bucket.Continuity++;
            }
        }

        if (cc != last || !hasPayload) _duplicateSeen.Remove(pid);
        _lastCc[pid] = cc;
    }

    private void Clock(ReadOnlySpan<byte> pcr, bool discontinuity)
    {
        long baseValue = ((long)pcr[0] << 25) | ((long)pcr[1] << 17) | ((long)pcr[2] << 9) | ((long)pcr[3] << 1) | ((long)pcr[4] >> 7);
        long extension = ((pcr[4] & 0x1L) << 8) | pcr[5];
        var value = baseValue * 300 + extension;

        if (_firstPcr is null || _lastPcr is null)
        {
            _firstPcr = _lastPcr = value;
            _segmentTicks = 0;
            _currentSecond = _segmentOffset;
            return;
        }

        var delta = value - _lastPcr.Value;
        if (delta < -PcrWrap / 2) delta += PcrWrap; // 26.5-hour wrap
        var seconds = delta / ClockHz;

        if (discontinuity || seconds < 0 || seconds > 3600)
        {
            // Announced discontinuity or a clock reset: start a new segment after the last position.
            ClockResets++;
            _segmentOffset = Math.Floor(_currentSecond) + 1;
            _firstPcr = _lastPcr = value;
            _segmentTicks = 0;
            _currentSecond = _segmentOffset;
            return;
        }

        if (seconds > 1 && seconds > 4 * _typicalSpacing)
        {
            Gaps.Add(new TransportGap((long)Math.Floor(_currentSecond), Math.Round(seconds, 3)));
        }
        else if (seconds > 0)
        {
            _typicalSpacing = (_typicalSpacing * 15 + seconds) / 16;
        }

        _lastPcr = value;
        _segmentTicks += delta;
        _currentSecond = _segmentOffset + _segmentTicks / ClockHz;
    }

    private void Pat(ReadOnlySpan<byte> payload)
    {
        if (!Section(payload, 0x00, out var body)) return;
        for (var i = 0; i + 4 <= body.Length; i += 4)
        {
            var program = (body[i] << 8) | body[i + 1];
            var pid = ((body[i + 2] & 0x1F) << 8) | body[i + 3];
            if (program != 0) _pmtPids.Add(pid);
        }
    }

    private void Pmt(ReadOnlySpan<byte> payload)
    {
        if (!Section(payload, 0x02, out var body) || body.Length < 4) return;
        _pcrPid = ((body[0] & 0x1F) << 8) | body[1];
        var infoLength = ((body[2] & 0x0F) << 8) | body[3];
        var i = 4 + infoLength;
        while (i + 5 <= body.Length)
        {
            var pid = ((body[i + 1] & 0x1F) << 8) | body[i + 2];
            var esInfo = ((body[i + 3] & 0x0F) << 8) | body[i + 4];
            _streamPids.Add(pid);
            i += 5 + esInfo;
        }
    }

    // Returns the section body after the 8-byte long header, excluding CRC.
    private static bool Section(ReadOnlySpan<byte> payload, byte table, out ReadOnlySpan<byte> body)
    {
        body = default;
        if (payload.Length < 1) return false;
        var pointer = payload[0];
        if (1 + pointer + 8 > payload.Length) return false;
        var section = payload[(1 + pointer)..];
        if (section[0] != table) return false;
        var length = ((section[1] & 0x0F) << 8) | section[2];
        var end = Math.Min(section.Length, 3 + length) - 4;
        if (end <= 8) return false;
        body = section[8..end];
        return true;
    }
}
