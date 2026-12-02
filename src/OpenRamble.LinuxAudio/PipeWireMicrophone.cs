using System.Text.Json;
using DictationCore;
using OpenRamble.AppCore.Audio;

namespace OpenRamble.LinuxAudio;

/// <summary>
/// Which kind of microphone a take recorded through, and the rate it ran at, read from one
/// <c>pw-dump</c>.
/// </summary>
/// <remarks>
/// <para>
/// The source is the one the recorder was pointed at, or the server's <c>default.audio.source</c>
/// when it was pointed at nothing or at a name that is gone - the fallback <c>pw-record</c> itself
/// takes. A source that is a filter in front of a real microphone (noise suppression, an echo
/// canceller) is <c>other</c>: its own properties name no bus, and following the chain is not
/// worth a second guess.
/// </para>
/// <para>
/// The rate is the node's negotiated <c>Format</c>, which a running node has; a node's
/// <c>audio.rate</c> property stands in when it does not. Neither - no rate. Nothing found at all
/// is <c>null</c>: an unknown microphone, never a guessed one.
/// </para>
/// </remarks>
public static class PipeWireMicrophone
{
    /// <exception cref="JsonException">The dump is not JSON.</exception>
    public static TakeMicrophone? Resolve(string json, string? target)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) { return null; }

        var sources = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var devices = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? fallback = null;
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { continue; }

            if (item.TryGetProperty("metadata", out JsonElement metadata) && metadata.ValueKind == JsonValueKind.Array)
            {
                fallback ??= DefaultSource(metadata);
                continue;
            }

            if (Props(item) is not { } props) { continue; }

            if (Text(props, "media.class") == "Audio/Device" && item.TryGetProperty("id", out JsonElement id))
            {
                devices[id.GetRawText()] = props;
            }
            else if (Text(props, "media.class") is { } mediaClass
                && (mediaClass == "Audio/Source" || mediaClass.StartsWith("Audio/Source/", StringComparison.Ordinal))
                && Text(props, "node.name") is { Length: > 0 } name)
            {
                sources.TryAdd(name, item);
            }
        }

        JsonElement node;
        if (!((target is not null && sources.TryGetValue(target, out node))
            || (fallback is not null && sources.TryGetValue(fallback, out node))))
        {
            return null;
        }

        JsonElement nodeProps = Props(node)!.Value;
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (nodeProps.TryGetProperty("device.id", out JsonElement deviceId)
            && devices.TryGetValue(deviceId.GetRawText(), out JsonElement deviceProps))
        {
            Merge(merged, deviceProps);
        }

        // The node's own word over its device's.
        Merge(merged, nodeProps);
        return new TakeMicrophone(MicrophoneKinds.FromPipeWire(merged), Rate(node, nodeProps));
    }

    private static JsonElement? Props(JsonElement item) =>
        item.TryGetProperty("info", out JsonElement info)
        && info.ValueKind == JsonValueKind.Object
        && info.TryGetProperty("props", out JsonElement props)
        && props.ValueKind == JsonValueKind.Object
            ? props
            : null;

    /// <summary>The name in <c>default.audio.source</c>, whose value is <c>{"name": …}</c>.</summary>
    private static string? DefaultSource(JsonElement metadata)
    {
        foreach (JsonElement entry in metadata.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || Text(entry, "key") != "default.audio.source"
                || !entry.TryGetProperty("value", out JsonElement value))
            {
                continue;
            }

            // Usually an object; older servers hand the same JSON over as a string.
            if (value.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using JsonDocument inner = JsonDocument.Parse(value.GetString()!);
                    return inner.RootElement.ValueKind == JsonValueKind.Object ? Text(inner.RootElement, "name") : null;
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return value.ValueKind == JsonValueKind.Object ? Text(value, "name") : null;
        }

        return null;
    }

    private static int? Rate(JsonElement node, JsonElement props)
    {
        if (node.TryGetProperty("info", out JsonElement info)
            && info.TryGetProperty("params", out JsonElement parameters)
            && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("Format", out JsonElement formats)
            && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement format in formats.EnumerateArray())
            {
                if (format.ValueKind == JsonValueKind.Object
                    && format.TryGetProperty("rate", out JsonElement rate)
                    && Positive(rate) is { } value)
                {
                    return value;
                }
            }
        }

        return props.TryGetProperty("audio.rate", out JsonElement declared) ? Positive(declared) : null;
    }

    private static int? Positive(JsonElement value)
    {
        int number = 0;
        bool parsed = (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number))
            || (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number));
        return parsed && number > 0 ? number : null;
    }

    private static void Merge(Dictionary<string, string> into, JsonElement props)
    {
        foreach (JsonProperty property in props.EnumerateObject())
        {
            into[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : property.Value.GetRawText();
        }
    }

    private static string? Text(JsonElement props, string key) =>
        props.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
