using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using Microsoft.Win32.SafeHandles;

namespace AccessRelayStudio.Input;

/// <summary>Reads Elite paddles from the Windows Xbox controller driver. The ordinary input APIs
/// leave them out when no controller profile is active.</summary>
/// <remarks>The driver's interface is undocumented, so any failure leaves the other paddle sources
/// in charge. Studio only listens and never writes to the controller. The driver sends reports only
/// while Studio is in front.</remarks>
internal sealed unsafe class XboxDriverPaddles : IDisposable
{
    private const int BufferCount = 8, BufferSize = 4096;
    private const uint Reannounce = 0x40001CD0;
    private const int ErrorIoPending = 997;

    private readonly XboxDriverPackets _packets = new();
    private HardwareId? _hardware;
    private ManualResetEvent? _stop;
    private Thread? _thread;

    public static bool Supports(HardwareId hardware) => hardware is { Vendor: 0x045E, Product: 0x02E3 or 0x0B00 };

    /// <summary>Call regularly for the selected controller. Opens the driver, or tries again after a failure.</summary>
    public void Refresh(HardwareId hardware)
    {
        if (_hardware == hardware && _thread is { IsAlive: true }) return;
        Reset();
        if (!Supports(hardware)) return;
        var handle = CreateFileW(@"\\.\XboxGIP", 0xC0000000, 3, 0, 3, 0x40000000, 0);
        if (handle.IsInvalid) { handle.Dispose(); return; }
        _hardware = hardware;
        var stop = _stop = new(false);
        _thread = new(() => Read(handle, stop)) { IsBackground = true, Name = "AccessRelay.XboxDriverPaddles", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Reset()
    {
        _hardware = null;
        if (_thread is null) return;
        _stop!.Set();
        _thread.Join();
        _stop.Dispose();
        _thread = null;
        _stop = null;
        _packets.Clear();
    }

    /// <summary>Returns false while the driver has not announced exactly one controller of this model.</summary>
    public bool TryRead(out PaddleButtons held, out bool profileActive)
    {
        held = PaddleButtons.None;
        profileActive = false;
        return _hardware is { } hardware && _packets.TryRead(hardware, out held, out profileActive);
    }

    public void Dispose() => Reset();

    private void Read(SafeFileHandle handle, ManualResetEvent stop)
    {
        var data = (byte*)NativeMemory.Alloc(BufferCount * BufferSize);
        var slots = (NativeOverlapped*)NativeMemory.AllocZeroed(BufferCount + 1, (nuint)sizeof(NativeOverlapped));
        var signals = new ManualResetEvent[BufferCount + 1];
        for (int i = 0; i < signals.Length; i++) signals[i] = new(false);
        int pending = 0;
        try
        {
            // The driver drops packets when no read is waiting, so keep several queued.
            for (; pending < BufferCount; pending++)
                if (!Queue(pending)) return;
            Prepare(BufferCount);
            // Asks the driver to announce connected controllers to this handle.
            if (!DeviceIoControl(handle, Reannounce, 0, 0, 0, 0, 0, slots + BufferCount) && Marshal.GetLastPInvokeError() != ErrorIoPending) return;
            pending++;
            for (int i = 0; ; i = (i + 1) % BufferCount)
            {
                if (WaitHandle.WaitAny([stop, signals[i]]) == 0) return;
                if (!GetOverlappedResult(handle, slots + i, out uint length, false)) return;
                _packets.Observe(new(data + i * BufferSize, (int)Math.Min(length, BufferSize)));
                if (!Queue(i)) return;
            }
        }
        finally
        {
            CancelIoEx(handle, null);
            // The driver may still write to these buffers until every request has ended.
            for (int i = 0; i < pending; i++) GetOverlappedResult(handle, slots + i, out _, true);
            handle.Dispose();
            foreach (var signal in signals) signal.Dispose();
            NativeMemory.Free(slots);
            NativeMemory.Free(data);
            _packets.Clear();
        }

        void Prepare(int i)
        {
            signals[i].Reset();
            slots[i] = new() { EventHandle = signals[i].SafeWaitHandle.DangerousGetHandle() };
        }

        bool Queue(int i)
        {
            Prepare(i);
            if (ReadFile(handle, data + i * BufferSize, BufferSize, 0, slots + i) || Marshal.GetLastPInvokeError() == ErrorIoPending) return true;
            // This request never started, so there is nothing to wait for.
            slots[i] = default;
            signals[i].Set();
            return false;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle handle, byte* buffer, int size, nint read, NativeOverlapped* overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize, nint output, uint outputSize, nint returned, NativeOverlapped* overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(SafeFileHandle handle, NativeOverlapped* overlapped, out uint length, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle handle, NativeOverlapped* overlapped);
}

/// <summary>Follows the driver's packets for each connected controller.</summary>
internal sealed class XboxDriverPackets
{
    // Device ID (8 bytes), command, flags and part number, sequence, reserved, length (4), reserved (4).
    private const int HeaderSize = 20;
    private const byte Arrival = 0x02, Report = 0x20, Focus = 0xE0;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, (HardwareId Hardware, PaddleButtons Held, bool ProfileActive)> _controllers = [];

    public void Observe(ReadOnlySpan<byte> packet)
    {
        // Part 0 is the gamepad. Others are its keypad or headset.
        if (packet.Length < HeaderSize || (packet[9] & 0x0F) != 0) return;
        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(packet);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(packet[12..]);
        var payload = packet[HeaderSize..];
        if (length > payload.Length) return;
        payload = payload[..(int)length];
        lock (_gate)
        {
            if (packet[8] == Arrival && payload.Length >= 12)
                _controllers[id] = (new(BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]), BinaryPrimitives.ReadUInt16LittleEndian(payload[10..])), PaddleButtons.None, false);
            else if (_controllers.TryGetValue(id, out var controller))
            {
                // Without focus no release would arrive, so a held paddle must not stay held.
                if (packet[8] == Focus && payload.Length > 0 && payload[0] == 0)
                    _controllers[id] = controller with { Held = PaddleButtons.None };
                else if (packet[8] == Report && TryParse(payload, out var held, out bool profileActive))
                    _controllers[id] = controller with { Held = held, ProfileActive = profileActive };
            }
        }
    }

    public bool TryRead(HardwareId hardware, out PaddleButtons held, out bool profileActive)
    {
        held = PaddleButtons.None;
        profileActive = false;
        lock (_gate)
        {
            bool found = false;
            foreach (var controller in _controllers.Values)
            {
                if (controller.Hardware != hardware) continue;
                if (found) { held = PaddleButtons.None; return false; }
                (found, held, profileActive) = (true, controller.Held, controller.ProfileActive);
            }
            return found;
        }
    }

    public void Clear() { lock (_gate) _controllers.Clear(); }

    // Each firmware generation has its own report length. Layouts are from SDL's Xbox One driver.
    // An active profile can turn a paddle into another control, so its paddles are left to that mapping.
    internal static bool TryParse(ReadOnlySpan<byte> report, out PaddleButtons held, out bool profileActive)
    {
        held = PaddleButtons.None;
        profileActive = false;
        (int paddles, int profile) = report.Length switch { 34 => (14, 15), 46 => (18, 19), 47 => (14, 20), 29 => (28, -1), _ => (-1, -1) };
        if (paddles < 0) return false;
        byte bits = report[paddles];
        // Series 1 also reports its unmapped buttons. A difference means a paddle is standing in for one.
        profileActive = profile < 0 ? !report[..2].SequenceEqual(report.Slice(14, 2)) : report[profile] != 0;
        if (profileActive) return true;
        ReadOnlySpan<byte> order = profile < 0 ? [0x02, 0x08, 0x01, 0x04] : [0x01, 0x02, 0x04, 0x08];
        held = ((bits & order[0]) != 0 ? PaddleButtons.SmallRight : 0) | ((bits & order[1]) != 0 ? PaddleButtons.LargeRight : 0)
            | ((bits & order[2]) != 0 ? PaddleButtons.SmallLeft : 0) | ((bits & order[3]) != 0 ? PaddleButtons.LargeLeft : 0);
        return true;
    }
}
