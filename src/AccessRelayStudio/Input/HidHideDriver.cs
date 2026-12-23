using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using AccessRelayStudio.Core;
using Microsoft.Win32.SafeHandles;

namespace AccessRelayStudio.Input;

/// <summary>HidHide's documented control device. It needs no elevation and admits one handle at a time.</summary>
/// <remarks>https://docs.nefarius.at/projects/HidHide/API-Documentation/</remarks>
internal sealed class HidHideDriver : IIsolationDriver
{
    // CTL_CODE(32769, 2048.., METHOD_BUFFERED, FILE_READ_DATA)
    private const uint GetApplications = 0x80016000, SetApplicationList = 0x80016004, GetDevices = 0x80016008,
        SetDeviceList = 0x8001600C, GetActive = 0x80016010, SetActiveState = 0x80016014, GetInverse = 0x80016018;
    private const uint GenericRead = 0x80000000, ShareAll = 7, OpenExisting = 3;
    private const int MaximumListBytes = 1 << 20;
    private const int AccessDenied = 5, SharingViolation = 32;

    public static bool IsInstalled => QueryDosDeviceW("HidHide", new char[1024], 1024) != 0;

    public IsolationState Read()
    {
        using var control = Open();
        return new(ReadFlag(control, GetActive), ReadFlag(control, GetInverse), ReadList(control, GetDevices), ReadList(control, GetApplications));
    }

    public void SetDevices(ImmutableArray<string> devices) => WriteList(SetDeviceList, devices);
    public void SetApplications(ImmutableArray<string> applications) => WriteList(SetApplicationList, applications);
    public void SetActive(bool active)
    {
        using var control = Open();
        Send(control, SetActiveState, [active ? (byte)1 : (byte)0], null);
    }

    /// <summary>The form HidHide compares: \Device\HarddiskVolumeN\folder\program.exe.</summary>
    public static string KernelPath(string path)
    {
        path = Path.GetFullPath(path);
        if (path.Length < 3 || path[1] != ':') throw new InvalidOperationException("Run Studio from a local drive to hide controllers.");
        var target = new char[1024];
        if (QueryDosDeviceW(path[..2], target, (uint)target.Length) == 0) throw new Win32Exception();
        string volume = new string(target).Split('\0')[0];
        // A SUBST drive names a folder, not a volume.
        return volume.StartsWith(@"\??\", StringComparison.Ordinal) ? KernelPath(volume[4..] + path[2..]) : volume + path[2..];
    }

    internal static byte[] Encode(ImmutableArray<string> values) =>
        Encoding.Unicode.GetBytes(string.Concat(values.Select(value => value + "\0")) + "\0");
    internal static ImmutableArray<string> Decode(ReadOnlySpan<byte> bytes) =>
        [.. Encoding.Unicode.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries)];

    private static SafeFileHandle Open()
    {
        // Another HidHide client can hold the only handle for a moment.
        for (int attempt = 0; ; attempt++)
        {
            var handle = CreateFileW(@"\\.\HidHide", GenericRead, ShareAll, 0, OpenExisting, 0, 0);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is not (AccessDenied or SharingViolation) || attempt == 9)
                throw new InvalidOperationException(error is AccessDenied or SharingViolation
                    ? "HidHide is in use by another program. Close its window and try again."
                    : "HidHide is not available: " + new Win32Exception(error).Message);
            Thread.Sleep(50);
        }
    }

    private static bool ReadFlag(SafeFileHandle control, uint code)
    {
        var value = new byte[1];
        Send(control, code, null, value);
        return value[0] != 0;
    }

    private static ImmutableArray<string> ReadList(SafeFileHandle control, uint code)
    {
        uint size = Send(control, code, null, null);
        if (size > MaximumListBytes || size % 2 != 0) throw new InvalidDataException("HidHide returned an invalid list.");
        if (size == 0) return [];
        var buffer = new byte[size];
        uint written = Send(control, code, null, buffer);
        return Decode(buffer.AsSpan(0, (int)Math.Min(written, size)));
    }

    private static void WriteList(uint code, ImmutableArray<string> values)
    {
        using var control = Open();
        Send(control, code, Encode(values), null);
    }

    private static uint Send(SafeFileHandle control, uint code, byte[]? input, byte[]? output) =>
        DeviceIoControl(control, code, input, (uint)(input?.Length ?? 0), output, (uint)(output?.Length ?? 0), out uint returned, 0)
            ? returned : throw new Win32Exception();

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle control, uint code, [In] byte[]? input, uint inputSize,
        [Out] byte[]? output, uint outputSize, out uint returned, nint overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] target, uint length);
}
