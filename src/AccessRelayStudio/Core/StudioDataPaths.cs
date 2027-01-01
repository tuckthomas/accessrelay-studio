namespace AccessRelayStudio.Core;

// The desktop supplies the same root it uses for profiles, including an
// isolated verification directory. Keep child processes' OS settings intact.
internal static class StudioDataPaths
{
    internal const string RootKey = "AccessRelayStudio.ExperimentalData";
    internal static string? ExperimentalRoot =>
        AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool enabled) && enabled
            ? (AppContext.GetData(RootKey) as string ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Data")))
            : null;

    internal static string TemporaryDirectory => ExperimentalRoot is { } root
        ? Directory.CreateDirectory(Path.Combine(root, "Temp")).FullName
        : Path.GetTempPath();
}
