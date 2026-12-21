using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed partial class GStreamerPeer
{
    // The callback has no peer reference. Its lifetime covers all decodebins,
    // and each decodebin receives only its own preference as signal data.
    private static readonly AutoplugSortHandler SortDecoders = SortDecoderFactories;

    private static void ConfigureDecoderPreference(nint pipeline, XboxVideoDecoder preference)
    {
        if (preference is not (XboxVideoDecoder.Hardware or XboxVideoDecoder.Software)) return;
        nint bin = gst_bin_get_by_name(pipeline, "videoDecode");
        if (bin == 0) return;
        try { ConnectAutoplugSort(bin, "autoplug-sort", SortDecoders, (int)preference, 0, 0); }
        finally { gst_object_unref(bin); }
    }

    internal static bool IsDirectXDecoder(string? name) =>
        name?.StartsWith("d3d12h264", StringComparison.Ordinal) == true ||
        name?.StartsWith("d3d11h264", StringComparison.Ordinal) == true;

    // Reorder only compatible decoder candidates supplied by this decodebin.
    // Preserve its parser positions, rank within each class and all fallbacks.
    internal static int[]? DecoderFactoryOrder(string[] classes, XboxVideoDecoder preference)
    {
        if (preference is not (XboxVideoDecoder.Hardware or XboxVideoDecoder.Software)) return null;
        int[] order = Enumerable.Range(0, classes.Length).ToArray();
        int[] slots = order.Where(i => classes[i].Contains("Decoder/Video", StringComparison.Ordinal)).ToArray();
        bool hardware = preference == XboxVideoDecoder.Hardware;
        int[] sorted = slots.OrderByDescending(i => classes[i].Contains("/Hardware", StringComparison.Ordinal) == hardware).ToArray();
        if (slots.SequenceEqual(sorted)) return null;
        for (int i = 0; i < slots.Length; i++) order[slots[i]] = sorted[i];
        return order;
    }

    private static nint SortDecoderFactories(nint bin, nint pad, nint caps, nint factories, nint data)
    {
        nint copy = 0;
        try
        {
            // GValueArray starts with guint n_values. The signal owns its input
            // and takes ownership of a returned copy. Null keeps the input order.
            int count = factories == 0 ? 0 : Marshal.ReadInt32(factories);
            if (count < 2) return 0;
            var classes = new string[count];
            for (int i = 0; i < count; i++)
            {
                nint factory = g_value_get_object(g_value_array_get_nth(factories, (uint)i));
                if (factory == 0) return 0;
                classes[i] = Text(gst_element_factory_get_metadata(factory, "klass"));
            }
            var order = DecoderFactoryOrder(classes, (XboxVideoDecoder)(int)data);
            if (order == null) return 0;
            copy = g_value_array_new((uint)count);
            foreach (int index in order)
                g_value_array_append(copy, g_value_array_get_nth(factories, (uint)index));
            return copy;
        }
        catch (Exception)
        {
            // An optional preference must never unwind through a native signal.
            if (copy != 0) g_value_array_free(copy);
            return 0;
        }
    }
}
