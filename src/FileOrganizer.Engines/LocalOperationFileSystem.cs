using System.Buffers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>
/// Production file adapter for <see cref="OperationRunner"/> on local Windows volumes.
/// <list type="bullet">
/// <item>Identity is the volume serial plus 128-bit file ID, read from the same handle as the hash.</item>
/// <item>The partial is a sibling of the destination, so promotion is a same-volume rename.
/// Renames use write-through and never replace an existing name.</item>
/// <item>Copying works in chunks. Pause or cancel takes effect at the next chunk boundary after the
/// partial is flushed. Resume keeps the longest chunk-aligned prefix that still matches the source
/// and rewrites the rest.</item>
/// <item>Moves never delete: the source is renamed into the retention folder of its own root.</item>
/// <item>A hash is reused only while a file keeps its identity, length, last-write and change time.</item>
/// </list>
/// Durability beyond NTFS's own journal and write-through renames is not claimed; FAT and exFAT
/// drives get weaker guarantees after a power cut.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LocalOperationFileSystem : ITransferFileSystem
{
    public const int DefaultChunkBytes = 4 * 1024 * 1024;
    private const long SpaceMargin = 16L * 1024 * 1024;
    private readonly LocalFileScope scope;
    private readonly int chunkBytes;
    private readonly object gate = new();
    private readonly Dictionary<string, (Stamp Stamp, string Sha256)> hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (long Written, long Verified)> bytes = [];

    public LocalOperationFileSystem(LocalFileScope scope, int chunkBytes = DefaultChunkBytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Transfers run on Windows.");
        if (chunkBytes is < 4096 or > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(chunkBytes));
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.chunkBytes = chunkBytes;
    }

    public event Action<TransferBytes>? BytesChanged;

    /// <summary>Test hook, called at named points such as "chunk-written" and "before-promote".</summary>
    internal Action<string, Guid>? Fault { get; set; }

    /// <summary>Test hook for free space, so low-space handling can be tested without filling a disk.</summary>
    internal Func<string, long>? FreeSpace { get; set; }

    public Task<OperationSnapshot> ObserveAsync(Guid id, OperationPlan plan, CancellationToken token) =>
        Task.Run(() => Observe(id, Locate(id, plan), token), token);

    public Task<OperationSnapshot> ApplyAsync(Guid id, OperationPlan plan, OperationBoundary boundary,
        OperationSnapshot observedBefore, CancellationToken token) =>
        Task.Run(() => Apply(id, plan, boundary, observedBefore, token), token);

    public Task<OperationFile> DescribeSourceAsync(string sourceKey, CancellationToken token) =>
        Task.Run(() => Read(scope.Resolve(sourceKey), null, token, source: true) ?? throw new FileNotFoundException("The source file is missing."), token);

    public string ResolveDestination(string destinationKey) => scope.Resolve(destinationKey);

    public bool Covers(string key)
    {
        try
        {
            scope.RootOf(Path.GetFullPath(key));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public Task<bool> DestinationTakenAsync(string destinationKey, CancellationToken token) =>
        Task.Run(() => Taken(scope.Resolve(destinationKey)), token);

    public Task<string> KeepBothNameAsync(string destinationKey, CancellationToken token) => Task.Run(() =>
    {
        var destination = scope.Resolve(destinationKey);
        var folder = Path.GetDirectoryName(destination)!;
        var stem = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (var number = 2; number < 10_000; number++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = scope.Resolve(Path.Combine(folder, $"{stem} ({number}){extension}"));
            if (!Taken(candidate)) return candidate;
        }
        throw new IOException("No free name was found for keep both.");
    }, token);

    public Task<ReplacementPlan> PlanReplacementAsync(Guid slotId, string destinationKey, CancellationToken token) => Task.Run(() =>
    {
        var destination = scope.Resolve(destinationKey);
        var original = Read(destination, null, token) ?? throw new OperationConflictException();
        // Retrying an item may leave an earlier version in its first slot.
        var path = ReplacementPath(slotId, destination);
        if (Taken(path))
        {
            slotId = Guid.NewGuid();
            path = ReplacementPath(slotId, destination);
            if (Taken(path)) throw new OperationConflictException();
        }
        return new ReplacementPlan(slotId, path, original);
    }, token);

    public Task<ReplacementState> ReconcileReplacementAsync(OperationPlan plan, OperationFile verifiedPartial,
        CancellationToken token) => Task.Run(() =>
    {
        // Recovery must also work when the source has disappeared or is no longer accessible.
        var destination = scope.Resolve(plan.DestinationKey);
        var replacement = plan.Replacement ?? throw new ArgumentException("Missing replacement plan.", nameof(plan));
        var retained = ReplacementPath(replacement.SlotId, destination, replacement.RetentionKey);
        var displaced = Read(retained, null, token);
        if (displaced is null)
            return Read(destination, null, token) == replacement.Original
                ? ReplacementState.OriginalInPlace : ReplacementState.OriginalMissing;
        if (displaced != replacement.Original) throw new OperationConflictException();
        if (Taken(destination))
            return Read(destination, null, token) == verifiedPartial ? ReplacementState.Promoted : ReplacementState.Retained;

        Rename(retained, destination);
        if (Read(destination, null, token) != replacement.Original) throw new OperationConflictException();
        return ReplacementState.OriginalInPlace;
    }, token);

    private string ReplacementPath(Guid slotId, string destination, string? recorded = null)
    {
        var path = scope.DisplacedDestinationPath(slotId, destination);
        if (recorded is not null && path != recorded)
            throw new OperationConflictException();
        LocalFileScope.CheckNoLinks(scope.RootOf(destination), Path.GetDirectoryName(path)!, includeLast: true);
        return path;
    }

    public string PartialKey(Guid operationId, string destinationKey) =>
        scope.PartialPath(operationId, scope.Resolve(destinationKey));

    private OperationSnapshot Apply(Guid id, OperationPlan plan, OperationBoundary boundary,
        OperationSnapshot observedBefore, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var paths = Locate(id, plan);
        observedBefore = observedBefore.ForMode(plan.Mode);
        if (Observe(id, paths, token).ForMode(plan.Mode) != observedBefore ||
            observedBefore.Source != plan.ExpectedSource.ForMode(plan.Mode))
            throw new OperationConflictException();
        var source = plan.ExpectedSource;
        if (boundary != OperationBoundary.RetainSource && (observedBefore.Destination != plan.Replacement?.Original ||
            observedBefore.DisplacedDestination is not null || observedBefore.RetainedSource is not null))
            throw new OperationConflictException();
        switch (boundary)
        {
            case OperationBoundary.CreatePartial:
                if (observedBefore.Partial is not null)
                    throw new OperationConflictException();
                Directory.CreateDirectory(Path.GetDirectoryName(paths.Destination)!);
                LocalFileScope.CheckNoLinks(scope.RootOf(paths.Destination), Path.GetDirectoryName(paths.Destination)!, includeLast: true);
                EnsureSpace(paths.Partial, source.Length);
                using (var created = new FileStream(paths.Partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    created.Flush(flushToDisk: true);
                Fault?.Invoke("partial-created", id);
                break;
            case OperationBoundary.WriteAndFlush:
                if (observedBefore.Partial is not { } partial || partial.Length > source.Length)
                    throw new OperationConflictException();
                Write(id, paths, source, partial, token);
                Fault?.Invoke("written", id);
                break;
            case OperationBoundary.Promote:
                if (observedBefore.Partial is not { } complete || complete.Length != source.Length || complete.Sha256 != source.Sha256)
                    throw new OperationConflictException();
                Fault?.Invoke("before-promote", id);
                if (paths.Displaced is { } displaced)
                {
                    CreateRetentionFolder(Path.GetDirectoryName(displaced)!);
                    if (Observe(id, Locate(id, plan), token).ForMode(plan.Mode) != observedBefore)
                        throw new OperationConflictException();
                    Rename(paths.Destination, displaced);
                    Fault?.Invoke("after-displace", id);
                    token.ThrowIfCancellationRequested();
                }
                Rename(paths.Partial, paths.Destination);
                Fault?.Invoke("after-promote", id);
                break;
            case OperationBoundary.RetainSource:
                if (plan.Mode != OperationMode.Move || observedBefore.Partial is not null || observedBefore.RetainedSource is not null ||
                    observedBefore.Destination is not { } promoted || promoted.Length != source.Length || promoted.Sha256 != source.Sha256)
                    throw new OperationConflictException();
                CreateRetentionFolder(Path.GetDirectoryName(paths.Retained)!);
                Fault?.Invoke("before-retain", id);
                RetainSource(id, paths, source, token);
                Fault?.Invoke("after-retain", id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(boundary));
        }
        return Observe(id, paths, token);
    }

    private void Write(Guid id, Paths paths, OperationFile source, OperationFile partial, CancellationToken token)
    {
        using var input = new FileStream(paths.Source, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.SequentialScan, BufferSize = 0
        });
        using var output = new FileStream(paths.Partial, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 0
        });
        // The handles must be the exact objects the plan and the observation named.
        if (NativeFile.Identity(input.SafeFileHandle) != source.Identity || input.Length != source.Length ||
            NativeFile.Identity(output.SafeFileHandle) != partial.Identity)
            throw new OperationConflictException();
        Forget(paths.Partial);
        var buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
        var check = ArrayPool<byte>.Shared.Rent(chunkBytes);
        try
        {
            var offset = MatchingPrefix(input, output, buffer, check, token);
            if (output.Length != offset) output.SetLength(offset);
            EnsureSpace(paths.Partial, source.Length - offset);
            input.Position = offset;
            output.Position = offset;
            Report(id, offset, 0);
            while (offset < source.Length)
            {
                if (token.IsCancellationRequested)
                {
                    output.Flush(flushToDisk: true);
                    token.ThrowIfCancellationRequested();
                }
                var read = input.Read(buffer, 0, (int)Math.Min(chunkBytes, source.Length - offset));
                if (read == 0) break; // The source shrank; verification will refuse the result.
                output.Write(buffer, 0, read);
                offset += read;
                Report(id, offset, 0);
                Fault?.Invoke("chunk-written", id);
            }
            output.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(check);
            Forget(paths.Partial);
        }
    }

    /// <summary>Longest chunk-aligned prefix of the partial that equals the source.</summary>
    private long MatchingPrefix(FileStream input, FileStream output, byte[] buffer, byte[] check, CancellationToken token)
    {
        var length = Math.Min(output.Length, input.Length);
        input.Position = 0;
        output.Position = 0;
        long matched = 0;
        while (matched < length)
        {
            token.ThrowIfCancellationRequested();
            var size = (int)Math.Min(chunkBytes, length - matched);
            input.ReadExactly(buffer, 0, size);
            output.ReadExactly(check, 0, size);
            if (!buffer.AsSpan(0, size).SequenceEqual(check.AsSpan(0, size))) break;
            matched += size;
        }
        // A trailing piece shorter than a chunk was not a full checkpoint unless it ends the file.
        return matched == length && length == input.Length ? matched : matched - (matched % chunkBytes);
    }

    private OperationSnapshot Observe(Guid id, Paths paths, CancellationToken token) => new(
        Read(paths.Source, null, token, source: true),
        Read(paths.Partial, id, token),
        Read(paths.Destination, paths.Displaced is null ? id : null, token),
        Read(paths.Retained, null, token),
        paths.Displaced is null ? null : Read(paths.Displaced, null, token));

    private OperationFile? Read(string path, Guid? verifying, CancellationToken token, bool source = false)
    {
        token.ThrowIfCancellationRequested();
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("A transfer name is used by a folder or link.");
        using var parent = source ? NativeFile.PinDirectory(Path.GetDirectoryName(path)!) : null;
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.SequentialScan, BufferSize = 0
        });
        return Describe(path, stream, parent, verifying, token);
    }

    private OperationFile Describe(string path, FileStream stream, SafeFileHandle? parent, Guid? verifying,
        CancellationToken token, bool rehash = false)
    {
        var stamp = new Stamp(NativeFile.Identity(stream.SafeFileHandle), stream.Length,
            File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks, NativeFile.ChangeTime(stream.SafeFileHandle));
        var version = parent is null ? null : new SourceVersion(NativeFile.Identity(parent), stamp.LastWriteTicks);
        lock (gate)
            if (!rehash && hashes.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                return new(stamp.Identity, stamp.Length, cached.Sha256) { Version = version };

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
        try
        {
            long done = 0;
            int read;
            while ((read = stream.Read(buffer, 0, chunkBytes)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                done += read;
                if (verifying is { } operation) Report(operation, null, done);
            }
            if (done != stamp.Length) throw new IOException("The file changed while it was read.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        var sha = Convert.ToHexString(hash.GetHashAndReset());
        lock (gate) hashes[path] = (stamp, sha);
        return new(stamp.Identity, stamp.Length, sha) { Version = version };
    }

    private void RetainSource(Guid id, Paths paths, OperationFile expected, CancellationToken token)
    {
        var parentPath = Path.GetDirectoryName(paths.Source)!;
        var retentionPath = Path.GetDirectoryName(paths.Retained)!;
        try
        {
            using var parent = NativeFile.PinDirectory(parentPath);
            using var retention = NativeFile.PinDirectory(retentionPath);
            LocalFileScope.CheckNoLinks(Path.GetPathRoot(parentPath)!, parentPath, includeLast: true);
            LocalFileScope.CheckNoLinks(Path.GetPathRoot(retentionPath)!, retentionPath, includeLast: true);
            using var handle = NativeFile.OpenForRetention(paths.Source);
            using var input = new FileStream(handle, FileAccess.Read, bufferSize: 1);
            // A save can preserve length and last-write time. Rehash while the rename handle
            // excludes writers and other renames, and keep it open through the mutation.
            if (Describe(paths.Source, input, parent, null, token, rehash: true) != expected)
                throw new OperationConflictException();
            Fault?.Invoke("retire-verified", id);
            token.ThrowIfCancellationRequested();
            NativeFile.MoveNoReplace(handle, paths.Retained);
            Forget(paths.Source);
            Forget(paths.Retained);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileAlreadyExistsException)
        {
            throw new OperationConflictException();
        }
    }

    private void Rename(string from, string to)
    {
        try { NativeFile.MoveNoReplace(from, to); }
        catch (FileAlreadyExistsException) { throw new OperationConflictException(); }
        finally
        {
            Forget(from);
            Forget(to);
        }
    }

    private void CreateRetentionFolder(string folder)
    {
        var root = scope.RootOf(folder);
        var retention = Path.Combine(root, scope.RetentionFolderName);
        var created = !Directory.Exists(retention);
        Directory.CreateDirectory(folder);
        if (created) File.SetAttributes(retention, File.GetAttributes(retention) | FileAttributes.Hidden);
        LocalFileScope.CheckNoLinks(root, folder, includeLast: true);
    }

    private void EnsureSpace(string path, long needed)
    {
        var root = Path.GetPathRoot(path)!;
        var free = FreeSpace?.Invoke(root) ?? new DriveInfo(root).AvailableFreeSpace;
        if (free < needed + SpaceMargin) throw new TransferSpaceException();
    }

    private static bool Taken(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void Report(Guid id, long? written, long? verified)
    {
        TransferBytes update;
        lock (gate)
        {
            var current = bytes.GetValueOrDefault(id);
            current = (written ?? current.Written, verified ?? current.Verified);
            bytes[id] = current;
            update = new(id, current.Written, current.Verified);
        }
        BytesChanged?.Invoke(update);
    }

    private void Forget(string path)
    {
        lock (gate) hashes.Remove(path);
    }

    private Paths Locate(Guid id, OperationPlan plan)
    {
        var source = scope.Resolve(plan.SourceKey);
        var destination = scope.Resolve(plan.DestinationKey);
        var displaced = plan.Replacement is { } replacement
            ? ReplacementPath(replacement.SlotId, destination, replacement.RetentionKey)
            : null;
        return new(source, destination, scope.PartialPath(id, destination), scope.RetainedSourcePath(id, source), displaced);
    }

    private sealed record Paths(string Source, string Destination, string Partial, string Retained, string? Displaced);

    private readonly record struct Stamp(string Identity, long Length, long LastWriteTicks, long ChangeTicks);
}
