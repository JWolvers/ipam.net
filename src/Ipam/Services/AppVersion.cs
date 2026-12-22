using System.Reflection;

namespace Ipam.Services;

public static class AppVersion
{
    public static string Current { get; } = GetCurrent();

    public static bool Matches(string? other) =>
        !string.IsNullOrWhiteSpace(other) && string.Equals(Current, other.Trim(), StringComparison.Ordinal);

    public static string MismatchMessage(string? peerVersion) =>
        $"Version mismatch: this site runs {Current}, but the peer runs {Display(peerVersion)}. Update both sites to the same version.";

    private static string Display(string? version) =>
        string.IsNullOrWhiteSpace(version) ? "an unknown version" : version;

    private static string GetCurrent()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
            return informational.Split('+')[0].Trim();
        return assembly.GetName().Version?.ToString() ?? "unknown";
    }
}
