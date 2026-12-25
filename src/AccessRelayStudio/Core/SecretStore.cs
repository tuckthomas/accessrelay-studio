using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>User-scoped Windows DPAPI secret storage for AI provider API keys. Never stores plaintext keys on disk.</summary>
internal sealed class SecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = "AccessRelayStudio.AiProviders.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _filePath;

    internal sealed record StoredSecret(string ProtectedBase64, string Hint);

    internal SecretStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _filePath = Path.Combine(Path.GetFullPath(directory), "ai-providers.dpapi.json");
    }

    internal void SetSecret(string key, string value)
    {
        ValidateKey(key);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("API key cannot be empty.");
        string trimmed = value.Trim();
        byte[] plain = Encoding.UTF8.GetBytes(trimmed);
        byte[] encrypted;
        try { encrypted = Protect(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        string hint = BuildHint(trimmed);
        lock (_gate)
        {
            var map = ReadMap();
            map[key] = new StoredSecret(Convert.ToBase64String(encrypted), hint);
            WriteMap(map);
        }
    }

    internal string? GetSecret(string key)
    {
        ValidateKey(key);
        StoredSecret? entry;
        lock (_gate)
        {
            var map = ReadMap();
            if (!map.TryGetValue(key, out entry)) return null;
        }
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(entry.ProtectedBase64); }
        catch (FormatException) { return null; }
        byte[]? plain = Unprotect(encrypted);
        if (plain is null) return null;
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal bool HasSecret(string key)
    {
        ValidateKey(key);
        lock (_gate) return ReadMap().ContainsKey(key);
    }

    internal string GetHint(string key)
    {
        ValidateKey(key);
        lock (_gate) return ReadMap().TryGetValue(key, out var entry) ? entry.Hint : "";
    }

    internal void RemoveSecret(string key)
    {
        ValidateKey(key);
        lock (_gate)
        {
            var map = ReadMap();
            if (map.Remove(key)) WriteMap(map);
        }
    }

    private Dictionary<string, StoredSecret> ReadMap()
    {
        try
        {
            if (!File.Exists(_filePath) || new FileInfo(_filePath).Length > 1024 * 1024)
                return new(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, StoredSecret>>(File.ReadAllBytes(_filePath), Json)
                ?? new(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private void WriteMap(Dictionary<string, StoredSecret> map)
    {
        string folder = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(folder);
        string temp = _filePath + ".new";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(map, Json));
        File.Move(temp, _filePath, overwrite: true);
    }

    private static string BuildHint(string value) =>
        value.Length <= 4 ? "••••" : "••••" + value[^4..];

    private static void ValidateKey(string key)
    {
        if (!GamePackManifest.Identifier(key, 60))
            throw new InvalidDataException("Invalid secret identifier.");
    }

    private static byte[] Protect(byte[] plain)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI secret storage requires Windows.");
        return CallCryptProtect(plain, protect: true)
            ?? throw new CryptographicException("Windows could not protect the API key.");
    }

    private static byte[]? Unprotect(byte[] encrypted)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        return CallCryptProtect(encrypted, protect: false);
    }

    private static byte[]? CallCryptProtect(byte[] input, bool protect)
    {
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = new DataBlob();
        try
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok || outBlob.pbData == nint.Zero || outBlob.cbData < 0) return null;
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
            if (outBlob.pbData != nint.Zero)
            {
                if (!protect && outBlob.cbData > 0)
                {
                    byte[] zeros = new byte[Math.Min(outBlob.cbData, 4096)];
                    for (int offset = 0; offset < outBlob.cbData; offset += zeros.Length)
                        Marshal.Copy(zeros, 0, outBlob.pbData + offset, Math.Min(zeros.Length, outBlob.cbData - offset));
                }
                LocalFree(outBlob.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}
