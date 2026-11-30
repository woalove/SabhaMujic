using Microsoft.Extensions.Logging;
using SabhaMujic.Audio;
using SabhaMujic.Audio.Decoding;
using SabhaMujic.Audio.Engine;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;
using SabhaMujic.Data;
using SabhaMujic.Data.Repositories;
using SabhaMujic.Data.Storage;
using SabhaMujic.Server.Application;
using SabhaMujic.Server.Pipe;
using SabhaMujic.Server.Playback;

namespace SabhaMujic.Server.Hosting;

/// <summary>
/// Composes and runs the whole service, cross-platform: database (migrated), protected store, upload staging, decoder,
/// audio output, <see cref="PlaybackEngine"/> + adapter, analysis worker, <see cref="ServerApplication"/>, playback-state
/// persistence, maintenance, the desktop pipe, and any <see cref="IHostedComponent"/>s (e.g. the M5 remote).
/// The Windows service and the dev host differ only in the injected platform pieces.
/// </summary>
public sealed class SabhaHost : IAsyncDisposable
{
    private readonly SabhaHostOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<IHostedComponent> _started = [];
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private Task _maintenance = Task.CompletedTask;
    private PlaybackPersistence? _persistence;
    private bool _stopped;

    private SabhaHost(SabhaHostOptions options)
    {
        _options = options;
        _logger = options.LoggerFactory.CreateLogger<SabhaHost>();
        Paths = new SabhaDataPaths(Path.GetFullPath(options.DataRoot));
    }

    public SabhaDataPaths Paths { get; }

    public SqliteDatabase Database { get; private set; } = null!;

    public ProtectedStore Store { get; private set; } = null!;

    public UploadStaging Uploads { get; private set; } = null!;

    public IAudioDecoderFactory Decoders { get; private set; } = null!;

    public IAudioOutput Output { get; private set; } = null!;

    public PlaybackEngine Engine { get; private set; } = null!;

    public EnginePlaybackBackend Playback { get; private set; } = null!;

    public StoreTrackResolver Resolver { get; private set; } = null!;

    public AnalysisWorker Analysis { get; private set; } = null!;

    /// <summary>Saves the queue and playback settings (null until the engine is up).</summary>
    public PlaybackPersistence? Persistence => _persistence;

    /// <summary>The application layer: services, repositories, events and <c>CreateSession</c> for transports.</summary>
    public ServerApplication App { get; private set; } = null!;

    public PipeRpcServer? Pipe { get; private set; }

    /// <summary>The HTTPS remote component when <see cref="SabhaHostOptions.Remote"/> is set (its <c>Host</c> is the running server).</summary>
    public RemoteComponent? Remote { get; private set; }

    public bool IsRunning => !_stopped;

    /// <summary>Builds and starts everything. On failure, whatever was started is stopped again and the error is rethrown.</summary>
    public static async Task<SabhaHost> StartAsync(SabhaHostOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = new SabhaHost(options);
        try
        {
            await host.StartCoreAsync(ct).ConfigureAwait(false);
            return host;
        }
        catch
        {
            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        var loggers = _options.LoggerFactory;
        var clock = _options.Clock ?? TimeProvider.System;
        // Before anything is written: real folders only (no junctions/symlinks), owned and locked down.
        _options.RootGuard.Prepare(Paths);

        // The database holds secret and token hashes: protect its folder before creating the file.
        _options.StoreAcl.Secure(Paths.Data);
        Database = new SqliteDatabase(Paths.DatabaseFile, clock);
        var version = await Database.MigrateAsync(ct).ConfigureAwait(false);
        Store = new ProtectedStore(Paths.Library, _options.StoreAcl);
        Uploads = new UploadStaging(Paths.Uploads, _options.StoreAcl, clock);
        Decoders = _options.Decoders ?? new WaveFileDecoderFactory();

        Resolver = new StoreTrackResolver(new SqliteTrackRepository(Database), new SqliteTrackAnalysisRepository(Database), Store,
            loggers.CreateLogger<StoreTrackResolver>());
        Output = _options.OutputFactory?.Invoke() ?? new NullRealtimeOutput();
        if (Output is ISelectableAudioOutput selectable)
        {
            // Before the engine opens the output: the first open already uses the chosen device (e.g. Dante).
            await AudioOutputService.RestorePreferenceAsync(new SqliteSettingsRepository(Database), selectable,
                loggers.CreateLogger<AudioOutputService>(), ct).ConfigureAwait(false);
        }

        Engine = new PlaybackEngine(Output, Decoders, Resolver, _options.Engine);
        Playback = new EnginePlaybackBackend(Engine, Resolver, loggers.CreateLogger<EnginePlaybackBackend>(), clock, _options.StateHeartbeat);

        var events = new EventBroadcaster(loggers.CreateLogger<EventBroadcaster>());
        Analysis = new AnalysisWorker(Decoders, new SqliteTrackRepository(Database), new SqliteTrackAnalysisRepository(Database), Store, Resolver,
            events, loggers.CreateLogger<AnalysisWorker>(), _options.Engine?.Analysis);
        Engine.TrackAnalyzed += (_, e) => Analysis.AcceptEngineResult(e.TrackId, e.Analysis);
        if (_options.Remote is { } remoteOptions)
        {
            Remote = RemoteComponent.Create(remoteOptions, Paths.Certs, _options.StoreAcl, clock, loggers);
        }

        Analysis.AnalysisStored += trackId => _ = RefreshPlayingTrackAsync(trackId);

        App = new ServerApplication(new ServerDependencies
        {
            Database = Database,
            Store = Store,
            Uploads = Uploads,
            Playback = Playback,
            AudioProbe = new DecoderAudioProbe(Decoders),
            AnalysisQueue = Analysis,
            RemoteUrls = _options.RemoteUrls ?? (IRemoteUrlProvider?)Remote?.Urls ?? new LocalRemoteUrlProvider(),
            Options = _options.Server,
            LoggerFactory = loggers,
            Events = events,
            AudioOutput = Output as ISelectableAudioOutput,
        });

        _persistence = new PlaybackPersistence(App.PlaybackState, Playback, loggers.CreateLogger<PlaybackPersistence>(), clock, _options.PersistDebounce);
        await _persistence.RestoreAsync(Engine, ct).ConfigureAwait(false);
        await App.Maintenance.StartupAsync(ct).ConfigureAwait(false);
        var lifetime = _lifetime.Token;
        _maintenance = Task.Run(() => App.Maintenance.RunPeriodicallyAsync(_options.MaintenanceInterval, lifetime), CancellationToken.None);

        if (_options.StartPipe)
        {
            Pipe = new PipeRpcServer(App, new PipeServerOptions
                {
                    PipeName = _options.PipeName,
                    MaxConnections = _options.PipeMaxConnections,
                    MaxConnectionsPerPrincipal = _options.PipeMaxConnectionsPerPrincipal,
                    HelloTimeout = _options.PipeHelloTimeout,
                    AuthenticationTimeout = _options.PipeAuthenticationTimeout,
                },
                _options.PipeStreams, _options.CallerIdentity, loggers.CreateLogger<PipeRpcServer>());
            Pipe.Start();
        }

        foreach (var component in Remote is null ? _options.Components : [Remote, .. _options.Components])
        {
            await component.StartAsync(this, ct).ConfigureAwait(false);
            _started.Add(component);
        }

        _logger.LogInformation("SabhaMujic started (schema v{Version}, data root {Root}, pipe {Pipe}).", version, Paths.Root,
            _options.StartPipe ? _options.PipeName : "off");
    }

    /// <summary>
    /// Graceful stop: hosted components and the pipe stop first (clients see the service go away), the playback state is
    /// saved, whatever is playing fades out (~300 ms), then the engine, output, analysis and database are released.
    /// Idempotent.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _stopGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            for (var i = _started.Count - 1; i >= 0; i--)
            {
                await Step("stop component", () => _started[i].StopAsync(ct)).ConfigureAwait(false);
            }

            if (Pipe is not null)
            {
                await Step("stop pipe", () => Pipe.DisposeAsync().AsTask()).ConfigureAwait(false);
            }

            await _lifetime.CancelAsync().ConfigureAwait(false);
            await Step("stop maintenance", () => _maintenance).ConfigureAwait(false);

            // Fade out first, then save: the saved current item and position are exactly where the audio stopped. The
            // fade goes straight to the mixer, so the engine never moves on to another item (no next track starts).
            if (Engine is not null)
            {
                await Step("fade out", FadeOutAsync).ConfigureAwait(false);
            }

            if (_persistence is not null)
            {
                await Step("save playback state", () => _persistence.FlushAsync(CancellationToken.None)).ConfigureAwait(false);
                await Step("stop persistence", () => _persistence.DisposeAsync().AsTask()).ConfigureAwait(false);
            }

            if (Playback is not null)
            {
                await Step("stop playback adapter", () => Playback.DisposeAsync().AsTask()).ConfigureAwait(false);
            }

            await Step("stop engine", () =>
            {
                Remote?.Dispose();
                Engine?.Dispose();
                Output?.Dispose();
                Analysis?.Dispose();
                App?.Dispose();
                Database?.ClearPool();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            _logger.LogInformation("SabhaMujic stopped.");
        }
        finally
        {
            _stopGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    /// <summary>New analysis results reach the live voice (off the worker thread; failures only logged).</summary>
    private async Task RefreshPlayingTrackAsync(Guid trackId)
    {
        try
        {
            await Playback.OnTrackChangedAsync(trackId, LibraryChangeKind.AnalysisUpdated, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not refresh track {TrackId} in the engine.", trackId);
        }
    }

    private async Task FadeOutAsync()
    {
        if (Engine.GetState().Status is not (PlaybackStatus.Playing or PlaybackStatus.Crossfading))
        {
            return;
        }

        // Straight to the mixer: the engine's own state (and therefore the saved settings) stays untouched.
        Engine.Mixer.Stop(AudioFormat.MillisecondsToFrames(_options.StopFade.TotalMilliseconds));
        await Task.Delay(_options.StopFade + TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
    }

    private async Task Step(string what, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Shutdown step '{Step}' failed; continuing.", what);
        }
    }
}
