#if TINADEC_FULL_PROFILE
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TinadecCore.Abstractions.Ports;
using TinadecCore.AspNetCore;
using TinadecCore.Persistence;
using TinadecCore.Runtime;

namespace TinadecTerminal.Full;

/// <summary>
/// Always-on embedded TinadecCore backend host for Layer 1 (`full` profile) daemon.
/// Mounts TinadecCore.Runtime + TinadecCore.AspNetCore on a local loopback endpoint (`127.0.0.1`)
/// backed by an isolated SQLite data directory (`~/.tinadec/terminal/core-data/`), completely
/// independent of TinadecOffice. TUI frontends (`tinadec` / `tinadec tui`) attach to this backend
/// without coupling their lifetime to running agent sessions or the Denv Node Bus.
/// </summary>
public sealed class TerminalCoreHost : IAsyncDisposable
{
    private readonly string _userDataRoot;
    private readonly Action<string>? _log;
    private readonly int _port;
    private WebApplication? _app;

    public TerminalCoreHost(string userDataRoot, Action<string>? log = null, int port = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataRoot);
        _userDataRoot = Path.GetFullPath(userDataRoot);
        _log = log;
        _port = port;
    }

    public string? ListeningUrl { get; private set; }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null && !string.IsNullOrWhiteSpace(ListeningUrl))
            return ListeningUrl;

        Directory.CreateDirectory(_userDataRoot);

        var envPort = Environment.GetEnvironmentVariable("TINADEC_TERMINAL_CORE_PORT");
        var effectivePort = _port > 0
            ? _port
            : (int.TryParse(envPort, out var p) && p is > 0 and <= 65535 ? p : 0);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _userDataRoot,
            ApplicationName = "TinadecTerminal.CoreHost",
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TinadecStorage:Enabled"] = "true",
            ["TinadecStorage:UserRoot"] = _userDataRoot,
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Warning",
        });

        builder.WebHost.UseUrls($"http://127.0.0.1:{effectivePort}");

        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

        var initialConfiguration = !File.Exists(Path.Combine(StorageScopePaths.UserRoot(_userDataRoot), "config", "agents.toml"));
        var userScope = StorageHostBootstrap.Configure(builder.Configuration);
        builder.Services.AddSingleton<IScopeStorageLocations>(userScope);

        builder.Services.AddTinadecPersistence(builder.Configuration, _userDataRoot);
        builder.Services.AddHostedService<StorageHostShutdownService>();
        builder.Services.AddTinadecCore();
        builder.Services.AddTinadecCoreHttp();
        builder.Services.AddTinadecConfigurationFiles();
        builder.Services.AddTinadecStorageScopes();
        builder.Services.AddTinadecSessionTransfers();
        builder.Services.AddSingleton<UserStorageHostLease>();
        builder.Services.AddSingleton<IProtectedStorageRoots>(sp =>
            new HostProtectedRoots(sp.GetRequiredService<IStorageScopeRegistry>(), "user"));

        var app = builder.Build();
        _ = app.Services.GetRequiredService<UserStorageHostLease>();

        app.UseTinadecCoreExceptionHandler();
        app.UseStatusCodePages();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.UseTinadecStorageScopes();

        using (var scope = app.Services.CreateScope())
        {
            var storageOptions = scope.ServiceProvider.GetRequiredService<IOptions<TinadecPersistenceOptions>>().Value;
            var connection = scope.ServiceProvider.GetRequiredService<IDatabaseConnectionInfo>();
            if (storageOptions.Enabled && connection.IsConfigured)
            {
                await scope.ServiceProvider.GetRequiredService<IStorageMigrationRunner>().RunAsync(cancellationToken).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<TinadecCore.Lifecycle.StorageLifecycleService>().ReconcileAsync(cancellationToken).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<ProjectSessionLifecycleService>().RecoverPendingPurgesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        using (var seedScope = app.Services.CreateScope())
        {
            if (initialConfiguration)
                await TinadecCore.Runtime.DevSeed.SeedIfMissingAsync(seedScope.ServiceProvider, cancellationToken).ConfigureAwait(false);
            await seedScope.ServiceProvider.GetRequiredService<IConfigurationProjectionCoordinator>().ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }

        app.MapTinadecCore();

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _app = app;

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        ListeningUrl = addresses?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))
            ?? $"http://127.0.0.1:{effectivePort}";
        _log?.Invoke($"TinadecCore embedded backend started at {ListeningUrl}");
        return ListeningUrl;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown timeout.
            }
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
    }
}
#endif
