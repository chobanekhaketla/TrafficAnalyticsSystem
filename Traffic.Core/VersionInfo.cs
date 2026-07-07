using System.Reflection;

namespace Traffic.Core;

public static class VersionInfo
{
    public static string AssemblyVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";

    public const int CurrentSchemaVersion = 1;
}
