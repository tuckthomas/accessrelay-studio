using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// Keep the Windows credential locker entirely out of this test. Inspect the
// desktop storage labels as metadata, then exercise the two real account
// classes with an in-memory store and a handler that refuses every request.
internal static class AccountCompatibility
{
    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("The account compatibility check must stay offline.");
    }

    public class MemoryStore : DispatchProxy
    {
        public string? Record { get; set; }
        public int Reads { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "Read":
                    ++Reads;
                    return Record;
                case "Clear":
                    Record = null;
                    return null;
                default: throw new InvalidOperationException("Unexpected account write.");
            }
        }
    }

    private static byte[][] StorageKeys(string folder)
    {
        using var stream = File.OpenRead(Path.Combine(folder, "AccessRelayStudio.dll"));
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        var type = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Single(t => metadata.StringComparer.Equals(t.Name, "RefreshStore") &&
                metadata.StringComparer.Equals(metadata.GetTypeDefinition(t.GetDeclaringType()).Name, "DesktopVisionService"));
        return new[] { "Resource", "User" }.Select(name =>
        {
            var field = type.GetFields().Select(metadata.GetFieldDefinition)
                .Single(f => metadata.StringComparer.Equals(f.Name, name));
            var constant = metadata.GetConstant(field.GetDefaultValue());
            if (constant.TypeCode != ConstantTypeCode.String || constant.Value.IsNil)
                throw new InvalidDataException("Missing account storage label.");
            return metadata.GetBlobBytes(constant.Value);
        }).ToArray();
    }

    internal static void Verify(string previous, string current, string fixture)
    {
        var oldKeys = StorageKeys(previous);
        var newKeys = StorageKeys(current);
        if (!oldKeys[0].SequenceEqual(newKeys[0]) || !oldKeys[1].SequenceEqual(newKeys[1]))
            throw new InvalidDataException("The two releases do not address the same account storage entry.");

        const string prefix = "AccessRelayStudio.RemotePlay.";
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        using var http = new HttpClient(new Offline());
        // Run in a fresh verifier for every visit. Equal assembly names from
        // different builds can otherwise share a generated proxy interface.
        var file = Path.Combine(fixture, "fixture-rollback");
        const string marker = "synthetic-account-v1";
        if (File.ReadAllText(file) != marker)
            throw new InvalidDataException("Expected a synthetic rollback profile.");
        var runtime = Assembly.LoadFile(Path.GetFullPath(Path.Combine(current, "AccessRelayStudio.Runtime.dll")));
        var contract = runtime.GetType(prefix + "IXboxRefreshStore", throwOnError: true)!;
        var account = runtime.GetType(prefix + "XboxHomeAccount", throwOnError: true)!;
        var store = (MemoryStore)DispatchProxy.Create(contract, typeof(MemoryStore));
        store.Record = File.ReadAllText(file);
        var session = account.GetConstructors(flags).Single().Invoke([http, store]);
        var property = account.GetProperty("HasAccount", flags)!;
        if (property.GetValue(session) is not true || store.Reads != 1 || store.Record != marker)
            throw new InvalidDataException("The synthetic account was lost on a version change.");
        account.GetMethod("SignOut", flags)!.Invoke(session, null);
        if (store.Record != null || property.GetValue(session) is not false || File.ReadAllText(file) != marker)
            throw new InvalidDataException("Synthetic sign-out did not stay in memory.");
        Console.WriteLine("PASS matching account labels, saved account and in-memory sign-out with no network or locker access.");
    }
}
