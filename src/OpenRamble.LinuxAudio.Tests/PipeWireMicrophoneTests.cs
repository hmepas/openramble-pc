using System.Text.Json;
using DictationCore;

namespace OpenRamble.LinuxAudio.Tests;

/// <summary>
/// The take's microphone from one <c>pw-dump</c>: the source the recorder was pointed at, or the
/// server's default, its kind from the node and its device, and the rate it is running at.
/// </summary>
public sealed class PipeWireMicrophoneTests
{
    /// <summary>
    /// A trimmed dump: a USB headset whose bus is only on its device, a running Bluetooth headset,
    /// a laptop's own microphone that says <c>audio.rate</c> only, a noise filter, and the default.
    /// </summary>
    private const string Dump = """
        [
          { "id": 0, "type": "PipeWire:Interface:Metadata", "props": { "metadata.name": "default" },
            "metadata": [
              { "subject": 0, "key": "default.configured.audio.source", "type": "Spa:String:JSON",
                "value": { "name": "alsa_input.usb-headset.mono-fallback" } },
              { "subject": 0, "key": "default.audio.source", "type": "Spa:String:JSON",
                "value": { "name": "bluez_input.AA_BB_CC_DD_EE_FF.0" } } ] },
          { "id": 59, "type": "PipeWire:Interface:Device", "info": { "props": {
              "media.class": "Audio/Device", "device.api": "alsa", "device.bus": "usb",
              "device.name": "alsa_card.usb-headset" } } },
          { "id": 64, "type": "PipeWire:Interface:Node", "info": {
              "props": { "media.class": "Audio/Source", "node.name": "alsa_input.usb-headset.mono-fallback",
                "device.id": 59, "device.api": "alsa" },
              "params": { "Format": [ { "mediaType": "audio", "format": "S16LE", "rate": 48000, "channels": 1 } ] } } },
          { "id": 70, "type": "PipeWire:Interface:Node", "info": {
              "props": { "media.class": "Audio/Source", "node.name": "bluez_input.AA_BB_CC_DD_EE_FF.0",
                "device.api": "bluez5", "api.bluez5.profile": "headset-head-unit", "audio.rate": 16000 },
              "params": { "Format": [ { "rate": 16000 } ] } } },
          { "id": 71, "type": "PipeWire:Interface:Node", "info": {
              "props": { "media.class": "Audio/Source", "node.name": "alsa_input.pci-0000_00_1f.3.analog-stereo",
                "device.bus": "pci", "audio.rate": "44100" },
              "params": { "Format": [] } } },
          { "id": 37, "type": "PipeWire:Interface:Node", "info": {
              "props": { "media.class": "Audio/Source", "node.name": "rnnoise_source" } } }
        ]
        """;

    [Fact]
    public void TheChosenSourceIsReadWithItsDevicesBusAndItsRunningRate()
    {
        Assert.Equal(
            new TakeMicrophone(MicrophoneKind.Usb, 48_000),
            PipeWireMicrophone.Resolve(Dump, "alsa_input.usb-headset.mono-fallback"));
    }

    /// <summary>No choice, or a choice that is gone: the server's default, as the recorder falls back.</summary>
    [Fact]
    public void NoTargetOrAMissingOneIsTheServersDefault()
    {
        var headset = new TakeMicrophone(MicrophoneKind.Bluetooth, 16_000);
        Assert.Equal(headset, PipeWireMicrophone.Resolve(Dump, null));
        Assert.Equal(headset, PipeWireMicrophone.Resolve(Dump, "alsa_input.unplugged"));
    }

    [Fact]
    public void ADeclaredRateStandsInForANodeThatIsNotRunning()
    {
        Assert.Equal(
            new TakeMicrophone(MicrophoneKind.BuiltIn, 44_100),
            PipeWireMicrophone.Resolve(Dump, "alsa_input.pci-0000_00_1f.3.analog-stereo"));
    }

    /// <summary>A filter in front of a microphone names no bus and no rate: other, rate unknown.</summary>
    [Fact]
    public void AFilteredSourceIsOtherWithoutARate()
    {
        Assert.Equal(new TakeMicrophone(MicrophoneKind.Other, null), PipeWireMicrophone.Resolve(Dump, "rnnoise_source"));
    }

    /// <summary>Nothing found is an unknown microphone, never a guessed one.</summary>
    [Fact]
    public void NoSourceAtAllIsUnknown()
    {
        Assert.Null(PipeWireMicrophone.Resolve("[]", null));
        Assert.Null(PipeWireMicrophone.Resolve("{}", "anything"));
        Assert.ThrowsAny<JsonException>(() => PipeWireMicrophone.Resolve("not json", null));
    }
}
