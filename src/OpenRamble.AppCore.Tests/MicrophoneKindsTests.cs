using DictationCore;
using OpenRamble.AppCore.Audio;

namespace OpenRamble.AppCore.Tests;

/// <summary>
/// What each platform says about a microphone's attachment, as the four kinds the journal keeps.
/// Whatever is not named is <c>other</c>, a device that says nothing included.
/// </summary>
public sealed class MicrophoneKindsTests
{
    private static MicrophoneKind PipeWire(params (string Key, string Value)[] properties) =>
        MicrophoneKinds.FromPipeWire(properties.ToDictionary(pair => pair.Key, pair => pair.Value));

    [Fact]
    public void APipeWireSourceBecomesOneOfFourKinds()
    {
        Assert.Equal(MicrophoneKind.Bluetooth, PipeWire(("device.api", "bluez5")));
        Assert.Equal(MicrophoneKind.Bluetooth, PipeWire(("device.bus", "bluetooth")));
        Assert.Equal(MicrophoneKind.Bluetooth, PipeWire(("api.bluez5.profile", "headset-head-unit")));
        Assert.Equal(MicrophoneKind.Usb, PipeWire(("device.api", "alsa"), ("device.bus", "usb")));
        Assert.Equal(MicrophoneKind.BuiltIn, PipeWire(("device.api", "alsa"), ("device.bus", "pci")));
        Assert.Equal(MicrophoneKind.BuiltIn, PipeWire(("device.bus", "platform")));

        // A filter or a virtual source, a network one, an unknown bus, nothing at all.
        Assert.Equal(MicrophoneKind.Other, PipeWire(("node.name", "rnnoise_source"), ("media.class", "Audio/Source")));
        Assert.Equal(MicrophoneKind.Other, PipeWire(("device.bus", "firewire")));
        Assert.Equal(MicrophoneKind.Other, PipeWire());
    }

    /// <summary>A headset is Bluetooth whatever bus its adapter sits on.</summary>
    [Fact]
    public void BluetoothWinsOverTheAdaptersBus()
    {
        Assert.Equal(MicrophoneKind.Bluetooth, PipeWire(("device.api", "bluez5"), ("device.bus", "usb")));
    }

    [Theory]
    [InlineData("BTHENUM", MicrophoneKind.Bluetooth)]
    [InlineData("BTHHFENUM", MicrophoneKind.Bluetooth)]
    [InlineData("BTHLEDEVICE", MicrophoneKind.Bluetooth)]
    [InlineData(@"{1}.BTHHFENUM\{0000111e-0000-1000-8000-00805f9b34fb}_VID&0002004c", MicrophoneKind.Bluetooth)]
    [InlineData("USB", MicrophoneKind.Usb)]
    [InlineData(@"{1}.USB\VID_046D&PID_0825&MI_02\7&1A2B3C4D&0&0002", MicrophoneKind.Usb)]
    [InlineData(@"usb\vid_046d&pid_0825", MicrophoneKind.Usb)]
    [InlineData("HDAUDIO", MicrophoneKind.BuiltIn)]
    [InlineData(@"{1}.HDAUDIO\FUNC_01&VEN_10EC&DEV_0256", MicrophoneKind.BuiltIn)]
    [InlineData(@"INTELAUDIO\FUNC_01&VEN_10EC", MicrophoneKind.BuiltIn)]
    [InlineData(@"SWD\MMDEVAPI\{0.0.1.00000000}", MicrophoneKind.Other)]
    [InlineData("ROOT", MicrophoneKind.Other)]
    [InlineData("", MicrophoneKind.Other)]
    [InlineData(null, MicrophoneKind.Other)]
    public void AWindowsEndpointBecomesOneOfFourKinds(string? device, MicrophoneKind expected)
    {
        Assert.Equal(expected, MicrophoneKinds.FromWindowsDevice(device));
    }
}
