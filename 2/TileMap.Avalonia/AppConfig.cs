using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TileMapAvalonia;

/// <summary>
/// Reads optional API credentials from environment variables first, then from
/// a local .env file next to the project. Values never appear in logs and the
/// .env file is excluded from Git. Missing keys simply disable their layer.
/// </summary>
public sealed class AppConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    private AppConfig(string directory)
    {
        Directory = directory;
    }

    public string Directory { get; }

    public string EnvPath => Path.Combine(Directory, ".env");

    public static AppConfig Load(string projectDirectory)
    {
        string directory = Path.GetFullPath(projectDirectory);
        var config = new AppConfig(directory);

        string envPath = Path.Combine(directory, ".env");
        if (!File.Exists(envPath))
        {
            return config;
        }

        try
        {
            foreach (string line in File.ReadLines(envPath))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || !trimmed.Contains('='))
                {
                    continue;
                }

                int index = trimmed.IndexOf('=');
                string key = trimmed[..index].Trim();
                string value = trimmed[(index + 1)..].Trim().Trim('"', '\'');
                if (key.Length > 0 && value.Length > 0)
                {
                    config._values[key] = value;
                }
            }
        }
        catch
        {
            // Unreadable .env simply behaves as "no local keys".
        }

        return config;
    }

    /// <summary>Returns a configured value, preferring the real environment.</summary>
    public string? Get(string key)
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        return _values.TryGetValue(key, out string? value) && value.Length > 0 ? value : null;
    }

    public bool Has(string key) => Get(key) != null;

    /// <summary>True when the key comes from the process environment rather than .env.</summary>
    public bool IsExternal(string key) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key));

    /// <summary>Value stored in the local .env only (what the POWER UP panel edits).</summary>
    public string GetLocal(string key) =>
        _values.TryGetValue(key, out string? value) ? value : string.Empty;

    /// <summary>Writes the given owner-supplied keys to the local .env (owner-only permissions).</summary>
    public void SaveLocal(IReadOnlyDictionary<string, string> updates)
    {
        foreach (KeyValuePair<string, string> pair in updates)
        {
            string value = pair.Value.Trim();
            if (value.Length == 0)
            {
                _values.Remove(pair.Key);
            }
            else
            {
                _values[pair.Key] = value;
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine("# QTV // God's Eye — local secrets. Ignored by Git, never commit.");
        builder.AppendLine("# Values are owner-supplied and stored with owner-only permissions.");
        foreach (KeyValuePair<string, string> pair in _values)
        {
            builder.Append(pair.Key).Append('=').AppendLine(pair.Value);
        }

        string? existing = null;
        if (File.Exists(EnvPath))
        {
            try
            {
                existing = File.ReadAllText(EnvPath);
            }
            catch
            {
                existing = null;
            }
        }

        if (existing != null && existing.Contains("# QTV // God's Eye — local secrets", StringComparison.Ordinal))
        {
            var owned = new StringBuilder();
            foreach (string line in existing.Replace("\r\n", "\n").Split('\n'))
            {
                if (line.StartsWith('#') || line.Trim().Length == 0)
                {
                    owned.AppendLine(line);
                }
                else if (line.Contains('='))
                {
                    int index = line.IndexOf('=');
                    string key = line[..index].Trim();
                    if (key.Length > 0 && _values.TryGetValue(key, out string? value))
                    {
                        owned.Append(key).Append('=').AppendLine(value);
                    }
                }
            }

            // Append keys that were not present in the file yet.
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in existing.Split('\n'))
            {
                int index = line.IndexOf('=');
                if (index > 0 && !line.TrimStart().StartsWith('#'))
                {
                    written.Add(line[..index].Trim());
                }
            }

            foreach (KeyValuePair<string, string> pair in _values)
            {
                if (!written.Contains(pair.Key))
                {
                    owned.Append(pair.Key).Append('=').AppendLine(pair.Value);
                }
            }

            builder = owned;
        }

        File.WriteAllText(EnvPath, builder.ToString(), new UTF8Encoding(false));
        TryRestrictPermissions(EnvPath);
    }

    private static void TryRestrictPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best-effort: filesystem may not support Unix modes.
        }
    }
}
