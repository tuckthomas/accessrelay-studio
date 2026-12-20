using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using static EliteScriptStudio.RemotePlay.GStreamerNative;

namespace EliteScriptStudio.RemotePlay;

// Observe the parsed stream, never change caps, timestamps, or picture data.
// Only numeric SPS fields survive the keyframe callback.
internal sealed class GStreamerH264Headers
{
    private const int Limit = 4096;
    private const uint DeltaUnit = 1u << 13;
    private string _description = "SPS unavailable";
    private bool _unsupported;
    internal string Description => Volatile.Read(ref _description);

    internal void Observe(nint beforeDecode, nint buffer)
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
                    string? summary = null;
                    if (data != 0 && g_type_check_value_holds(data, gst_buffer_get_type()) != 0)
                        summary = Inspect(g_value_get_boxed(data), true);
                    if (summary == null && Text(gst_structure_get_string(st, "stream-format")) == "byte-stream")
                        summary = Inspect(buffer, false);
                    Volatile.Write(ref _description, summary ?? "SPS unavailable");
                }
                finally { gst_mini_object_unref(caps); }
            }
            finally { gst_object_unref(pad); }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException or ArgumentException)
        {
            _unsupported = true;
            Volatile.Write(ref _description, "SPS unavailable");
        }
    }

    private static string? Inspect(nint buffer, bool avc)
    {
        if (buffer == 0 || gst_buffer_map(buffer, out var map, 1) == 0) return null;
        try
        {
            int size = (int)Math.Min((nuint)Limit, map.Size);
            if (size == 0 || map.Data == 0) return null;
            byte[] bytes = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                Marshal.Copy(map.Data, bytes, 0, size);
                return Parse(bytes.AsSpan(0, size), avc);
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }
        finally { gst_buffer_unmap(buffer, ref map); }
    }

    internal static string? Parse(ReadOnlySpan<byte> bytes, bool avc)
    {
        if (bytes.Length > Limit) return null;
        if (avc)
        {
            // AVCDecoderConfigurationRecord. Multiple SPSs need a slice ID to disambiguate.
            if (bytes.Length < 9 || bytes[0] != 1 || (bytes[5] & 31) != 1) return null;
            int size = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]);
            if (size < 2 || size > bytes.Length - 8 || (bytes[8] & 31) != 7) return null;
            return Sequence(bytes.Slice(9, size - 1));
        }
        ReadOnlySpan<byte> start = [0, 0, 1];
        while (bytes.Length >= 4)
        {
            int at = bytes.IndexOf(start);
            if (at < 0 || at + 3 >= bytes.Length) break;
            bytes = bytes[(at + 3)..];
            if ((bytes[0] & 31) != 7) continue;
            int end = bytes.IndexOf(start);
            return Sequence(bytes[1..(end < 0 ? bytes.Length : end)]);
        }
        return null;
    }

    private static string? Sequence(ReadOnlySpan<byte> nal)
    {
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
            r.Skip(8);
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
            r.Skip(1); r.Ue(); r.Ue();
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
                    if (!r.Flag() || reorder > capacity || refs > capacity) return null;
                    return $"{prefix}, max_num_reorder_frames={reorder}, max_dec_frame_buffering={capacity}";
                }
            }
            return r.Flag() ? prefix + ", buffer and reorder limits unspecified" : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> bytes = data;
        private int _at;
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
