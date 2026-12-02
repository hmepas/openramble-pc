using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DictationCore;

namespace OpenRamble.AppCore;

/// <summary>
/// Versioned, quarantine-safe storage for voice snippets.
///
/// Follows the exact safety rule of <see cref="ReplacementsStore"/>: unreadable data or data
/// written by a newer version is never overwritten. Unlike the dictionary there is no
/// pre-version bare-array format to read - snippets were born versioned.
/// </summary>
public sealed class SnippetsStore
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

    public SnippetsStore(string path, Func<DateTimeOffset>? now = null)
    {
        this.path = path;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <param name="Problem">Not <c>null</c> - the snippets cannot be written.</param>
    public sealed record Load(IReadOnlyList<VoiceSnippet> Snippets, ReplacementsStore.Problem? Problem);

    private sealed record Envelope(int Version, IReadOnlyList<VoiceSnippet> Items);

    /// <summary>Version number only, read first - see <see cref="ReplacementsStore"/>.</summary>
    private sealed record VersionProbe(int Version);

    public Load Read()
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
            return new Load([], new ReplacementsStore.Problem.Unreadable(Quarantine(data)));
        }

        if (probe.Version > CurrentVersion)
        {
            return new Load([], new ReplacementsStore.Problem.WrittenByNewerVersion(probe.Version));
        }

        Envelope? envelope = TryDeserialize<Envelope>(data);
        if (envelope?.Items is null)
        {
            return new Load([], new ReplacementsStore.Problem.Unreadable(Quarantine(data)));
        }

        return new Load(envelope.Items, null);
    }

    public void Save(IReadOnlyList<VoiceSnippet> snippets)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(
            new Envelope(CurrentVersion, snippets),
            SerializerOptions);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, data);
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
