using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.Tests.Fakes;
using SabhaMujic.Desktop.ViewModels;
using SabhaMujic.Desktop.ViewModels.Admin;
using SabhaMujic.Desktop.ViewModels.Demo;
using SabhaMujic.Desktop.ViewModels.Infrastructure;
using static SabhaMujic.Desktop.Tests.TestHelpers;

namespace SabhaMujic.Desktop.Tests;

public class AudioOutputPageTests
{
    private static readonly AudioOutputDeviceDto Speakers = new("spk", "Speakers (Realtek(R) Audio)", IsSystemDefault: true);
    private static readonly AudioOutputDeviceDto Dante = new("dvs", "Dante Virtual Soundcard (x64)", IsSystemDefault: false);

    private readonly FakeSabhaClient _client = new();
    private readonly TestUi _ui = new();
    private readonly AudioOutputAdminViewModel _vm;

    public AudioOutputPageTests()
    {
        _client.Admin.AudioDevices.AddRange([Speakers, Dante]);
        SetServiceState(new AudioOutputStateDto(null, null, Speakers.Name, AudioOutputStatus.Ok));
        _vm = new AudioOutputAdminViewModel(_client, _ui.Services);
    }

    private void SetServiceState(AudioOutputStateDto state) =>
        _client.Playback.State = _client.Playback.State with { AudioOutput = state };

    [Fact]
    public async Task Lists_windows_default_first_then_every_device_marking_the_system_default()
    {
        await _vm.LoadAsync();

        Assert.Equal(
            [AudioOutputText.WindowsDefault, Speakers.Name, Dante.Name],
            _vm.Choices.Select(c => c.Name));
        Assert.Equal([null, "spk", "dvs"], _vm.Choices.Select(c => c.DeviceId));
        Assert.Equal("Now: Speakers (Realtek(R) Audio)", _vm.Choices[0].Detail);
        Assert.Equal("Current Windows default · Playing now", _vm.Choices[1].Detail); // matched by name: no active id
        Assert.False(_vm.Choices[2].HasDetail);
        Assert.Equal([true, false, false], _vm.Choices.Select(c => c.IsSelected));
        Assert.Equal("Playing on Speakers (Realtek(R) Audio).", _vm.StatusText);
    }

    [Fact]
    public async Task Choosing_a_device_applies_it_at_once()
    {
        await _vm.LoadAsync();

        _vm.Choices[2].IsSelected = true; // the radio button

        Assert.Equal("dvs", Assert.Single(_client.CallsTo("SetAudioOutputAsync")).Args[0]);
        Assert.Equal([false, false, true], _vm.Choices.Select(c => c.IsSelected));
        Assert.Equal("Playing on Dante Virtual Soundcard (x64).", _vm.StatusText);
        Assert.Equal("Playing now", _vm.Choices[2].Detail);
        Assert.Equal("Current Windows default", _vm.Choices[1].Detail);

        _vm.Choices[0].IsSelected = true; // back to following Windows
        Assert.Null(_client.CallsTo("SetAudioOutputAsync").Last().Args[0]);
        Assert.Equal([true, false, false], _vm.Choices.Select(c => c.IsSelected));
    }

    [Fact]
    public async Task A_failed_choice_puts_the_selection_back()
    {
        await _vm.LoadAsync();
        _client.Admin.Fail = m => m == "SetAudioOutputAsync" ? new SabhaMujicException(ErrorCode.NotFound, "gone") : null;

        _vm.Choices[2].IsSelected = true;

        Assert.Equal([true, false, false], _vm.Choices.Select(c => c.IsSelected));
        Assert.Equal(ErrorMessages.For(ErrorCode.NotFound), _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_chosen_device_that_is_missing_stays_listed_as_not_connected()
    {
        _client.Admin.AudioDevices.Remove(Dante);
        SetServiceState(new AudioOutputStateDto("dvs", Dante.Name, Speakers.Name, AudioOutputStatus.Fallback));

        await _vm.LoadAsync();

        var missing = _vm.Choices.Last();
        Assert.Equal("Dante Virtual Soundcard (x64) (not connected)", missing.Name);
        Assert.False(missing.IsConnected);
        Assert.True(missing.IsSelected);
        Assert.Equal(3, _vm.Choices.Count);
        Assert.True(_vm.IsFallback);
        Assert.Equal(
            "Dante Virtual Soundcard (x64) isn't available, so playing on Speakers (Realtek(R) Audio). It'll switch back automatically.",
            _vm.StatusText);

        missing.IsSelected = true; // already the choice: nothing to send
        Assert.Empty(_client.CallsTo("SetAudioOutputAsync"));
    }

    [Fact]
    public async Task The_list_follows_devices_coming_and_going()
    {
        await _vm.LoadAsync();
        _vm.Choices[2].IsSelected = true;

        // Dante disappears: the service falls back and says so.
        _client.Admin.AudioDevices.Remove(Dante);
        _client.Events.PlaybackStateChanged(State(10) with
        {
            AudioOutput = new AudioOutputStateDto("dvs", Dante.Name, Speakers.Name, AudioOutputStatus.Fallback),
        });
        Assert.Equal("Dante Virtual Soundcard (x64) (not connected)", _vm.Choices.Last().Name);
        Assert.True(_vm.IsFallback);

        // It comes back: switched back automatically.
        _client.Admin.AudioDevices.Add(Dante);
        _client.Events.PlaybackStateChanged(State(11) with
        {
            AudioOutput = new AudioOutputStateDto("dvs", Dante.Name, Dante.Name, AudioOutputStatus.Ok),
        });
        Assert.Equal(Dante.Name, _vm.Choices.Last().Name);
        Assert.True(_vm.Choices.Last().IsSelected);
        Assert.Equal("Playing on Dante Virtual Soundcard (x64).", _vm.StatusText);
    }

    [Fact]
    public async Task Refresh_lists_the_devices_again()
    {
        await _vm.LoadAsync();
        _client.Admin.AudioDevices.Add(new AudioOutputDeviceDto("usb", "Headphones (USB)", false));

        await _vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(4, _vm.Choices.Count);
        Assert.Equal(2, _client.CallsTo("GetAudioOutputDevicesAsync").Count());
    }

    [Fact]
    public async Task The_page_is_part_of_admin_and_loads_with_it()
    {
        var admin = new AdminViewModel(_client, _ui.Services);

        await admin.LoadAsync();

        Assert.Equal(3, admin.AudioOutput.Choices.Count);
        admin.Reset();
        Assert.Empty(admin.AudioOutput.Choices);
    }
}

public class AudioOutputBannerTests
{
    private readonly FakeSabhaClient _client = new();
    private readonly TestUi _ui = new();

    private NowPlayingViewModel NowPlaying() => new(_client, _ui.Services, new TrackInfoCache(_client));

    [Fact]
    public void No_banner_when_the_output_is_fine_or_not_reported()
    {
        var vm = NowPlaying();
        vm.ApplyState(State(1));
        Assert.False(vm.IsOutputBannerVisible);
        Assert.Null(vm.OutputBannerText);

        vm.ApplyState(State(2) with { AudioOutput = new AudioOutputStateDto("dvs", "Dante", "Dante", AudioOutputStatus.Ok) });
        Assert.False(vm.IsOutputBannerVisible);
    }

    [Fact]
    public void Fallback_shows_an_amber_banner_naming_both_devices()
    {
        var vm = NowPlaying();

        vm.ApplyState(State(1) with
        {
            AudioOutput = new AudioOutputStateDto("dvs", "Dante Virtual Soundcard (x64)", "Speakers (Realtek(R) Audio)", AudioOutputStatus.Fallback),
        });

        Assert.True(vm.IsOutputBannerVisible);
        Assert.False(vm.IsOutputBannerDanger);
        Assert.Equal(
            "Dante Virtual Soundcard (x64) isn't available, so playing on Speakers (Realtek(R) Audio). It'll switch back automatically.",
            vm.OutputBannerText);
    }

    [Fact]
    public void Fallback_without_names_still_reads_well()
    {
        Assert.Equal(
            "The chosen output isn't available, so playing on the Windows default. It'll switch back automatically.",
            AudioOutputText.Banner(new AudioOutputStateDto("x", null, null, AudioOutputStatus.Fallback)));
    }

    [Fact]
    public void No_device_shows_a_danger_banner()
    {
        var vm = NowPlaying();

        vm.ApplyState(State(1) with { AudioOutput = new AudioOutputStateDto(null, null, null, AudioOutputStatus.NoDevice) });

        Assert.True(vm.IsOutputBannerVisible);
        Assert.True(vm.IsOutputBannerDanger);
        Assert.StartsWith("No audio output is working", vm.OutputBannerText);
    }

    [Fact]
    public void The_banner_goes_away_when_the_device_is_back()
    {
        var vm = NowPlaying();
        vm.ApplyState(State(1) with { AudioOutput = new AudioOutputStateDto("dvs", "Dante", "Speakers", AudioOutputStatus.Fallback) });

        _client.Events.PlaybackStateChanged(State(2) with { AudioOutput = new AudioOutputStateDto("dvs", "Dante", "Dante", AudioOutputStatus.Ok) });

        Assert.False(vm.IsOutputBannerVisible);
    }
}

public class DemoAudioOutputTests
{
    private static async Task<DemoSabhaClient> SignedInDemoAsync()
    {
        var demo = new DemoSabhaClient(new ManualTimeProvider(), autoTick: false);
        await demo.ConnectAsync();
        await demo.Auth.LoginAsync(DemoSabhaClient.AdminUser, DemoSabhaClient.AdminSecret);
        return demo;
    }

    [Fact]
    public async Task Demo_lists_fake_devices_including_dante()
    {
        var demo = await SignedInDemoAsync();

        var devices = await demo.Admin.GetAudioOutputDevicesAsync();

        Assert.Equal(DemoSabhaClient.SpeakersName, devices[0].Name);
        Assert.True(devices[0].IsSystemDefault);
        Assert.Contains(devices, d => d.Name == "Dante Virtual Soundcard (x64)");
        Assert.Equal(AudioOutputStatus.Ok, (await demo.Playback.GetStateAsync()).AudioOutput?.Status);
    }

    [Fact]
    public async Task Toggling_dante_shows_fallback_and_switch_back()
    {
        var demo = await SignedInDemoAsync();
        var ui = new TestUi();
        var nowPlaying = new NowPlayingViewModel(demo, ui.Services, new TrackInfoCache(demo));
        await nowPlaying.RefreshAsync();
        var chosen = await demo.Admin.SetAudioOutputAsync(DemoSabhaClient.DanteDeviceId);
        Assert.Equal((DemoSabhaClient.DanteName, AudioOutputStatus.Ok), (chosen.ActiveDeviceName, chosen.Status));

        Assert.False(demo.ToggleDanteAvailability()); // unplugged

        var state = (await demo.Playback.GetStateAsync()).AudioOutput!;
        Assert.Equal(AudioOutputStatus.Fallback, state.Status);
        Assert.Equal((DemoSabhaClient.DanteName, DemoSabhaClient.SpeakersName), (state.PreferredDeviceName, state.ActiveDeviceName));
        Assert.DoesNotContain(await demo.Admin.GetAudioOutputDevicesAsync(), d => d.Id == DemoSabhaClient.DanteDeviceId);
        Assert.True(nowPlaying.IsOutputBannerVisible); // pushed to every client
        await Assert.ThrowsAsync<SabhaMujicException>(() => demo.Admin.SetAudioOutputAsync(DemoSabhaClient.DanteDeviceId));

        Assert.True(demo.ToggleDanteAvailability()); // plugged back in

        state = (await demo.Playback.GetStateAsync()).AudioOutput!;
        Assert.Equal((AudioOutputStatus.Ok, DemoSabhaClient.DanteName), (state.Status, state.ActiveDeviceName));
        Assert.False(nowPlaying.IsOutputBannerVisible);
    }

    [Fact]
    public async Task Demo_audio_output_is_for_administrators()
    {
        var demo = new DemoSabhaClient(new ManualTimeProvider(), autoTick: false);
        await demo.ConnectAsync();

        var ex = await Assert.ThrowsAsync<SabhaMujicException>(() => demo.Admin.GetAudioOutputDevicesAsync());
        Assert.Equal(ErrorCode.Unauthenticated, ex.Code);
    }

    [Fact]
    public async Task Demo_set_category_on_tracks_touches_only_those_tracks()
    {
        var demo = await SignedInDemoAsync();
        var categories = await demo.Library.GetCategoriesAsync();
        var aarti = categories.Single(c => c.Name == "Aarti");
        var all = (await demo.Library.GetTracksAsync(new TrackQuery(Take: 100))).Items;
        var flute = all.Single(t => t.Title.Contains("Flute", StringComparison.Ordinal));
        var changes = new List<LibraryChangedDto>();
        demo.Events.LibraryChangeReceived += changes.Add;

        var result = await demo.Admin.SetCategoryOnTracksAsync(aarti.Id, [flute.Id], assigned: true);

        Assert.Equal(3, result.TrackCount);
        var updated = await demo.Library.GetTrackAsync(flute.Id);
        Assert.Contains(aarti.Id, updated.CategoryIds);
        Assert.Equal(2, updated.CategoryIds.Count); // its Instrumental tag is kept
        Assert.Contains(changes, c => c.Kind == LibraryChangeKind.TrackUpdated && c.EntityId == flute.Id);

        await demo.Admin.SetCategoryOnTracksAsync(aarti.Id, [flute.Id], assigned: true); // idempotent
        Assert.Equal(2, (await demo.Library.GetTrackAsync(flute.Id)).CategoryIds.Count);

        result = await demo.Admin.SetCategoryOnTracksAsync(aarti.Id, [flute.Id], assigned: false);
        Assert.Equal(2, result.TrackCount);
        await Assert.ThrowsAsync<SabhaMujicException>(() => demo.Admin.SetCategoryOnTracksAsync(aarti.Id, [Guid.NewGuid()], true));
        await Assert.ThrowsAsync<SabhaMujicException>(() => demo.Admin.SetCategoryOnTracksAsync(Guid.NewGuid(), [flute.Id], true));
    }
}
