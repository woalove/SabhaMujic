using System.Collections.Concurrent;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;

namespace SabhaMujic.Server.Tests.Integration;

/// <summary>
/// Audio output selection through the whole service on Linux (real host, engine and pipe; scripted fake devices):
/// choose Dante, lose it (fallback to the default), get it back (automatic switch-back), lose everything, restart.
/// </summary>
public sealed class AudioOutputHostTests
{
    private const string Dante = "{0.0.0.00000000}.{dante-dvs}";
    private const string DanteName = "Dante Virtual Soundcard";
    private const string Secret = "admin-pass";

    private static async Task<SabhaMujic.Client.PipeSabhaClient> AdminAsync(HostHarness h)
    {
        var admin = await h.ConnectAsync();
        if (await admin.Auth.IsSetupRequiredAsync())
        {
            await admin.Auth.CompleteInitialSetupAsync("admin", Secret);
        }
        else
        {
            await admin.Auth.LoginAsync("admin", Secret);
        }

        return admin;
    }

    [Fact]
    public async Task Choose_fall_back_switch_back_and_lose_every_device_with_live_state_pushes()
    {
        await using var h = await HostHarness.StartAsync(speed: 1);
        h.Output.AddDevice(Dante, DanteName);
        var admin = await AdminAsync(h);
        var watcher = await h.ConnectAsync(); // open use: a volunteer's desktop sees it too
        var pushed = new ConcurrentQueue<PlaybackStateDto>();
        watcher.Events.PlaybackStateReceived += pushed.Enqueue;

        var devices = await admin.Admin.GetAudioOutputDevicesAsync();
        Assert.Equal([NullRealtimeOutput.DefaultDeviceId, Dante], devices.Select(d => d.Id));
        Assert.True(devices[0].IsSystemDefault);
        Assert.Equal(new AudioOutputStateDto(null, null, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok),
            (await watcher.Playback.GetStateAsync()).AudioOutput);

        // Choose Dante: Ok.
        var chosen = await admin.Admin.SetAudioOutputAsync(Dante);
        var ok = new AudioOutputStateDto(Dante, DanteName, DanteName, AudioOutputStatus.Ok);
        Assert.Equal(ok, chosen);
        await AssertEx.Eventually(() => pushed.Any(s => s.AudioOutput == ok), "the choice is pushed");

        // Dante disappears (DVS stopped): fallback to the default, playing on, pushed live.
        h.Output.RemoveDevice(Dante);
        var fallback = new AudioOutputStateDto(Dante, DanteName, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Fallback);
        await AssertEx.Eventually(() => pushed.Any(s => s.AudioOutput == fallback), "the fallback is pushed");
        var state = await watcher.Playback.GetStateAsync();
        Assert.Equal(fallback, state.AudioOutput);
        Assert.Null(state.ErrorMessage); // sound still plays: a warning, not an error

        // Dante comes back: switched back automatically.
        h.Output.AddDevice(Dante, DanteName);
        await AssertEx.Eventually(() => watcher.Playback.GetStateAsync().Result.AudioOutput == ok, "switched back to Dante");

        // Every device gone: NoDevice.
        h.Output.RemoveDevice(Dante);
        h.Output.RemoveDevice(NullRealtimeOutput.DefaultDeviceId);
        var none = new AudioOutputStateDto(Dante, DanteName, null, AudioOutputStatus.NoDevice);
        await AssertEx.Eventually(() => pushed.Any(s => s.AudioOutput == none), "no device is pushed");
        Assert.NotNull((await watcher.Playback.GetStateAsync()).ErrorMessage);

        // The default returns first: fallback again, then Dante: Ok.
        h.Output.AddDevice(NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName, makeDefault: true);
        await AssertEx.Eventually(() => watcher.Playback.GetStateAsync().Result.AudioOutput == fallback, "fallback on the returning default");
        h.Output.AddDevice(Dante, DanteName);
        await AssertEx.Eventually(() => watcher.Playback.GetStateAsync().Result.AudioOutput == ok, "back on Dante");
    }

    [Fact]
    public async Task The_choice_survives_a_restart_and_is_used_by_the_first_open()
    {
        await using var h = await HostHarness.StartAsync(speed: 1);
        var danteVisible = true;
        h.ConfigureOutput = output =>
        {
            if (danteVisible)
            {
                output.AddDevice(Dante, DanteName);
            }
        };
        await h.RestartAsync();
        var admin = await AdminAsync(h);
        await admin.Admin.SetAudioOutputAsync(Dante);

        await h.RestartAsync();
        Assert.Equal(new AudioOutputState(Dante, DanteName, Dante, DanteName, AudioOutputStatus.Ok), h.Output.OutputState);
        var client = await h.ConnectAsync();
        Assert.Equal(new AudioOutputStateDto(Dante, DanteName, DanteName, AudioOutputStatus.Ok), (await client.Playback.GetStateAsync()).AudioOutput);

        // Restarted while Dante is missing: the default plays, and the saved name is still shown.
        danteVisible = false;
        await h.RestartAsync();
        client = await h.ConnectAsync();
        Assert.Equal(new AudioOutputStateDto(Dante, DanteName, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Fallback),
            (await client.Playback.GetStateAsync()).AudioOutput);
        h.Output.AddDevice(Dante, DanteName);
        await AssertEx.Eventually(() => client.Playback.GetStateAsync().Result.AudioOutput?.Status == AudioOutputStatus.Ok, "switched back after restart");

        // Back to the Windows default: also survives a restart.
        admin = await AdminAsync(h);
        await admin.Admin.SetAudioOutputAsync(null);
        await h.RestartAsync();
        Assert.Equal(new AudioOutputState(null, null, NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok),
            h.Output.OutputState);
    }

    [Fact]
    public async Task An_unknown_device_is_NotFound_and_the_output_keeps_playing_where_it_was()
    {
        await using var h = await HostHarness.StartAsync(speed: 1);
        var admin = await AdminAsync(h);
        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetAudioOutputAsync(Dante));
        Assert.Equal(new AudioOutputStateDto(null, null, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok),
            (await admin.Playback.GetStateAsync()).AudioOutput);
        Assert.Null(await h.App.Settings.GetAsync(Server.Application.AudioOutputService.SettingsKey));
    }
}
