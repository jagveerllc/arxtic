using Arxtic.Domain.Archives;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Archives;

/// <summary>
/// Keeps an archive's zip (C48.5) as numbered chunks of <see cref="ChunkBytes"/>: rows of <c>archive_chunks</c>, or
/// objects <c>archives/{workspace}/{archive}/{n}</c> with an object store (<c>Storage:Provider</c>). Chunks keep every
/// request small (the object store's own timeout, the database's row size) whatever the zip's size, and are read back in
/// order. An archive keeps its place when the provider changes later.
/// </summary>
public sealed class ArchiveStore(IArchiveRepository archives, IObjectStore objects, IOptions<StorageOptions> storage, ILogger<ArchiveStore> logger)
{
    public const int ChunkBytes = 4 * 1024 * 1024;

    /// <summary>What the keys of the archive's chunks start with; the chunk's number follows.</summary>
    public static string PrefixFor(Archive archive) => $"archives/{archive.WorkspaceId:D}/{archive.Id:D}/";

    /// <summary>Stores <paramref name="content"/> (read to its end) as the archive's zip and records where it is.</summary>
    public async Task SaveAsync(Archive archive, Stream content, CancellationToken cancellationToken)
    {
        var where = storage.Value.UsesObjects ? ArchiveStorage.Object : ArchiveStorage.Database;
        var buffer = new byte[ChunkBytes];
        var index = 0;
        long size = 0;
        try
        {
            while (true)
            {
                var read = await content.ReadAtLeastAsync(buffer, ChunkBytes, throwOnEndOfStream: false, cancellationToken);
                if (read == 0)
                    break;
                if (where == ArchiveStorage.Object)
                {
                    using var chunk = new MemoryStream(buffer, 0, read, writable: false);
                    await objects.PutAsync(PrefixFor(archive) + index, chunk, "application/octet-stream", cancellationToken);
                }
                else
                {
                    await archives.AddChunkAsync(archive.Id, index, buffer[..read], cancellationToken);
                }
                index++;
                size += read;
                if (read < ChunkBytes)
                    break;
            }
        }
        catch
        {
            await DeleteChunksAsync(archive, where, CancellationToken.None);
            throw;
        }
        archive.Stored(where, index, size);
    }

    /// <summary>Writes the archive's zip to <paramref name="destination"/>, chunk by chunk.</summary>
    /// <exception cref="StorageUnavailableException">A chunk is missing or the object store can't be read.</exception>
    public async Task CopyToAsync(Archive archive, Stream destination, CancellationToken cancellationToken)
    {
        if (archive.Storage is not { } where)
            throw new InvalidOperationException($"Archive {archive.Id} has no stored zip");
        for (var index = 0; index < archive.ChunkCount; index++)
        {
            if (where == ArchiveStorage.Object)
            {
                await using var stream = await objects.OpenReadAsync(PrefixFor(archive) + index, cancellationToken);
                await stream.CopyToAsync(destination, cancellationToken);
            }
            else
            {
                var chunk = await archives.GetChunkAsync(archive.Id, index, cancellationToken)
                            ?? throw new StorageUnavailableException("A part of the archive is missing.");
                await destination.WriteAsync(chunk, cancellationToken);
            }
        }
    }

    /// <summary>Removes the archive's stored zip (best effort for objects: a failure is logged) and records it.</summary>
    public async Task DeleteAsync(Archive archive, CancellationToken cancellationToken)
    {
        if (archive.Storage is { } where)
            await DeleteChunksAsync(archive, where, cancellationToken);
        archive.Discarded();
    }

    /// <summary>
    /// Removes the archive's stored zip for an erasure, before its row: an object that can't be deleted throws
    /// (<see cref="StorageUnavailableException"/>), so the erasure stops with the row still there and tries again.
    /// With no object store on this server there is nothing it can reach: logged, and the erasure goes on.
    /// </summary>
    public async Task EraseAsync(Archive archive, CancellationToken cancellationToken)
    {
        if (archive.Storage == ArchiveStorage.Object && !storage.Value.UsesObjects)
            logger.LogWarning("Archive {ArchiveId} of an erasure is in an object store this server isn't configured for; its parts stay there", archive.Id);
        else if (archive.Storage is { } where)
            await DeleteChunksAsync(archive, where, cancellationToken, strict: true);
        archive.Discarded();
    }

    private async Task DeleteChunksAsync(Archive archive, ArchiveStorage where, CancellationToken cancellationToken, bool strict = false)
    {
        if (where == ArchiveStorage.Database)
        {
            await archives.DeleteChunksAsync(archive.Id, cancellationToken);
            return;
        }
        try
        {
            await objects.DeletePrefixAsync(PrefixFor(archive), cancellationToken);
        }
        catch (StorageUnavailableException ex) when (!strict)
        {
            logger.LogWarning("Couldn't delete the zip of archive {ArchiveId}; it stays in the object store: {Message}", archive.Id, ex.Message);
        }
    }
}
