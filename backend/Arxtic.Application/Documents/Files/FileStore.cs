using Arxtic.Domain.Documents;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// Stores files' bytes with the configured provider and reads them back from wherever they are: a file keeps its
/// place when the provider changes later (bytes in the row are always readable; an object needs the store).
/// </summary>
public sealed class FileStore(IOptions<StorageOptions> options, IObjectStore objects, ILogger<FileStore> logger)
{
    /// <summary>Where a new file's object goes: grouped by workspace, named by the file id.</summary>
    public static string KeyFor(DocumentFile file) => $"files/{file.WorkspaceId}/{file.Id}";

    public async Task StoreAsync(DocumentFile file, byte[] content, CancellationToken cancellationToken)
    {
        if (options.Value.UsesObjects)
        {
            var key = KeyFor(file);
            using var body = new MemoryStream(content, writable: false);
            await objects.PutAsync(key, body, file.ContentType, cancellationToken);
            file.StoreAt(key);
        }
        else
        {
            file.StoreInRow(content);
        }
    }

    public Task<Stream> OpenReadAsync(DocumentFile file, CancellationToken cancellationToken) =>
        file.Bytes is { } bytes
            ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
            : objects.OpenReadAsync(file.StorageKey ?? throw new InvalidOperationException($"File {file.Id} has no content"), cancellationToken);

    /// <summary>
    /// Deletes objects for an erasure, before their rows: a failure throws (<see cref="StorageUnavailableException"/>),
    /// so the erasure stops with the rows still there and the next sweep tries again. A key already gone deletes
    /// nothing. Only whole-workspace erasure goes on, with a warning, on a server that has no object store.
    /// </summary>
    public async Task EraseObjectsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken, bool wholeWorkspace = false)
    {
        if (keys.Count == 0)
            return;
        if (wholeWorkspace && !options.Value.UsesObjects)
        {
            logger.LogWarning("{Count} stored files of an erased workspace are in an object store this server isn't configured for; " +
                              "they stay there (first: {StorageKey})", keys.Count, keys[0]);
            return;
        }
        foreach (var key in keys)
            await objects.DeleteAsync(key, cancellationToken);
    }

    /// <summary>Deletes objects whose rows are gone. Best effort: a failure leaves an orphan, logged.</summary>
    public async Task DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            try
            {
                await objects.DeleteAsync(key, cancellationToken);
            }
            catch (StorageUnavailableException ex)
            {
                logger.LogWarning("Couldn't delete stored file {StorageKey}; it stays in the object store: {Message}", key, ex.Message);
            }
        }
    }
}
