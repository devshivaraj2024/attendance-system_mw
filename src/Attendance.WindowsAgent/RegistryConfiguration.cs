using Microsoft.Win32;

namespace Attendance.WindowsAgent;

/// <summary>
/// Overlays HKLM\SOFTWARE\Attendance\Agent onto the configuration.
///
/// This is where the MSI puts the per-organisation settings, because Windows
/// Installer can write registry values declaratively but cannot author JSON
/// without a custom-action DLL. Layering it over agent.config.json keeps the
/// file useful for defaults and manual edits while letting a GPO/Intune push
/// set the server URL and install key with no scripting.
/// </summary>
public static class RegistryConfiguration
{
    public const string KeyPath = @"SOFTWARE\Attendance\Agent";

    /// <summary>Registry value name -> configuration key.</summary>
    private static readonly Dictionary<string, string> Mappings = new()
    {
        ["ApiBaseUrl"] = "Agent:ApiBaseUrl",
        ["InstallKey"] = "Agent:InstallKey",
        ["ApiKey"] = "Agent:ApiKey",
        ["RetryIntervalSeconds"] = "Agent:RetryIntervalSeconds",
        ["HeartbeatMinutes"] = "Agent:HeartbeatMinutes",
        ["BatchSize"] = "Agent:BatchSize",
        ["MaxQueuedEvents"] = "Agent:MaxQueuedEvents",
        ["DataDirectory"] = "Agent:DataDirectory",
    };

    public static Dictionary<string, string?> Read()
    {
        var result = new Dictionary<string, string?>();

        // The agent is 64-bit and the MSI writes to the 64-bit view, so pin the
        // view explicitly rather than depending on registry redirection.
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(KeyPath);

        if (key is null) return result;

        foreach (var (valueName, configKey) in Mappings)
        {
            if (key.GetValue(valueName) is not string value) continue;

            // The MSI writes an empty string for a property the deployment left
            // unset. Treating that as a real value would override a good default
            // in agent.config.json with nothing.
            if (string.IsNullOrWhiteSpace(value)) continue;

            result[configKey] = value.Trim();
        }

        return result;
    }
}
