using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private static readonly string PlayerIcon = Path.Combine(AppContext.BaseDirectory, "Assets", "RemotePlay.ico");
    private static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    // Set only the player's shell properties, leaving Studio and its shortcut alone.
    // Windows reads the group name and icon when it receives the AppUserModelID.
    private void SetTaskbarProperties(bool clear)
    {
        int result = SHGetPropertyStoreForWindow(_frame, typeof(IPropertyStore).GUID, out var store);
        if (result < 0)
        {
            Trace.TraceWarning("Remote Play taskbar properties unavailable (0x{0:X8}).", result);
            return;
        }
        try
        {
            // Relaunching a pinned player opens the console picker without connecting.
            Set(2, $"\"{Environment.ProcessPath}\" --native-home"); // RelaunchCommand
            Set(3, $"{PlayerIcon},0");                             // RelaunchIconResource
            Set(4, "AccessRelay Remote Play");                       // RelaunchDisplayNameResource
            Set(5, "AccessRelay.Studio.RemotePlay");               // ID
        }
        finally { Marshal.ReleaseComObject(store); }

        void Set(uint id, string text)
        {
            // The shell requires VT_EMPTY before the HWND is destroyed.
            var value = clear ? default : new PropVariant
            {
                Type = (ushort)VarEnum.VT_LPWSTR,
                Text = Marshal.StringToCoTaskMemUni(text)
            };
            try
            {
                int hr = store.SetValue(new PropertyKey(AppUserModel, id), value);
                if (hr < 0) Trace.TraceWarning("Remote Play taskbar property {0} failed (0x{1:X8}).", id, hr);
            }
            finally { Marshal.FreeCoTaskMem(value.Text); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Text;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, out IPropertyStore store);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(in PropertyKey key, in PropVariant value);
    }
}
