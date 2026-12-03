using Microsoft.Extensions.Logging;
using Starward.Core.Hypergryph;
using Starward.GameInstall.Service;
using System.Security.Cryptography;
using System.Text;

namespace Starward.GameInstall.Step;

internal sealed partial class HypergryphInstallStep
{
    // Keep the previously installed version detectable until the update has been verified.
    private static readonly HashSet<string> ArknightsVersionFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "game_files", "verify_files", HypergryphGameConstants.ArknightsExeName, "config.ini",
    };

    private async Task InstallArknightsV2PatchAsync(GameInstallContext context, string stagingPath,
        HypergryphLatestGame latest, HypergryphGamePatch patch, HypergryphPatchManifest manifest,
        CancellationToken cancellationToken)
    {
        if (manifest.Version != latest.Version)
        {
            throw new InvalidDataException("The Arknights patch targets a different release.");
        }
        string verifyPath = GetGameFilePath(stagingPath, "verify_files");
        if (!File.Exists(verifyPath) && !string.IsNullOrWhiteSpace(patch.V2VerifyFilesUrl))
        {
            byte[] bytes = await _launcherClient.GetV2VerifyFilesAsync(patch, cancellationToken);
            await File.WriteAllBytesAsync(verifyPath, bytes, cancellationToken);
        }
        HypergryphV2VerifyManifest verify = File.Exists(verifyPath)
            ? HypergryphLauncherClient.ReadV2VerifyFiles(await File.ReadAllBytesAsync(verifyPath, cancellationToken), patch)
            : await ReadV2VerifyManifestAsync(stagingPath, cancellationToken);
        if (verify.Move is null || verify.Patch is null || (verify.Move.Count == 0 && verify.Patch.Count == 0))
        {
            throw new InvalidDataException("The Arknights patch contains no verification targets.");
        }

        context.Step = RunnerStep.Patching;
        context.ProgressDisplay = ProgressDisplay.Progress;
        List<HypergryphVerifyFile> repair = [];
        await ApplyV2ManifestAsync(context, stagingPath, manifest, cancellationToken, repair);
        MoveRootOverlay(stagingPath, context.InstallPath, ArknightsVersionFiles);
        await DeleteListedFilesAsync(stagingPath, context.InstallPath, cancellationToken);
        await VerifyAndRepairArknightsFilesAsync(context, latest.Package, verify.Move.Concat(verify.Patch).Concat(repair),
            stagingPath, cancellationToken);

        string gameFiles = GetGameFilePath(stagingPath, "game_files");
        string candidate = File.Exists(gameFiles) ? gameFiles : GetGameFilePath(context.InstallPath, "game_files");
        if (!File.Exists(candidate) || !await HashService.CheckFileMD5Async(candidate, new FileInfo(candidate).Length,
            latest.Package.GameFilesMD5, cancellationToken))
        {
            byte[] bytes = await _launcherClient.GetGameFilesAsync(latest.Package, cancellationToken);
            await File.WriteAllBytesAsync(gameFiles, bytes, cancellationToken);
        }
        string exeName = HypergryphGameConstants.ArknightsExeName;
        if (!File.Exists(GetGameFilePath(stagingPath, exeName)) && !File.Exists(GetGameFilePath(context.InstallPath, exeName)))
        {
            throw new FileNotFoundException("The updated Arknights executable is missing.", exeName);
        }
        cancellationToken.ThrowIfCancellationRequested();
        string stagedExe = GetGameFilePath(stagingPath, exeName);
        string stagedConfig = GetGameFilePath(stagingPath, "config.ini");
        if (File.Exists(stagedExe) && File.Exists(stagedConfig))
        {
            stagedConfig = await HypergryphGameConfig.PrepareArknightsVersionCommitAsync(context.GameId, context.InstallPath,
                stagedConfig, stagedExe, latest.Version, latest.Package.GameFilesMD5, cancellationToken);
        }
        foreach (string name in new[] { "game_files", "verify_files", exeName, "config.ini" })
        {
            string staged = name == "config.ini" ? stagedConfig : GetGameFilePath(stagingPath, name);
            if (File.Exists(staged))
            {
                File.Move(staged, GetGameFilePath(context.InstallPath, name), true);
            }
        }
        await VerifyInstalledGameAsync(context, latest, CancellationToken.None);
        await WriteInstalledMetadataAsync(context, latest, CancellationToken.None);
        context.PercentProgress = 1;
        context.StorageFinishedBytes = context.StorageTotalBytes;
    }

    private async Task VerifyAndRepairArknightsFilesAsync(GameInstallContext context, HypergryphGamePackage package,
        IEnumerable<HypergryphVerifyFile> files, string stagingPath, CancellationToken cancellationToken)
    {
        context.Step = RunnerStep.Verifying;
        context.ProgressDisplay = ProgressDisplay.Progress;
        var targets = new Dictionary<string, HypergryphVerifyFile>(StringComparer.OrdinalIgnoreCase);
        foreach (HypergryphVerifyFile file in files)
        {
            string relative = file.Path.Replace('\\', '/');
            ValidateArknightsTarget(relative, file.Size, file.MD5);
            if (targets.TryGetValue(relative, out var previous)
                && (previous.Size != file.Size || !string.Equals(previous.MD5, file.MD5, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"Conflicting Arknights verification targets: {relative}.");
            }
            targets[relative] = file;
        }
        List<(string Path, string Target, HypergryphVerifyFile File)> missing = [];
        int checkedCount = 0;
        foreach (var (relative, file) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string installed = GetGameFilePath(context.InstallPath, relative);
            string target = ArknightsVersionFiles.Contains(relative) ? GetGameFilePath(stagingPath, relative) : installed;
            string current = File.Exists(target) ? target : installed;
            if (!await HashService.CheckFileMD5Async(current, file.Size, file.MD5, cancellationToken))
            {
                missing.Add((relative, target, file));
            }
            context.PercentProgress = (double)++checkedCount / targets.Count;
        }
        if (missing.Count == 0)
        {
            return;
        }
        if (!Uri.TryCreate(package.FilePath, UriKind.Absolute, out var releaseRoot) || releaseRoot.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("The official Arknights release file URL is missing or invalid.");
        }

        long bytes = missing.Sum(x => x.File.Size);
        _stepLogger.LogInformation("Downloading {Count} missing or mismatched Arknights release files ({Bytes} bytes).", missing.Count, bytes);
        context.Step = RunnerStep.Downloading;
        context.ProgressDisplay = ProgressDisplay.NetworkBytes | ProgressDisplay.NetworkSpeed;
        context.NetworkTotalBytes = bytes;
        context.NetworkFinishedBytes = 0;
        string cache = GetGameFilePath(context.InstallPath, ".starward/downloads/v2-repair");
        Directory.CreateDirectory(cache);
        await Parallel.ForEachAsync(missing,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = DownloadConcurrency },
            async (item, token) =>
            {
                string pathHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Path)));
                string cached = GetGameFilePath(cache, $"{pathHash}-{item.File.MD5}");
                string relativeUrl = string.Join('/', item.Path.Split('/').Select(Uri.EscapeDataString));
                await DownloadWithRetryAsync(context, cached, $"{package.FilePath.TrimEnd('/')}/{relativeUrl}",
                    item.File.Size, item.File.MD5, token);
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                File.Move(cached, item.Target, true);
            });
    }

    private static void ValidateArknightsTarget(string path, long size, string md5)
    {
        string[] parts = path.Split('/');
        if (size < 0 || md5 is not { Length: 32 } || !md5.All(Uri.IsHexDigit)
            || parts[0].Equals(HypergryphInstallMetadata.MetadataDirectoryName, StringComparison.OrdinalIgnoreCase)
            || parts.Any(s => s.Length == 0 || s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new InvalidDataException($"The Arknights patch has an invalid release target: {path}.");
        }
    }
}
