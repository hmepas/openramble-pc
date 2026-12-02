using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DictationCore;

namespace OpenRamble.AppCore;

/// <summary>
/// The named local voiceprints, in <c>voiceprints.json</c> (upstream <c>VoiceprintStore</c>).
/// </summary>
/// <remarks>
/// Versioned and quarantine-safe by the rule of <see cref="ReplacementsStore"/>: unreadable data
/// or data written by a newer version is never overwritten. Upstream writes a bare array; here it
/// is born versioned, as <see cref="SnippetsStore"/> was. The file stays on this machine: nothing
/// reads it but this class, and its contents are never logged.
/// </remarks>
public sealed class VoiceprintStore
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string path;
    private readonly Func<DateTimeOffset> now;

    public VoiceprintStore(string path, Func<DateTimeOffset>? now = null)
    {
        this.path = path;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <param name="Problem">Not <c>null</c> - the voiceprints cannot be written.</param>
    public sealed record Load(IReadOnlyList<Voiceprint> Voiceprints, ReplacementsStore.Problem? Problem);

    private sealed record Envelope(int Version, IReadOnlyList<Voiceprint> Items);

    /// <summary>Version number only, read first - see <see cref="ReplacementsStore"/>.</summary>
    private sealed record VersionProbe(int Version);

    public Load Read() => Read(setAsideUnreadable: true);

    /// <summary>
    /// The saved voiceprints without writing anything, for the command line, which only reads
    /// them: none when the file is missing, cannot be read, or was written by a newer version.
    /// Unreadable data is left for the app to set aside.
    /// </summary>
    public IReadOnlyList<Voiceprint> ReadOnly()
    {
        try
        {
            return Read(setAsideUnreadable: false).Voiceprints;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private Load Read(bool setAsideUnreadable)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return new Load([], null);
        }
        catch (DirectoryNotFoundException)
        {
            return new Load([], null);
        }

        VersionProbe? probe = TryDeserialize<VersionProbe>(data);
        if (probe is null || probe.Version < 1)
        {
            return new Load([], new ReplacementsStore.Problem.Unreadable(setAsideUnreadable ? Quarantine(data) : path));
        }

        if (probe.Version > CurrentVersion)
        {
            return new Load([], new ReplacementsStore.Problem.WrittenByNewerVersion(probe.Version));
        }

        Envelope? envelope = TryDeserialize<Envelope>(data);
        if (envelope?.Items is null || envelope.Items.Any(item => item?.Name is null || item.Embedding is null))
        {
            return new Load([], new ReplacementsStore.Problem.Unreadable(setAsideUnreadable ? Quarantine(data) : path));
        }

        return new Load(envelope.Items, null);
    }

    public void Save(IReadOnlyList<Voiceprint> voiceprints)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(
            new Envelope(CurrentVersion, voiceprints),
            SerializerOptions);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string staging = path + ".new";
        File.WriteAllBytes(staging, data);
        File.Move(staging, path, overwrite: true);
    }

    private static T? TryDeserialize<T>(byte[] data)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>A copy, never a move: the rescue must not lose the data itself.</summary>
    private string Quarantine(byte[] data)
    {
        string stamp = now().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string quarantinePath = $"{path}.unreadable.{stamp}";
        File.WriteAllBytes(quarantinePath, data);
        return quarantinePath;
    }
}
