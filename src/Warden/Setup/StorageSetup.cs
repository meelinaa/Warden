using Warden.Application.Configuration;
using Warden.Application.Storage;
using Warden.Infrastructure.Storage;

namespace Warden.Setup;

/// <summary>
/// Adds the files in which Warden saves its data.
/// </summary>
public static class StorageSetup
{
    public static void AddStorage(this WebApplicationBuilder builder)
    {
        // The pairs, the history and the state for a restart are saved next to the app.
        string dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
        builder.Services.AddSingleton(services => ActivatorUtilities.CreateInstance<DataFolderCheck>(services, dataFolder));
        builder.Services.AddSingleton<IPairStore>(new PairFile(Path.Combine(dataFolder, "pairs.json")));
        builder.Services.AddSingleton<IHistoryStore>(services =>
            ActivatorUtilities.CreateInstance<HistoryFile>(services, Path.Combine(dataFolder, "history.jsonl")));
        builder.Services.AddSingleton<ICheckpointStore>(services =>
            ActivatorUtilities.CreateInstance<CheckpointFile>(services, Path.Combine(dataFolder, "checkpoint.json")));
        builder.Services.AddSingleton<PairHistory>();
        builder.Services.AddSingleton<Checkpoints>();
    }
}
