using System.IO;
using System.Text.Json;

namespace ApplicationUpdater.Helpers;

/// <summary>Runs a PowerShell command and optionally parses JSON (object or array).</summary>
public static class PowerShellRunner
{
    private static string? _cachedExe;

    public static string Executable
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_cachedExe) && File.Exists(_cachedExe))
                return _cachedExe;

            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pwsh = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
            _cachedExe = File.Exists(pwsh) ? pwsh : "powershell.exe";
            return _cachedExe;
        }
    }

    public static async Task<ProcessResult> RunCommandAsync(
        string command,
        CancellationToken ct,
        int timeoutSeconds = 120)
    {
        return await ProcessRunner.RunAsync(
            Executable,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command],
            ct,
            timeoutSeconds).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses JSON that may be a single object or an array of objects.
    /// Returns an empty list when the payload is blank or invalid.
    /// </summary>
    public static IReadOnlyList<JsonElement> ParseArrayOrObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        var trimmed = json.Trim();
        // PowerShell sometimes writes a warning before JSON
        var startObj = trimmed.IndexOf('{');
        var startArr = trimmed.IndexOf('[');
        if (startObj < 0 && startArr < 0)
            return [];

        if (startArr >= 0 && (startObj < 0 || startArr < startObj))
            trimmed = trimmed[startArr..];
        else if (startObj >= 0)
            trimmed = trimmed[startObj..];

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return [doc.RootElement.Clone()];
        }
        catch
        {
            // ignore malformed
        }

        return [];
    }

    public static string? GetString(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (el.ValueKind == JsonValueKind.Object &&
                el.TryGetProperty(name, out var prop))
            {
                return prop.ValueKind switch
                {
                    JsonValueKind.String => prop.GetString(),
                    JsonValueKind.Number => prop.ToString(),
                    JsonValueKind.True => "True",
                    JsonValueKind.False => "False",
                    JsonValueKind.Null => null,
                    _ => prop.ToString()
                };
            }
        }

        return null;
    }
}
