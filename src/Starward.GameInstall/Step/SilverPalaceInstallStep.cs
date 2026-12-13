using Microsoft.Extensions.DependencyInjection;
using Polly;
using Starward.Core.SilverPalace;
using Starward.GameInstall.Service;
using Starward.GameInstall.SilverPalace;
using System.Text.Json;

namespace Starward.GameInstall.Step;

internal sealed class SilverPalaceInstallStep : StepBase
{
    private readonly IHttpClientFactory _httpClientFactory;

    public SilverPalaceInstallStep(GameInstallContext context, IServiceProvider services) : base(context, services)
    {
        _httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
    }

    protected override async Task ExecuteInternalAsync(CancellationToken cancellation)
    {
        var root = new DirectoryInfo(_context.InstallPath);
        using var http = _httpClientFactory.CreateClient();
        var resources = new SilverPalaceResources(http);
        var release = await resources.GetReleaseAsync(cancellation);
        var manifest = await resources.GetManifestAsync(release, cancellation);
        string marker = GetSafePath(root, $"{SilverPalaceGame.StagingDirectory}/{SilverPalaceGame.IncompleteMarker}");

        string lockPath = GetSafePath(root, $"{SilverPalaceGame.StagingDirectory}/install.lock");
        string inventory = GetSafePath(root, $"{SilverPalaceGame.StagingDirectory}/files.json");
        string nextInventory = GetSafePath(root, $"{SilverPalaceGame.StagingDirectory}/files.tmp");
        CreateDirectoryForFile(lockPath);
        using var installLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = manifest.Files.Select(file =>
        {
            string target = GetSafePath(root, file.Path);
            if (file.Path.Equals(SilverPalaceGame.StagingDirectory, StringComparison.OrdinalIgnoreCase)
                || file.Path.StartsWith(SilverPalaceGame.StagingDirectory + "/", StringComparison.OrdinalIgnoreCase)
                || !targets.Add(target))
            {
                throw new InvalidDataException("Invalid or duplicate Silver Palace file path.");
            }
            return (File: file, Target: target);
        }).ToArray();
        _context.Step = RunnerStep.Verifying;
        _context.ProgressDisplay = ProgressDisplay.Progress;
        _context.PercentProgress = 0;
        _context.NetworkTotalBytes = _context.NetworkFinishedBytes = _context.StorageFinishedBytes = 0;

        Version targetVersion = Version.Parse(manifest.Version);
        bool sameBaseVersion = await SilverPalaceGame.ReadInstalledVersionAsync(root.FullName, cancellation)
            == targetVersion && !SilverPalaceGame.IsInstallationIncomplete(root.FullName);
        var pending = new List<(SilverPalaceFile File, string Target, string Staged)>();
        long remainingBytes = 0;
        for (int i = 0; i < files.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var (file, target) = files[i];
            // The game advances this marker when it installs in-game resources.
            bool preserveRuntimeVersion = sameBaseVersion
                && file.Path.Equals(SilverPalaceGame.RuntimeVersionPath, StringComparison.OrdinalIgnoreCase)
                && File.Exists(target)
                && Version.TryParse((await File.ReadAllTextAsync(target, cancellation)).Trim(), out var runtimeVersion)
                && runtimeVersion > targetVersion;
            if (!preserveRuntimeVersion && !await MatchesAsync(target, file, cancellation))
            {
                string staged = GetSafePath(root, $"{SilverPalaceGame.StagingDirectory}/{manifest.Version}/{i}-{file.Md5}");
                var partial = new FileInfo(staged);
                remainingBytes += file.Size - (partial.Exists ? Math.Min(file.Size, partial.Length) : 0);
                pending.Add((file, target, staged));
            }
            _context.PercentProgress = (double)(i + 1) / files.Length;
        }

        SilverPalaceFile[] previousFiles = [];
        if (File.Exists(inventory))
        {
            using var stream = File.OpenRead(inventory);
            previousFiles = await JsonSerializer.DeserializeAsync<SilverPalaceFile[]>(stream, cancellationToken: cancellation) ?? [];
        }

        if (remainingBytes > 0 && new DriveInfo(root.FullName).AvailableFreeSpace < remainingBytes)
        {
            throw new IOException("Insufficient disk space for Silver Palace.");
        }

        await File.WriteAllTextAsync(marker, manifest.Version, cancellation);
        if (pending.Count > 0)
        {
            _context.Step = RunnerStep.Downloading;
            _context.NetworkTotalBytes = pending.Sum(item => item.File.Size);
            _context.ProgressDisplay = ProgressDisplay.NetworkBytes | ProgressDisplay.NetworkSpeed;
            await Parallel.ForEachAsync(pending, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellation,
            }, async (item, token) =>
            {
                var (file, target, staged) = item;
                await DownloadFileAsync(release.MainPackageCdnNodes, file, staged, token);
                token.ThrowIfCancellationRequested();
                CreateDirectoryForFile(target);
                File.Move(staged, target, overwrite: true);
            });
        }

        cancellation.ThrowIfCancellationRequested();
        _context.Step = RunnerStep.Verifying;
        _context.ProgressDisplay = ProgressDisplay.Progress;
        foreach (var file in previousFiles)
        {
            cancellation.ThrowIfCancellationRequested();
            string target = GetSafePath(root, file.Path);
            if (!targets.Contains(target) && !file.Path.StartsWith(SilverPalaceGame.StagingDirectory, StringComparison.OrdinalIgnoreCase)
                && await MatchesAsync(target, file, cancellation))
            {
                File.Delete(target);
            }
        }
        await using (var stream = File.Create(nextInventory))
        {
            await JsonSerializer.SerializeAsync(stream, manifest.Files.Select(file => file with { Url = "" }), cancellationToken: cancellation);
        }
        File.Move(nextInventory, inventory, overwrite: true);
        File.Delete(marker);
    }

    private async Task DownloadFileAsync(string[] nodes, SilverPalaceFile file, string staged, CancellationToken cancellation)
    {
        Exception? lastError = null;
        foreach (string node in nodes)
        {
            string url = SilverPalaceResources.GetCdnUri(node, file.Url).AbsoluteUri;
            try
            {
                await _polly.ExecuteAsync(async token =>
                {
                    await _downloadService.DownloadToFileAsync(staged, url, file.Size, _context, token);
                    if (!await MatchesAsync(staged, file, token))
                    {
                        long length = new FileInfo(staged).Length;
                        _context.AddNetworkBytes(-length);
                        _context.AddStorageBytes(-length);
                        if (length >= file.Size)
                        {
                            File.Delete(staged);
                        }
                        throw new InvalidDataException($"Silver Palace download did not verify: {file.Path}");
                    }
                }, cancellation);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                lastError = ex;
            }
        }
        throw new IOException($"Failed to download Silver Palace file: {file.Path}", lastError);
    }

    private static async Task<bool> MatchesAsync(string path, SilverPalaceFile file, CancellationToken cancellation)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == file.Size
            && string.Equals(await HashService.GetFileMD5Async(path, cancellation), file.Md5, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetSafePath(DirectoryInfo root, string relativePath)
    {
        string[] parts = relativePath.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
            || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') || part.Contains('\\')))
        {
            throw new InvalidDataException("Invalid Silver Palace file path.");
        }

        CheckReparsePoint(root);
        string path = root.FullName;
        for (int i = 0; i < parts.Length; i++)
        {
            path = Path.Combine(path, parts[i]);
            CheckReparsePoint(i == parts.Length - 1 ? new FileInfo(path) : new DirectoryInfo(path));
        }
        return path;
    }

    private static void CheckReparsePoint(FileSystemInfo info)
    {
        if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new IOException($"Silver Palace installation path contains a link: {info.FullName}");
        }
    }
}
