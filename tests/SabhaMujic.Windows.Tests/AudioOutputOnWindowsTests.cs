using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using SabhaMujic.Audio.Mixing;
using SabhaMujic.Audio.Windows;
using SabhaMujic.Contracts;
using SabhaMujic.Server.Api;
using SabhaMujic.Server.Application;
using SabhaMujic.Server.Hosting;
using Xunit.Abstractions;

namespace SabhaMujic.Windows.Tests;

/// <summary>
/// Audio output selection against real WASAPI endpoints, through the whole service (host, engine, ApiSession). Must pass
/// on a CI runner with zero or one render endpoint: what can only be checked with a device is skipped (and logged)
/// without one. Fallback/switch-back with a real Dante Virtual Soundcard is a manual checklist item.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AudioOutputOnWindowsTests(ITestOutputHelper output)
{
    private const string Secret = "admin-pass-1";

    private async Task<(SabhaHost Host, ApiSession Admin, WindowsTestSupport.TempProgramDataDir Dir)> StartAsync()
    {
        var dir = WindowsTestSupport.NewProgramDataDir();
        var loggers = LoggerFactory.Create(b => b.AddProvider(new TestOutputLoggerProvider(output)).SetMinimumLevel(LogLevel.Information));
        var host = await SabhaHost.StartAsync(new SabhaHostOptions
        {
            DataRoot = dir.Path,
            OutputFactory = () => new WasapiOutput(),
            StartPipe = false,
            Server = new ServerOptions { SecretHashIterations = 1_000 },
            LoggerFactory = loggers,
        });
        Assert.True(await host.App.Auth.EnsureInitialAdminAsync("admin", Secret));
        var admin = host.App.CreateSession(ClientKind.Desktop, "windows-test");
        await admin.LoginAsync("admin", Secret);
        return (host, admin, dir);
    }

    [Fact]
    public async Task Enumeration_does_not_throw_and_every_listed_id_is_accepted()
    {
        var (host, admin, dir) = await StartAsync();
        using var _ = dir;
        await using var __ = host;

        var devices = await admin.GetAudioOutputDevicesAsync();
        output.WriteLine($"{devices.Count} render endpoint(s):");
        foreach (var device in devices)
        {
            output.WriteLine($"  {(device.IsSystemDefault ? "*" : " ")} {device.Name} [{device.Id}]");
        }

        Assert.True(devices.Count(d => d.IsSystemDefault) <= 1);
        if (devices.Count > 0)
        {
            Assert.True(devices[0].IsSystemDefault || devices.All(d => !d.IsSystemDefault), "the default device is listed first");
        }

        foreach (var device in devices)
        {
            var state = await admin.SetAudioOutputAsync(device.Id);
            output.WriteLine($"  chose {device.Name}: {state.Status} on {state.ActiveDeviceName ?? "(none)"}; format {((WasapiOutput)host.Output).ActiveFormat}");
            Assert.Equal(device.Id, state.PreferredDeviceId, ignoreCase: true);
            await EventuallyAsync(async () => (await admin.GetStateAsync()).AudioOutput == state, "the playback state reports the choice");
        }

        var followDefault = await admin.SetAudioOutputAsync(null);
        Assert.Null(followDefault.PreferredDeviceId);
        Assert.Equal(devices.Count == 0 ? AudioOutputStatus.NoDevice : AudioOutputStatus.Ok, followDefault.Status);
    }

    [Fact]
    public async Task A_bogus_id_is_NotFound_and_changes_nothing()
    {
        var (host, admin, dir) = await StartAsync();
        using var _ = dir;
        await using var __ = host;
        var before = await admin.GetStateAsync();

        var error = await Assert.ThrowsAsync<SabhaMujicException>(() => admin.SetAudioOutputAsync("{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}"));
        Assert.Equal(ErrorCode.NotFound, error.Code);
        Assert.Equal(before.AudioOutput, (await admin.GetStateAsync()).AudioOutput);
        Assert.Null(await host.App.Settings.GetAsync(AudioOutputService.SettingsKey));
    }

    [Fact]
    public async Task Choosing_the_default_endpoint_plays_on_it()
    {
        var (host, admin, dir) = await StartAsync();
        using var _ = dir;
        await using var __ = host;
        var devices = await admin.GetAudioOutputDevicesAsync();
        if (devices.FirstOrDefault(d => d.IsSystemDefault) is not { } defaultDevice)
        {
            output.WriteLine("No default render endpoint on this machine: nothing to play on (skipped).");
            Assert.Equal(AudioOutputStatus.NoDevice, (await admin.GetStateAsync()).AudioOutput?.Status);
            return;
        }

        var state = await admin.SetAudioOutputAsync(defaultDevice.Id);
        Assert.Equal(AudioOutputStatus.Ok, state.Status);
        Assert.Equal(defaultDevice.Name, state.ActiveDeviceName);

        // And the device really pulls audio when chosen by id (a standalone output with a counting source).
        var counter = new CountingProvider(new CrossfadeMixer());
        using var wasapi = new WasapiOutput();
        wasapi.SetPreferredDevice(defaultDevice.Id, defaultDevice.Name);
        wasapi.Init(counter);
        wasapi.Play();
        await Task.Delay(1500);
        output.WriteLine($"{defaultDevice.Name}: {wasapi.OutputState.Status}, pulled {counter.Frames} frames in 1.5 s; format {wasapi.ActiveFormat}");
        Assert.Equal(AudioOutputStatus.Ok, wasapi.OutputState.Status);
        Assert.True(counter.Frames > 24_000, $"only {counter.Frames} frames pulled");
        wasapi.Stop();
    }

    /// <summary>The mix format of every endpoint is adapted without throwing (Dante-like formats are covered on Linux).</summary>
    [Fact]
    public void Every_endpoint_mix_format_is_adapted()
    {
        NAudio.CoreAudioApi.MMDeviceEnumerator enumerator;
        NAudio.CoreAudioApi.MMDeviceCollection endpoints;
        try
        {
            enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            endpoints = enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active);
        }
        catch (System.Runtime.InteropServices.COMException ex) // includes CoreAudioException
        {
            output.WriteLine($"Windows audio is unavailable here ({ex.Message}): nothing to adapt (skipped).");
            return;
        }

        using var _ = enumerator;
        using var __ = endpoints;
        output.WriteLine($"{endpoints.Count} active render endpoint(s).");
        foreach (var device in endpoints)
        {
            using (device)
            {
                using var client = device.CreateAudioClient();
                WaveFormat mix = client.MixFormat;
                var (wave, description) = WasapiOutput.AdaptToDevice(new CrossfadeMixer(), mix);
                output.WriteLine($"{device.FriendlyName}: mix {mix} -> {description}");
                Assert.Equal(mix.Channels, wave.WaveFormat.Channels);
                var buffer = new byte[wave.WaveFormat.BlockAlign * 480];
                Assert.Equal(buffer.Length, wave.Read(buffer));
            }
        }
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting: " + because);
            await Task.Delay(20);
        }
    }

    private sealed class CountingProvider(ISampleProvider inner) : ISampleProvider
    {
        private long _samples;

        public long Frames => Interlocked.Read(ref _samples) / 2;

        public WaveFormat WaveFormat => inner.WaveFormat;

        public int Read(Span<float> buffer)
        {
            int n = inner.Read(buffer);
            Interlocked.Add(ref _samples, n);
            return n;
        }
    }
}
