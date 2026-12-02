using DictationCore;

namespace OpenRamble.AppCore.Audio;

/// <summary>
/// What each platform says about how a microphone is attached, as the four kinds the journal keeps.
/// </summary>
/// <remarks>
/// The port of upstream's <c>MicrophoneKind(transport:)</c>, which reads Core Audio's transport
/// type. Neither PipeWire nor Windows has one number for it, so each gets its own reading here.
/// Pure: the caller asks the system, and these only decide. Whatever is not recognized is
/// <see cref="MicrophoneKind.Other"/>.
/// </remarks>
public static class MicrophoneKinds
{
    /// <summary>
    /// A PipeWire source, from its node's properties merged with its device's.
    /// </summary>
    /// <remarks>
    /// <c>device.api</c> = <c>bluez5</c> or any <c>api.bluez5.*</c> key is a Bluetooth headset
    /// whatever its bus says. Otherwise <c>device.bus</c> decides: <c>usb</c>, or <c>pci</c> /
    /// <c>platform</c> for the machine's own audio - the HDA codec or the SoC's, which is what
    /// Core Audio calls built-in, a headset in the analog jack included. A filter, a virtual
    /// source or a network one has no bus and is <c>other</c>.
    /// </remarks>
    public static MicrophoneKind FromPipeWire(IReadOnlyDictionary<string, string> properties)
    {
        if (Value(properties, "device.api") == "bluez5"
            || Value(properties, "device.bus") == "bluetooth"
            || properties.Keys.Any(key => key.StartsWith("api.bluez5.", StringComparison.Ordinal)))
        {
            return MicrophoneKind.Bluetooth;
        }

        return Value(properties, "device.bus") switch
        {
            "usb" => MicrophoneKind.Usb,
            "pci" or "platform" => MicrophoneKind.BuiltIn,
            _ => MicrophoneKind.Other,
        };
    }

    /// <summary>
    /// A Windows capture endpoint, from the enumerator that found its device: either the bare
    /// enumerator name (<c>USB</c>, <c>BTHENUM</c>) or a device instance ID that begins with it,
    /// with or without the endpoint's <c>{1}.</c> prefix (<c>{1}.USB\VID_…</c>).
    /// </summary>
    /// <remarks>
    /// <c>BTHENUM</c> carries a Bluetooth headset's audio, <c>BTHHFENUM</c> its hands-free
    /// profile and <c>BTHLEDEVICE</c> LE Audio. <c>HDAUDIO</c> and <c>INTELAUDIO</c> are the
    /// machine's own codec. Not verified on hardware: anything else, or nothing, is <c>other</c>.
    /// </remarks>
    public static MicrophoneKind FromWindowsDevice(string? enumeratorOrInstanceId)
    {
        if (string.IsNullOrWhiteSpace(enumeratorOrInstanceId)) { return MicrophoneKind.Other; }

        string id = enumeratorOrInstanceId.Trim();
        if (id.StartsWith('{') && id.IndexOf("}.", StringComparison.Ordinal) is int close and > 0)
        {
            id = id[(close + 2)..];
        }

        int slash = id.IndexOf('\\');
        string enumerator = (slash >= 0 ? id[..slash] : id).ToUpperInvariant();
        return enumerator switch
        {
            "BTHENUM" or "BTHHFENUM" or "BTHLEDEVICE" or "BTHLE" => MicrophoneKind.Bluetooth,
            "USB" => MicrophoneKind.Usb,
            "HDAUDIO" or "INTELAUDIO" => MicrophoneKind.BuiltIn,
            _ => MicrophoneKind.Other,
        };
    }

    private static string? Value(IReadOnlyDictionary<string, string> properties, string key) =>
        properties.TryGetValue(key, out string? value) ? value : null;
}
