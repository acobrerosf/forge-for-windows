using System.Reflection;

namespace Forge.App.Services;

/// <summary>The running version, as the About page shows it and the updater compares it: 0.5.1, without the "+commit" suffix.</summary>
internal static class AppVersion
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        var assembly = typeof(AppVersion).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString() ?? "";
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }
}
