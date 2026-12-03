using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Starward.Core.Hypergryph;

public sealed class HypergryphPackageCache
{
    private readonly ConcurrentDictionary<string, (long Size, DateTime Modified, string MD5)> _hashes = new(StringComparer.OrdinalIgnoreCase);

    // Keep this instance across UI refreshes. Each installation uses its own instance and verifies the bytes again.
    // During install the caller can keep borrowed files readable and stable until extraction finishes.
    // It owns the returned handles, including any added before an exception or cancellation.
    public async Task<string?[]> FindVerifiedPartsAsync(string installPath, IReadOnlyList<HypergryphPackagePart> parts,
        CancellationToken cancellationToken, ICollection<FileStream>? borrowedFiles = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keys = parts.Select(p => (Size: p.PackageSize, MD5: p.MD5.ToUpperInvariant())).ToArray();
        var wanted = keys.GroupBy(key => key.Size).ToDictionary(g => g.Key, g => g.Select(key => key.MD5).ToHashSet());
        var matched = new Dictionary<(long, string), string>();
        string ownedDirectory = HypergryphInstallMetadata.GetDownloadsDirectory(installPath);
        foreach (string directory in GetCacheDirectories(installPath))
        {
            bool holdFile = borrowedFiles is not null && !string.Equals(directory, ownedDirectory, StringComparison.OrdinalIgnoreCase);
            foreach (string path in GetEntries(directory, directories: false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileStream? stream = null;
                try
                {
                    var file = new FileInfo(path);
                    if (!wanted.ContainsKey(file.Length))
                    {
                        continue;
                    }
                    if (holdFile)
                    {
                        stream = OpenForVerification(path);
                        file.Refresh();
                    }
                    long size = file.Length;
                    if (!wanted.TryGetValue(size, out var hashes))
                    {
                        continue;
                    }
                    DateTime modified = file.LastWriteTimeUtc;
                    if (!_hashes.TryGetValue(path, out var previous) || previous.Size != size || previous.Modified != modified || holdFile)
                    {
                        stream ??= OpenForVerification(path);
                        previous = (stream.Length, modified, Convert.ToHexString(await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)));
                        _hashes[path] = previous;
                    }
                    if (previous.Size == size && hashes.Remove(previous.MD5))
                    {
                        matched.Add((size, previous.MD5), path);
                        if (holdFile)
                        {
                            borrowedFiles!.Add(stream!);
                            stream = null;
                        }
                        if (hashes.Count == 0)
                        {
                            wanted.Remove(size);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The other launcher may still be writing or removing its cache.
                }
                finally
                {
                    stream?.Dispose();
                }
                if (wanted.Count == 0)
                {
                    break;
                }
            }
            if (wanted.Count == 0)
            {
                break;
            }
        }
        return keys.Select(key => matched.GetValueOrDefault(key)).ToArray();
    }

    private static FileStream OpenForVerification(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);

    private static IEnumerable<string> GetCacheDirectories(string installPath)
    {
        yield return HypergryphInstallMetadata.GetDownloadsDirectory(installPath);
        foreach (string task in GetEntries(Path.Combine(installPath, "launcher_tmp"), directories: true))
        {
            yield return Path.Combine(task, "preload");
            yield return Path.Combine(task, "predownload");
        }
    }

    private static string[] GetEntries(string path, bool directories)
    {
        try
        {
            return directories ? Directory.GetDirectories(path) : Directory.GetFiles(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
