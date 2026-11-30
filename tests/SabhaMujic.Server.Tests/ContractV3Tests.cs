using System.Collections.Concurrent;
using System.Security.Cryptography;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;
using SabhaMujic.Core.Security;
using SabhaMujic.Data.Repositories;
using SabhaMujic.Server.Application;

namespace SabhaMujic.Server.Tests;

public sealed class ContractV3MatrixTests
{
    [Theory]
    [InlineData(nameof(IAdminApi.SetCategoryOnTracksAsync), Operation.ManageCategoryMembership)]
    [InlineData(nameof(IAdminApi.GetAudioOutputDevicesAsync), Operation.ManageAudioOutput)]
    [InlineData(nameof(IAdminApi.SetAudioOutputAsync), Operation.ManageAudioOutput)]
    public void New_methods_are_admin_only_in_the_matrix(string method, Operation operation)
    {
        Assert.Equal(operation, OperationMap.For(nameof(IAdminApi), method));
        Assert.Equal(AccessLevel.Admin, Authorizer.RequiredLevel(operation));
        Assert.Equal(ErrorCode.Unauthenticated, Authorizer.Check(CallerContext.Anonymous(ClientKind.Desktop, "probe"), operation));
        Assert.Equal(ErrorCode.Forbidden,
            Authorizer.Check(new CallerContext(ClientKind.Desktop, Role.Volunteer, Guid.NewGuid(), null, "s", "probe"), operation));
        Assert.Null(Authorizer.Check(new CallerContext(ClientKind.Desktop, Role.Admin, Guid.NewGuid(), null, "s", "probe"), operation));
        Assert.Equal(ErrorCode.Forbidden,
            Authorizer.Check(new CallerContext(ClientKind.Remote, Role.Volunteer, Guid.NewGuid(), Guid.NewGuid(), "s", "probe"), operation));
    }
}

/// <summary><see cref="IAdminApi.SetCategoryOnTracksAsync"/>: add/remove one tag on some tracks, nothing else.</summary>
public sealed class CategoryOnTracksTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<Guid> AddTrackAsync(string title, params Guid[] categoryIds)
    {
        var hash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return (await _server.App.Tracks.AddAsync(new NewTrack(hash, hash + ".mp3", title, null, categoryIds, 60, 1))).Track.Id;
    }

    private async Task<IReadOnlyList<Guid>> TagsAsync(Guid trackId) => (await _server.App.Tracks.GetAsync(trackId))!.CategoryIds;

    [Fact]
    public async Task Adding_is_idempotent_and_touches_only_the_listed_tracks()
    {
        var admin = await _server.ConnectAdminAsync();
        var bhajan = await admin.Admin.CreateCategoryAsync("Bhajan");
        var kirtan = await admin.Admin.CreateCategoryAsync("Kirtan");
        var t1 = await AddTrackAsync("One", kirtan.Id);
        var t2 = await AddTrackAsync("Two");
        var t3 = await AddTrackAsync("Three", bhajan.Id);
        var t4 = await AddTrackAsync("Four");
        var watcher = await _server.ConnectAsync();
        var seen = new ConcurrentQueue<LibraryChangedDto>();
        watcher.Events.LibraryChangeReceived += seen.Enqueue;
        var backendBefore = _server.Backend.Commands.Count;

        var result = await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1, t2, t2], assigned: true);

        Assert.Equal((bhajan.Id, 3), (result.Id, result.TrackCount));
        Assert.Equal([bhajan.Id, kirtan.Id], await TagsAsync(t1)); // its other tag is kept
        Assert.Equal([bhajan.Id], await TagsAsync(t2));
        Assert.Equal([bhajan.Id], await TagsAsync(t3)); // not listed, still tagged (unlike SetCategoryTracksAsync)
        Assert.Empty(await TagsAsync(t4));
        await AssertEx.Eventually(() => seen.Any(c => c.Kind == LibraryChangeKind.CategoriesChanged), "categories changed");
        await AssertEx.Eventually(() => seen.Count(c => c.Kind == LibraryChangeKind.TrackUpdated) == 2, "one update per changed track");
        Assert.Equal(new HashSet<Guid?> { t1, t2 }, seen.Where(c => c.Kind == LibraryChangeKind.TrackUpdated).Select(c => c.EntityId).ToHashSet());
        Assert.Equal(backendBefore, _server.Backend.Commands.Count); // playback is not involved
        Assert.Contains(await _server.App.AuditLog.QueryRecentAsync(5), e => e.Action == "category.add_tracks" && e.Target == "category:" + bhajan.Id);

        // Again, plus one new track: only t4 changes, so only t4 gets an update.
        seen.Clear();
        result = await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1, t2, t4], assigned: true);
        Assert.Equal(4, result.TrackCount);
        await AssertEx.Eventually(() => seen.Any(c => c.Kind == LibraryChangeKind.CategoriesChanged), "categories changed");
        await Task.Delay(100);
        Assert.Equal([t4], seen.Where(c => c.Kind == LibraryChangeKind.TrackUpdated).Select(c => c.EntityId!.Value));

        // A pure repeat changes nothing and raises nothing.
        seen.Clear();
        var before = await _server.SnapshotAsync();
        result = await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1, t2, t4], assigned: true);
        Assert.Equal(4, result.TrackCount);
        await Task.Delay(150);
        Assert.Empty(seen);
        Assert.Equal(StripAudit(before), StripAudit(await _server.SnapshotAsync()));
    }

    [Fact]
    public async Task Removing_leaves_the_other_tags_and_other_tracks_alone()
    {
        var admin = await _server.ConnectAdminAsync();
        var bhajan = await admin.Admin.CreateCategoryAsync("Bhajan");
        var kirtan = await admin.Admin.CreateCategoryAsync("Kirtan");
        var dhun = await admin.Admin.CreateCategoryAsync("Dhun");
        var t1 = await AddTrackAsync("One", bhajan.Id, kirtan.Id, dhun.Id);
        var t2 = await AddTrackAsync("Two", bhajan.Id);
        var t3 = await AddTrackAsync("Three", kirtan.Id);
        var watcher = await _server.ConnectAsync();
        var seen = new ConcurrentQueue<LibraryChangedDto>();
        watcher.Events.LibraryChangeReceived += seen.Enqueue;

        var result = await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1, t3], assigned: false);

        Assert.Equal(1, result.TrackCount);
        Assert.Equal([kirtan.Id, dhun.Id], await TagsAsync(t1));
        Assert.Equal([bhajan.Id], await TagsAsync(t2)); // not listed
        Assert.Equal([kirtan.Id], await TagsAsync(t3)); // listed but never had it
        await AssertEx.Eventually(() => seen.Any(c => c.Kind == LibraryChangeKind.CategoriesChanged), "categories changed");
        await Task.Delay(100);
        Assert.Equal([t1], seen.Where(c => c.Kind == LibraryChangeKind.TrackUpdated).Select(c => c.EntityId!.Value));
        Assert.Contains(await _server.App.AuditLog.QueryRecentAsync(5), e => e.Action == "category.remove_tracks");

        // Removing again is a no-op.
        Assert.Equal(1, (await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1], assigned: false)).TrackCount);
        Assert.Equal([1, 2, 1], (await admin.Library.GetCategoriesAsync()).Select(c => c.TrackCount));
    }

    [Fact]
    public async Task Unknown_ids_change_nothing_and_an_empty_list_is_a_no_op()
    {
        var admin = await _server.ConnectAdminAsync();
        var bhajan = await admin.Admin.CreateCategoryAsync("Bhajan");
        var t1 = await AddTrackAsync("One");
        var t2 = await AddTrackAsync("Two", bhajan.Id);
        var watcher = await _server.ConnectAsync();
        var seen = new ConcurrentQueue<LibraryChangedDto>();
        watcher.Events.LibraryChangeReceived += seen.Enqueue;
        var before = await _server.SnapshotAsync();

        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetCategoryOnTracksAsync(Guid.NewGuid(), [t1], true));
        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetCategoryOnTracksAsync(Guid.NewGuid(), [], true));
        await AssertEx.ThrowsCode(ErrorCode.InvalidArgument, () => admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t1, Guid.NewGuid()], true));
        await AssertEx.ThrowsCode(ErrorCode.InvalidArgument, () => admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [t2, Guid.NewGuid()], false));
        var empty = await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [], true);
        Assert.Equal((bhajan.Id, 1), (empty.Id, empty.TrackCount));
        Assert.Equal(1, (await admin.Admin.SetCategoryOnTracksAsync(bhajan.Id, [], false)).TrackCount);

        await Task.Delay(150);
        Assert.Empty(seen);
        Assert.Equal(StripSessions(before), StripSessions(await _server.SnapshotAsync())); // nothing at all, not even an audit entry
        Assert.Empty(await TagsAsync(t1));
        Assert.Equal([bhajan.Id], await TagsAsync(t2));
    }

    private static string StripAudit(string snapshot) =>
        string.Join('\n', snapshot.Split('\n').Where(line => !line.StartsWith("audit_log:", StringComparison.Ordinal) && !line.StartsWith("sessions:", StringComparison.Ordinal)));

    private static string StripSessions(string snapshot) =>
        string.Join('\n', snapshot.Split('\n').Where(line => !line.StartsWith("sessions:", StringComparison.Ordinal)));
}

/// <summary>The audio output API against the scripted devices of the test server's output.</summary>
public sealed class AudioOutputApiTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Devices_are_listed_default_first_and_flagged()
    {
        _server.Output.AddDevice("dante", "Dante Virtual Soundcard");
        _server.Output.AddDevice("hdmi", "A HDMI output");
        var admin = await _server.ConnectAdminAsync();

        var devices = await admin.Admin.GetAudioOutputDevicesAsync();

        Assert.Equal(
            [
                new AudioOutputDeviceDto(NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName, true),
                new AudioOutputDeviceDto("hdmi", "A HDMI output", false),
                new AudioOutputDeviceDto("dante", "Dante Virtual Soundcard", false),
            ],
            devices);

        _server.Output.SetDefaultDevice("dante");
        Assert.Equal(["dante", "hdmi", NullRealtimeOutput.DefaultDeviceId], (await admin.Admin.GetAudioOutputDevicesAsync()).Select(d => d.Id));
        Assert.True((await admin.Admin.GetAudioOutputDevicesAsync())[0].IsSystemDefault);
    }

    [Fact]
    public async Task Choosing_a_device_applies_it_saves_it_and_audits_it()
    {
        _server.Output.AddDevice("dante", "Dante Virtual Soundcard");
        var admin = await _server.ConnectAdminAsync();

        var state = await admin.Admin.SetAudioOutputAsync("DANTE"); // ids compare case-insensitively

        Assert.Equal(new AudioOutputStateDto("dante", "Dante Virtual Soundcard", "Dante Virtual Soundcard", AudioOutputStatus.Ok), state);
        Assert.Equal("dante", _server.Output.OutputState.ActiveDeviceId);
        var stored = await _server.App.Settings.GetAsync(AudioOutputService.SettingsKey);
        Assert.Equal("""{"deviceId":"dante","name":"Dante Virtual Soundcard"}""", stored);
        Assert.Contains(await _server.App.AuditLog.QueryRecentAsync(5), e => e.Action == "audio_output.set" && e.Target == "audio_output:dante");

        // Back to following the Windows default: the setting is removed.
        state = await admin.Admin.SetAudioOutputAsync(null);
        Assert.Equal(new AudioOutputStateDto(null, null, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok), state);
        Assert.Null(await _server.App.Settings.GetAsync(AudioOutputService.SettingsKey));
    }

    [Fact]
    public async Task An_unknown_device_is_NotFound_and_changes_nothing()
    {
        _server.Output.AddDevice("dante", "Dante Virtual Soundcard");
        var admin = await _server.ConnectAdminAsync();
        await admin.Admin.SetAudioOutputAsync("dante");
        var before = await _server.SnapshotAsync();
        var stateBefore = _server.Output.OutputState;

        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetAudioOutputAsync("no-such-device"));
        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetAudioOutputAsync(""));

        Assert.Equal(before, await _server.SnapshotAsync());
        Assert.Equal(stateBefore, _server.Output.OutputState);
    }

    [Fact]
    public async Task A_device_that_is_missing_right_now_cannot_be_chosen()
    {
        var admin = await _server.ConnectAdminAsync();
        _server.Output.AddDevice("dante", "Dante Virtual Soundcard");
        _server.Output.RemoveDevice("dante");
        await AssertEx.ThrowsCode(ErrorCode.NotFound, () => admin.Admin.SetAudioOutputAsync("dante"));
        Assert.Null(await _server.App.Settings.GetAsync(AudioOutputService.SettingsKey));
    }

    [Fact]
    public async Task The_stored_name_follows_the_devices_current_name()
    {
        _server.Output.AddDevice("dante", "Dante Virtual Soundcard");
        var admin = await _server.ConnectAdminAsync();
        await admin.Admin.SetAudioOutputAsync("dante");

        _server.Output.RemoveDevice("dante");
        _server.Output.AddDevice("dante", "DVS (8 channels)");

        await AssertEx.Eventually(() => _server.App.Settings.GetAsync(AudioOutputService.SettingsKey).Result!.Contains("DVS (8 channels)"),
            "the new name is saved");
    }
}
