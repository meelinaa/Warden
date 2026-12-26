using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Application.Storage;
using Warden.Infrastructure.Storage;
using Xunit.Sdk;
using Xunit.v3;

// All tests start Warden in the same folder. At the same time, they would disturb each other, because they share
// maintenance.txt and the log files. Serilog writes no log if too many hosts open its files at once.
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Warden.IntegrationTests;

/// <summary>
/// Starts the real application (Program.cs) in memory, including dependency injection, the worker and all endpoints.
/// All monitor pairs are removed, so a test run never starts, stops or pings anything on the machine it runs on.
/// It does not contact a mail server either, and it uses its own files for the pairs, the history and the state.
/// </summary>
public class WardenApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _temporaryFolder = Path.Combine(Path.GetTempPath(), $"warden-test-{Guid.NewGuid():N}");

    /// <summary>
    /// The folder for the pairs, the history and the state. By default, every factory has its own one, which is deleted at the end.
    /// </summary>
    public string? DataFolder { get; init; }

    /// <inheritdoc/>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(AppContext.BaseDirectory); // Like in production. By default, it would depend on the current folder.
        var folder = DataFolder ?? _temporaryFolder;
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MonitorSettings>(settings => settings.MonitorPairs.Clear());
            services.AddSingleton(new EmailStatus(new FakeEmailNotifier()));
            services.AddSingleton<IHistoryStore>(provider => ActivatorUtilities.CreateInstance<HistoryFile>(provider, Path.Combine(folder, "history.jsonl")));
            services.AddSingleton<ICheckpointStore>(provider => ActivatorUtilities.CreateInstance<CheckpointFile>(provider, Path.Combine(folder, "checkpoint.json")));
            services.AddSingleton<IPairStore>(new PairFile(Path.Combine(folder, "pairs.json")));
            services.AddSingleton(provider => ActivatorUtilities.CreateInstance<DataFolderCheck>(provider, folder));
        });
    }

    /// <summary>
    /// Starts Warden. Program.cs runs on its own thread, so a start that fails very quickly could already be over before this
    /// factory waits for it. The factory would then report a disposed host instead of the real error. So Warden has to wait first.
    /// </summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var mayStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.ConfigureServices(services => services.AddSingleton<IHostLifetime>(new WaitingLifetime(mayStart.Task)));
        var host = builder.Build();

        var start = host.StartAsync();
        mayStart.SetResult();
        start.GetAwaiter().GetResult();
        return host;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_temporaryFolder))
            Directory.Delete(_temporaryFolder, recursive: true);
    }

    /// <summary>
    /// Replaces the lifetime of the console, which would only react to Ctrl+C. The host asks it before it does anything else.
    /// </summary>
    private sealed class WaitingLifetime(Task mayStart) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => mayStart.WaitAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
