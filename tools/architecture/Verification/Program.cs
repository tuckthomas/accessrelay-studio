using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

if (args.Length is < 2 or > 5)
    throw new ArgumentException("Supply Engine.dll Runtime.dll [AccessRelayStudio.dll Application.dll [AccessRelayChooser.dll]] from matching builds.");

var engine = Read(args[0], "AccessRelayStudio.Engine");
var runtime = Read(args[1], "AccessRelayStudio.Runtime");
Require(engine.References.All(name => name.StartsWith("System.", StringComparison.Ordinal)
    || name is "System" or "netstandard" or "mscorlib" or "Microsoft.CSharp" or "MoonSharp.Interpreter"),
    "The portable engine acquired a dependency outside the BCL and Lua interpreter.");
Require(engine.Types.All(type => type.Namespace.StartsWith("AccessRelayStudio.Core", StringComparison.Ordinal)),
    "The engine contains platform or presentation implementation types.");
Require(runtime.References.Contains("AccessRelayStudio.Engine"), "The runtime must reference the compiled engine.");
Require(runtime.References.All(name => name is not ("AccessRelayStudio" or "AccessRelayStudio.Application" or "AccessRelayStudio.Mcp") && !name.StartsWith("Microsoft.UI", StringComparison.Ordinal)
    && !name.StartsWith("Microsoft.WindowsAppSDK", StringComparison.Ordinal)), "The runtime acquired a host/WinUI dependency.");
Require(runtime.TypeReferences.All(type => !Presentation(type.Namespace)), "The runtime references presentation types.");
Require(runtime.Types.All(type => !Presentation(type.Namespace) && !type.Namespace.StartsWith("AccessRelayStudio.Core", StringComparison.Ordinal)),
    "The runtime contains presentation code or duplicate engine types.");
Require(runtime.Types.Any(type => type.Name == "StudioRuntime"), "The runtime does not own StudioRuntime.");
Console.WriteLine("PASS portable engine and Windows runtime assembly boundaries (metadata inspection; no native code executed).");

if (args.Length >= 3)
{
    var host = Read(args[2], "AccessRelayStudio");
    Require(host.References.Contains("AccessRelayStudio.Engine") && host.References.Contains("AccessRelayStudio.Runtime"),
        "The desktop host must reference the compiled engine and runtime.");
    Require(host.Types.Any(type => type.Name == "DesktopWindow") && host.Types.All(type => type.Name != "MainWindow"),
        "The desktop host must launch only the current window implementation.");
    Require(runtime.Types.Count(type => type.Name == "XboxPlaybackOwner`1") == 1,
        "The runtime must own the shared Xbox playback lifecycle.");
    Require(host.Types.Count(type => type is { Namespace: "AccessRelayStudio.Desktop", Name: "NativeRemoteHome" }) == 1
        && host.Types.Count(type => type.Name == "DesktopVisionService") == 1
        && host.Types.All(type => type.Name is not ("XboxRemoteConnection" or "GStreamerPeer" or "XboxPlaybackOwner`1")),
        "Keep Native Home and Studio on one desktop service and the runtime's shared player.");
    Require(host.Types.All(type => !new[] { "AccessRelayStudio.Core", "AccessRelayStudio.Audio", "AccessRelayStudio.Input",
        "AccessRelayStudio.Output", "AccessRelayStudio.Vision", "AccessRelayStudio.Packs" }.Any(prefix => type.Namespace.StartsWith(prefix, StringComparison.Ordinal))
        && type.Name is not ("StudioRuntime" or "PrecisionTimer" or "HighResolutionReleaseTimer")),
        "The desktop host compiled engine/runtime implementation sources.");
    Console.WriteLine("PASS published desktop host references the libraries and contains no legacy screen or duplicate worker types.");
}
else Console.WriteLine("Host metadata was not supplied; published host verification remains a Windows CI check.");

if (args.Length >= 4)
{
    var application = Read(args[3], "AccessRelayStudio.Application");
    Require(application.References.Contains("AccessRelayStudio.Engine") && application.References.All(name => name == "AccessRelayStudio.Engine"
        || name.StartsWith("System.", StringComparison.Ordinal) || name is "System" or "netstandard" or "mscorlib"),
        "Application use cases acquired a runtime, MCP SDK or presentation dependency.");
    Require(application.TypeReferences.All(type => !Presentation(type.Namespace)), "Application use cases reference presentation types.");
    Require(application.Types.All(type => type.Namespace.StartsWith("AccessRelayStudio.Application", StringComparison.Ordinal)), "Application contains implementation types outside its boundary.");
    Console.WriteLine("PASS shared Application references only the portable engine/BCL; runtime remains independent of application/MCP adapters.");
}

if (args.Length == 5)
{
    var chooser = Read(args[4], "AccessRelayChooser");
    Require(chooser.Types.Any(type => type.Name == "LaunchChooser")
        && chooser.References.All(name => name.StartsWith("System.", StringComparison.Ordinal) || name == "Microsoft.Win32.Primitives"),
        "The optional chooser must launch the host without loading the application, playback or plug-in assemblies.");
    Console.WriteLine("PASS standalone chooser assembly boundary.");
}

static bool Presentation(string ns) => ns.StartsWith("Microsoft.UI", StringComparison.Ordinal)
    || ns.StartsWith("Microsoft.Windows.Storage.Pickers", StringComparison.Ordinal)
    || ns.StartsWith("Windows.UI.Xaml", StringComparison.Ordinal)
    || ns.StartsWith("AccessRelayStudio.Desktop", StringComparison.Ordinal);

static AssemblyShape Read(string path, string expectedName)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var metadata = pe.GetMetadataReader();
    Require(metadata.GetString(metadata.GetAssemblyDefinition().Name) == expectedName, "Unexpected assembly identity: " + path);
    // Inspect every type, including linked sources outside the normal Studio namespaces.
    // The engine can forward SDK calls to installed native libraries. Game implementations
    // still belong in separate packages, including when linked from another source tree.
    foreach (var typeHandle in metadata.TypeDefinitions)
    {
        var type = metadata.GetTypeDefinition(typeHandle);
        var name = metadata.GetString(type.Name);
        var ns = metadata.GetString(type.Namespace);
        Require(!ns.StartsWith("AccessRelayStudio.Packs.", StringComparison.Ordinal),
            $"{expectedName} compiled a package type {ns}.{name}.");
        // InterfaceImpl also describes inheritance between SDK contracts.
        // Keep checking every class and value type, including abstract bases.
        if ((type.Attributes & TypeAttributes.Interface) != 0) continue;
        foreach (var handle in type.GetInterfaceImplementations())
        {
            var contract = metadata.GetInterfaceImplementation(handle).Interface;
            string? service = contract.Kind switch
            {
                HandleKind.TypeDefinition => metadata.GetString(metadata.GetTypeDefinition((TypeDefinitionHandle)contract).Name),
                HandleKind.TypeReference => metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)contract).Name),
                _ => null
            };
            if (expectedName == "AccessRelayStudio.Engine" && contract.Kind == HandleKind.TypeDefinition &&
                NativeAdapter(metadata, type, (TypeDefinitionHandle)contract, service)) continue;
            Require(service is not ("IGamePluginFactory" or "IVisionGamePlugin" or "IGameControllerPlugin"
                or "IVisionFeedbackSession" or "IReplayPractice" or "IVisionCaptureProfile"
                or "IVisionRegionTracker" or "IVisionLivePredictor" or "IVisionClassifiedPredictor"
                or "IVisionPosePredictor" or "IVisionCaptureGapTiming"),
                $"{expectedName} compiled {ns}.{name}, an implementation of {service}. Move it to Marketplace.");
        }
    }
    var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToHashSet(StringComparer.Ordinal);
    var types = metadata.TypeDefinitions.Select(handle => metadata.GetTypeDefinition(handle))
        .Select(type => new TypeShape(metadata.GetString(type.Namespace), metadata.GetString(type.Name)))
        .Where(type => expectedName == "AccessRelayChooser" || type.Namespace.StartsWith("AccessRelayStudio", StringComparison.Ordinal)).ToArray();
    var typeReferences = metadata.TypeReferences.Select(handle => metadata.GetTypeReference(handle))
        .Select(type => new TypeShape(metadata.GetString(type.Namespace), metadata.GetString(type.Name))).ToArray();
    Require(types.Length != 0, "Expected implementation types were not found: " + path);
    return new(references, types, typeReferences);
}
// Match the native adapters in check_game_ownership.py by their exact CLR identities
// and contracts. In particular, "Profile" is private to NativeVisionPlugin.
static bool NativeAdapter(MetadataReader metadata, TypeDefinition type, TypeDefinitionHandle contract, string? service)
{
    const string core = "AccessRelayStudio.Core";
    if (!metadata.StringComparer.Equals(metadata.GetTypeDefinition(contract).Namespace, core) ||
        (type.Attributes & TypeAttributes.Sealed) == 0) return false;

    var name = metadata.GetString(type.Name);
    var visibility = type.Attributes & TypeAttributes.VisibilityMask;
    if (visibility == TypeAttributes.NestedPrivate && name == "Profile" && service == "IVisionCaptureProfile")
    {
        var owner = metadata.GetTypeDefinition(type.GetDeclaringType());
        return metadata.StringComparer.Equals(owner.Namespace, core) &&
            metadata.StringComparer.Equals(owner.Name, "NativeVisionPlugin") && !owner.IsNested;
    }
    if (visibility != TypeAttributes.NotPublic || !metadata.StringComparer.Equals(type.Namespace, core)) return false;
    return name switch
    {
        "NativeVisionRuntime" => service == "IGamePluginFactory",
        "NativeVisionPlugin" => service is "IVisionGamePlugin" or "IGameControllerPlugin",
        "NativePredictor" => service is "IVisionLivePredictor" or "IVisionClassifiedPredictor"
            or "IVisionPosePredictor" or "IVisionCaptureGapTiming",
        "NativeFeedback" => service == "IVisionFeedbackSession",
        "NativeTracker" => service == "IVisionRegionTracker",
        _ => false
    };
}

static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
sealed record TypeShape(string Namespace, string Name);
sealed record AssemblyShape(HashSet<string> References, TypeShape[] Types, TypeShape[] TypeReferences);
