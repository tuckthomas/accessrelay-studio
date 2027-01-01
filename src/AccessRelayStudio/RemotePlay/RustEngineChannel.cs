using System.Runtime.InteropServices;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_media_session_channel_v1(nint handle, ulong generation, out ulong message);
}
