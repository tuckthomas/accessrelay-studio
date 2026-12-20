using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using static EliteScriptStudio.RemotePlay.GStreamerNative;

namespace EliteScriptStudio.RemotePlay;

// The original stream limits and the local decoder setting are reported separately.
// Only numeric SPS fields survive the keyframe callback.
internal sealed class GStreamerH264Headers
{
    internal static string Parser(bool reserveSlot) => reserveSlot
        ? "h264parse config-interval=-1 ! video/x-h264,alignment=au,stream-format=byte-stream ! "
        : "h264parse ! video/x-h264,alignment=au ! ";

    private const int Limit = 4096;
    private const uint DeltaUnit = 1u << 13;
    internal sealed record SequenceInfo(string Description, string VideoCodec);
    private SequenceInfo? _sequence;
    private bool _unsupported;
    private volatile bool _reserved;
    internal bool Reserved => _reserved;
    internal string Description => Volatile.Read(ref _sequence)?.Description ?? "SPS unavailable";
    internal string? VideoCodec => Volatile.Read(ref _sequence)?.VideoCodec;

    internal void Observe(nint beforeDecode, nint buffer, bool reserveSlot = false)
    {
        if (_unsupported) return;
        try
        {
            if ((gst_buffer_get_flags(buffer) & DeltaUnit) != 0) return;
            var pad = gst_element_get_static_pad(beforeDecode, "src");
            if (pad == 0) return;
            try
            {
                var caps = gst_pad_get_current_caps(pad);
                if (caps == 0) return;
                try
                {
                    var st = gst_caps_get_structure(caps, 0);
                    var data = gst_structure_get_value(st, "codec_data");
                    SequenceInfo? summary = null;
                    Edit? edit = null;
                    if (data != 0 && g_type_check_value_holds(data, gst_buffer_get_type()) != 0)
                        summary = Inspect(g_value_get_boxed(data), true, out _);
                    if (summary == null && Text(gst_structure_get_string(st, "stream-format")) == "byte-stream")
                        summary = Inspect(buffer, false, out edit);
                    // This access unit is local to the decoder. Never write into shared
                    // buffers, codec_data, slices, or an active read mapping.
                    if (reserveSlot && edit is { } change && gst_mini_object_is_writable(buffer) != 0)
                    {
                        byte value = change.Value;
                        _reserved = gst_buffer_fill(buffer, (nuint)change.Offset, in value, 1) == 1;
                        if (_reserved && summary != null)
                            summary = summary with { Description = summary.Description + ", local decoder capacity=2" };
                    }
                    else _reserved = false;
                    Volatile.Write(ref _sequence, summary);
                }
                finally { gst_mini_object_unref(caps); }
            }
            finally { gst_object_unref(pad); }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException or ArgumentException)
        {
            _unsupported = true;
            _reserved = false;
            Volatile.Write(ref _sequence, null);
        }
    }

    internal readonly record struct Edit(int Offset, byte Value);

    private static SequenceInfo? Inspect(nint buffer, bool avc, out Edit? edit)
    {
        edit = null;
        if (buffer == 0 || gst_buffer_map(buffer, out var map, 1) == 0) return null;
        try
        {
            int size = (int)Math.Min((nuint)Limit, map.Size);
            if (size == 0 || map.Data == 0) return null;
            byte[] bytes = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                Marshal.Copy(map.Data, bytes, 0, size);
                return ParseSequence(bytes.AsSpan(0, size), avc, out edit);
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }
        finally { gst_buffer_unmap(buffer, ref map); }
    }

    internal static string? Parse(ReadOnlySpan<byte> bytes, bool avc) => Parse(bytes, avc, out _);

    internal static string? Parse(ReadOnlySpan<byte> bytes, bool avc, out Edit? edit) =>
        ParseSequence(bytes, avc, out edit)?.Description;

    internal static SequenceInfo? ParseSequence(ReadOnlySpan<byte> bytes, bool avc, out Edit? edit)
    {
        edit = null;
        if (bytes.Length > Limit) return null;
        if (avc)
        {
            // AVCDecoderConfigurationRecord. Multiple SPSs need a slice ID to disambiguate.
            if (bytes.Length < 9 || bytes[0] != 1 || (bytes[5] & 31) != 1) return null;
            int size = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]);
            if (size < 2 || size > bytes.Length - 8 || (bytes[8] & 31) != 7) return null;
            return Sequence(bytes.Slice(9, size - 1), out _);
        }
        ReadOnlySpan<byte> start = [0, 0, 1];
        int sizeBefore = bytes.Length;
        SequenceInfo? description = null;
        Edit? candidate = null;
        while (bytes.Length >= 4)
        {
            int at = bytes.IndexOf(start);
            if (at < 0 || at + 3 >= bytes.Length) break;
            bytes = bytes[(at + 3)..];
            int type = bytes[0] & 31;
            if (type is >= 1 and <= 5)
            {
                if (type == 5 && (bytes[0] & 0x80) == 0) edit = candidate;
                break;
            }
            if (type != 7) continue;
            if (description != null) return null;
            int end = bytes.IndexOf(start);
            var nal = bytes[1..(end < 0 ? bytes.Length : end)].TrimEnd((byte)0);
            description = Sequence(nal, out var local);
            if (description == null) return null;
            if (end > 0 && bytes[0] == 0x67 && local is { } patch)
                candidate = patch with { Offset = sizeBefore - bytes.Length + 1 + patch.Offset };
        }
        return description;
    }

    // Match the profile and constraint bits from the received SPS (RFC 6184,
    // section 8.1, table 5). The session offer can differ from this stream.
    private static string CodecName(int profile, int constraints, int level)
    {
        string name = profile switch
        {
            66 when (constraints & 0x4f) == 0x40 => "Constrained Baseline",
            77 when (constraints & 0x8f) == 0x80 => "Constrained Baseline",
            88 when (constraints & 0xcf) == 0xc0 => "Constrained Baseline",
            66 when (constraints & 0x4f) == 0 => "Baseline",
            88 when (constraints & 0xcf) == 0x80 => "Baseline",
            77 when (constraints & 0xaf) == 0 => "Main",
            88 when (constraints & 0xcf) == 0 => "Extended",
            100 when constraints == 0 => "High",
            _ => $"0x{profile:X2}{constraints:X2}"
        };
        bool level1b = profile is 66 or 77 or 88 ? level == 11 && (constraints & 0x10) != 0 : level == 9;
        string version = level1b ? "1b" : $"{level / 10}.{level % 10}";
        return $"H.264 {name} Profile {version}";
    }

    private static SequenceInfo? Sequence(ReadOnlySpan<byte> nal, out Edit? edit)
    {
        edit = null;
        Span<byte> rbsp = stackalloc byte[nal.Length];
        int n = 0;
        for (int i = 0; i < nal.Length; i++)
        {
            if (i >= 2 && nal[i] == 3 && nal[i-1] == 0 && nal[i-2] == 0) continue;
            rbsp[n++] = nal[i];
        }
        try
        {
            var r = new Bits(rbsp[..n]);
            int profile = r.Read(8);
            int constraints = r.Read(8);
            int level = r.Read(8);
            r.Ue(31);
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                int format = r.Ue(3);
                if (format == 3) r.Skip(1);
                r.Ue(6); r.Ue(6); r.Skip(1);
                if (r.Flag())
                    for (int i = 0; i < (format == 3 ? 12 : 8); i++)
                        if (r.Flag()) r.ScalingList(i < 6 ? 16 : 64);
            }
            else if (profile is not (66 or 77 or 88)) return null;
            r.Ue(12);
            int poc = r.Ue(2);
            if (poc == 0) r.Ue(12);
            if (poc == 1)
            {
                r.Skip(1); r.Ue(); r.Ue();
                int offsets = r.Ue(255);
                for (int i = 0; i < offsets; i++) r.Ue();
            }
            int refs = r.Ue(16);
            r.Skip(1);
            int widthMbs = r.Ue(65535) + 1, heightMbs = r.Ue(65535) + 1;
            bool progressive = r.Flag();
            if (!progressive) r.Skip(1);
            r.Skip(1);
            if (r.Flag()) { r.Ue(); r.Ue(); r.Ue(); r.Ue(); }
            string prefix = $"H264 profile={profile}, level={level}, poc={poc}, refs={refs}, frame_mbs_only={(progressive ? 1 : 0)}";
            if (r.Flag())
            {
                if (r.Flag() && r.Read(8) == 255) r.Skip(32);
                if (r.Flag()) r.Skip(1);
                if (r.Flag()) { r.Skip(4); if (r.Flag()) r.Skip(24); }
                if (r.Flag()) { r.Ue(); r.Ue(); }
                if (r.Flag()) r.Skip(65);
                bool nalHrd = r.Flag();
                if (nalHrd) r.Hrd();
                bool vclHrd = r.Flag();
                if (vclHrd) r.Hrd();
                if (nalHrd || vclHrd) r.Skip(1);
                r.Skip(1);
                if (r.Flag())
                {
                    r.Skip(1); r.Ue(); r.Ue(); r.Ue(); r.Ue();
                    int reorder = r.Ue(16), capacity = r.Ue(16);
                    int bit = r.Position - 1;
                    if (!r.Flag() || reorder > capacity || refs > capacity) return null;
                    // In 1.26 gst_h264_dpb_needs_bump checks for a spare slot BEFORE
                    // it checks POC type 2. A single reference in a one-slot DPB
                    // consequently waits for the next input even with zero reorder.
                    // Only widen the final VUI capacity on the Xbox Main@5.1 stream.
                    // ue(1) = 010 and ue(2) = 011 have the same length. Level 5.1
                    // permits 184320 macroblocks in the DPB. Never change references.
                    if (profile == 77 && level == 51 && progressive && poc == 2 && refs == 1 &&
                        reorder == 0 && capacity == 1 && !nalHrd && !vclHrd &&
                        2L * widthMbs * heightMbs <= 184320 && r.Position > 8 * (n - 1) &&
                        r.Read(8 * n - r.Position) == 0)
                    {
                        int index = nal.Length - n + (bit >> 3);
                        byte value = (byte)(nal[index] | (1 << (7 - (bit & 7))));
                        // Leave escaped byte sequences unchanged. Changing the low
                        // bit of the penultimate byte must not create a start code.
                        if (nal[index] == rbsp[bit >> 3] && value > 3)
                            edit = new(index, value);
                    }
                    return new($"{prefix}, max_num_reorder_frames={reorder}, max_dec_frame_buffering={capacity}",
                        CodecName(profile, constraints, level));
                }
            }
            return r.Flag() ? new(prefix + ", buffer and reorder limits unspecified", CodecName(profile, constraints, level)) : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> bytes = data;
        private int _at;
        internal readonly int Position => _at;
        internal void Skip(int n)
        {
            if (n > bytes.Length * 8 - _at) throw new InvalidDataException();
            _at += n;
        }
        internal int Read(int n)
        {
            int value = 0;
            while (n-- > 0)
            {
                if (_at >= bytes.Length * 8) throw new InvalidDataException();
                value = value * 2 + ((bytes[_at >> 3] >> (7 - (_at & 7))) & 1);
                _at++;
            }
            return value;
        }
        internal bool Flag() => Read(1) != 0;
        internal int Ue(int max = int.MaxValue)
        {
            int zeros = 0;
            while (!Flag()) if (++zeros > 30) throw new InvalidDataException();
            int value = (1 << zeros) - 1 + Read(zeros);
            return value <= max ? value : throw new InvalidDataException();
        }
        internal void ScalingList(int count)
        {
            int value = 8;
            while (count-- > 0 && value != 0)
            {
                int code = Ue(256);
                value = (value + ((code & 1) == 0 ? -code / 2 : (code + 1) / 2)) & 255;
            }
        }
        internal void Hrd()
        {
            int count = Ue(31) + 1;
            Skip(8);
            for (int i = 0; i < count; i++) { Ue(); Ue(); Skip(1); }
            Skip(20);
        }
    }
}
