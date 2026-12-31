using System.Reflection;

namespace AccessRelayStudio;

internal static class BuildInfo
{
#if STUDIO_EXPERIMENTAL
    internal static bool Experimental => true;
    internal const string ProductName = "AccessRelay Studio Experimental";
#else
    internal static bool Experimental => false;
    internal const string ProductName = "AccessRelay Studio Beta";
#endif
    internal static string Version { get; } = typeof(BuildInfo).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(BuildInfo).Assembly.GetName().Version?.ToString(3) ?? "Local build";
    internal static string WindowTitle => $"{ProductName} {Version}";
    internal static string Subtitle => $"{Version} · Assistive input and voice access";
}
