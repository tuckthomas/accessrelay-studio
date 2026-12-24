using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>Starts a process with the current user's rights, but without administrator rights. runas /trustlevel keeps them where UAC is off.</summary>
internal static class NormalUser
{
    private const uint AllAccess = 0xF01FF, LuaToken = 4, GroupIntegrity = 0x20, NewConsole = 0x10;
    private const int TokenOwner = 4, TokenDefaultDacl = 6, TokenIntegrityLevel = 25;

    internal static Process Start(string command, string directory)
    {
        Check(OpenProcessToken(GetCurrentProcess(), AllAccess, out nint own));
        Check(CreateRestrictedToken(own, LuaToken, 0, 0, 0, 0, 0, 0, out nint token));
        var user = WindowsIdentity.GetCurrent().User!;
        // An administrator's new objects belong to the Administrators group, which this token can no longer use.
        var access = new RawAcl(GenericAcl.AclRevision, 2);
        foreach (var identity in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            access.InsertAce(access.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x10000000, identity, false, null));
        byte[] list = new byte[access.BinaryLength];
        access.GetBinaryForm(list, 0);
        Set(token, TokenOwner, Bytes(user), 0);
        Set(token, TokenDefaultDacl, list, 0);
        Set(token, TokenIntegrityLevel, Bytes(new SecurityIdentifier("S-1-16-8192")), GroupIntegrity);
        var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
        Check(CreateProcessAsUser(token, null, new System.Text.StringBuilder(command), 0, 0, false, NewConsole, 0, directory, ref startup, out var started));
        return Process.GetProcessById(started.ProcessId);
    }

    private static byte[] Bytes(SecurityIdentifier identity)
    {
        byte[] bytes = new byte[identity.BinaryLength];
        identity.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>These structures all start with a pointer to the data. The integrity level adds its attributes.</summary>
    private static void Set(nint token, int kind, byte[] data, uint attributes)
    {
        int head = attributes == 0 ? nint.Size : nint.Size * 2;
        nint memory = Marshal.AllocHGlobal(head + data.Length);
        try
        {
            Marshal.WriteIntPtr(memory, memory + head);
            if (attributes != 0) Marshal.WriteInt64(memory, nint.Size, attributes);
            Marshal.Copy(data, 0, memory + head, data.Length);
            Check(SetTokenInformation(token, kind, memory, head + data.Length));
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static void Check(bool done) { if (!done) throw new Win32Exception(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Started { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32", SetLastError = true)] private static extern bool CreateRestrictedToken(nint token, uint flags, uint disabled, nint sids, uint deleted, nint privileges, uint restricted, nint restrictions, out nint result);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SetTokenInformation(nint token, int kind, nint data, int length);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")]
    private static extern bool CreateProcessAsUser(nint token, string? file, System.Text.StringBuilder command, nint processAccess, nint threadAccess, bool inherit, uint flags,
        nint environment, string directory, ref Startup startup, out Started started);
}
