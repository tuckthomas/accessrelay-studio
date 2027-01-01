using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

// The probe file contains only the packet table, never pixels. Keep source PTS
// for matching, and the acquisition clock for pacing, including any gaps.
internal static partial class XboxAbBenchmark
{
    private readonly record struct Packet(long Offset, int Bytes, long CaptureOffset, long SourcePts, bool Key);

    private static Packet[] PacketIndex(string game, string probe, long size)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(game, "recording.json")));
        var doc = json.RootElement;
        var segment = doc.GetProperty("segments");
        long frequency = doc.GetProperty("stopwatchFrequency").GetInt64();
        long origin = doc.GetProperty("startTicks").GetInt64();
        int count = doc.GetProperty("frames").GetInt32();
        if (!doc.GetProperty("finished").GetBoolean() || doc.GetProperty("failed").GetBoolean() ||
            doc.GetProperty("missedFrames").GetInt32() != 0 || frequency != Stopwatch.Frequency ||
            count is < 2 or > 1_000_000 || origin < 0 || segment.GetArrayLength() != 1 ||
            !segment[0].GetProperty("complete").GetBoolean() || segment[0].GetProperty("file").GetString() != "game.mp4" ||
            segment[0].GetProperty("width").GetInt32() != Width || segment[0].GetProperty("height").GetInt32() != Height ||
            segment[0].GetProperty("frames").GetInt32() != count)
            throw new InvalidDataException("Expected one complete 1440p recording with matching QPC and no omitted frames.");

        var result = new Packet[count];
        var timestamps = new HashSet<long>(count);
        using var log = new StreamReader(Path.Combine(game, "frames.csv"));
        using var packets = new StreamReader(probe);
        if (log.ReadLine() != "frame,video_ms,pc_ticks,source_pts_ns,bytes,keyframe,file")
            throw new InvalidDataException("Unknown frame table.");
        static long Number(string s) => long.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
        static double Decimal(string s) => double.Parse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        long next = 0;
        for (int i = 0; i < count; i++)
        {
            string[] row = (log.ReadLine() ?? "").Split(',');
            string[] packet = (packets.ReadLine() ?? "").Split(',');
            if (row.Length != 7 || packet.Length != 5 || Number(row[0]) != i || row[6] != "game.mp4" ||
                row[5] is not ("0" or "1") || packet[0] != packet[1])
                throw new InvalidDataException($"Bad packet index at frame {i}.");
            long capture = checked(Number(row[2]) - origin);
            long pts = Number(row[3]), offset = Number(packet[3]);
            int bytes = checked((int)Number(row[4]));
            bool key = row[5] == "1";
            double ms = capture * 1000.0 / frequency;
            if ((i == 0 ? capture != 0 || !key : capture <= result[i - 1].CaptureOffset) ||
                !timestamps.Add(pts / 100) || !double.IsFinite(ms) || ms > TimeSpan.FromHours(12).TotalMilliseconds ||
                Math.Abs(Decimal(row[1]) - ms) > .001 || Math.Abs(1000 * Decimal(packet[0]) - ms) > .03 ||
                offset < next || bytes is < 5 or > 16 * 1024 * 1024 || offset > size - bytes ||
                bytes != Number(packet[2]) || key != packet[4].StartsWith('K'))
                throw new InvalidDataException($"Packet and capture metadata differ at frame {i}.");
            result[i] = new(offset, bytes, capture, pts, key);
            next = offset + bytes;
        }
        if (log.ReadLine() != null || packets.ReadLine() != null)
            throw new InvalidDataException("Extra packets or missing timestamps.");
        return result;
    }

    private static void ReadAccessUnit(FileStream file, Packet packet, Span<byte> data)
    {
        file.Position = packet.Offset;
        file.ReadExactly(data);
        bool idr = false, parameters = false, picture = false;
        while (!data.IsEmpty)
        {
            if (data.Length < 5) throw new InvalidDataException("Incomplete AVC unit.");
            int length = BinaryPrimitives.ReadInt32BigEndian(data);
            if (length < 1 || length > data.Length - 4) throw new InvalidDataException("Invalid AVC length.");
            // A four-byte length can be replaced by an Annex B start code in place.
            BinaryPrimitives.WriteInt32BigEndian(data, 1);
            int type = data[4] & 31;
            parameters |= type == 7;
            picture |= type == 8;
            idr |= type == 5;
            data = data[(4 + length)..];
        }
        if (idr != packet.Key || idr && !(parameters && picture))
            throw new InvalidDataException("Expected an in-band SPS and PPS at every IDR.");
    }
}
