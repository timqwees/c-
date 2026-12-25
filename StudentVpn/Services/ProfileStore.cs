using System.Text.Json;
using StudentVpn.Models;

namespace StudentVpn.Services;

public sealed class ProfileStore
{
    const string FileName = "vpn-profiles.json";
    static readonly SemaphoreSlim FileLock = new(1, 1);
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    readonly string filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        FileName);

    public async Task<IReadOnlyList<VpnProfile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await FileLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(filePath))
                return Array.Empty<VpnProfile>();

            await using var stream = File.OpenRead(filePath);
            return await JsonSerializer.DeserializeAsync<List<VpnProfile>>(
                stream, JsonOptions, cancellationToken) ?? [];
        }
        catch (JsonException)
        {
            // Do not lose the rest of the application when an interrupted write
            // leaves a damaged profile file.
            try
            {
                var backup = $"{filePath}.broken-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(filePath, backup, overwrite: true);
            }
            catch
            {
                // The caller can still continue with an empty profile list.
            }
            return Array.Empty<VpnProfile>();
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task SaveAsync(
        IEnumerable<VpnProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        await FileLock.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var temporaryPath = $"{filePath}.tmp";
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(
                    stream, profiles.ToList(), JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            FileLock.Release();
        }
    }
}
