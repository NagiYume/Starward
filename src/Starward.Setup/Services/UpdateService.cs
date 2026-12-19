using Starward.Setup.Core;
using System.IO.Compression;
using System.Net;

namespace Starward.Setup.Services;

public class UpdateService : DownloadService
{

    public ReleaseManifest ReleaseManifest { get; set; }


    public string OldVersion { get; private set; }

    public string NewVersion { get; private set; }




    public async Task UpdateAsync(string installFolder, string oldVersion, ReleaseInfoDiff diff, CancellationToken cancellation = default)
    {
        RecreateHttpClient();

        ReleaseManifest = await GetReleaseManifestAsync(diff.ManifestUrl, cancellation).ConfigureAwait(false);
        if (ReleaseManifest.DiffVersion != oldVersion)
        {
            throw new InvalidDataException($"Unexpected baseline in update manifest: {ReleaseManifest.DiffVersion}.");
        }
        OldVersion = oldVersion;
        NewVersion = ReleaseManifest.Version;

        await Task.Run(() =>
        {
            string[] files = Directory.GetFiles(installFolder, "*", SearchOption.AllDirectories);
            foreach (string file in files)
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }, cancellation).ConfigureAwait(false);

        await Task.Delay(1000, cancellation).ConfigureAwait(false);

        await DownloadDiffFilesAsync(installFolder, cancellation).ConfigureAwait(false);

        await CheckFilesAsync(installFolder, cancellation).ConfigureAwait(false);

        foreach (var item in ReleaseManifest.DeleteFiles ?? [])
        {
            string path = Path.Combine(installFolder, item);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        CopySetupFile(installFolder);

        string updateFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Starward\update");
        if (Directory.Exists(updateFolder))
        {
            Directory.Delete(updateFolder, true);
        }

        RegistryHelper.WriteUninstallInfo(installFolder, ReleaseManifest.Version, ReleaseManifest.Size + new FileInfo(Environment.ProcessPath!).Length);
        RegistryHelper.WriteUrlProtocol(installFolder);

    }




    public async Task<ReleaseInfoDetail> GetTargetReleaseAsync(string? newVersion, bool preview, CancellationToken cancellation = default)
    {
        if (!string.IsNullOrWhiteSpace(newVersion))
        {
            try
            {
                return await GetReleaseInfoAsync(newVersion, cancellation).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }

        return await GetReleaseInfoAsync(preview, cancellation).ConfigureAwait(false);
    }



    private async Task DownloadDiffFilesAsync(string installFolder, CancellationToken cancellation = default)
    {
        string updateFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Starward\update");
        Directory.CreateDirectory(updateFolder);

        TotalBytes = ReleaseManifest.DiffSize;
        DownloadBytes = 0;

        List<(string Id, long Size, string Hash, string? Suffix)> list = new();
        foreach (var item in ReleaseManifest.Files)
        {
            if (item.Patch is null && item.BundleOffset is null)
            {
                list.Add((item.Id, item.CompressedSize, item.CompressedHash, item.UrlSuffix));
            }
            else if (item.Patch?.Id is not null && item.Patch?.PatchHash is not null)
            {
                list.Add((item.Patch.Id, item.Patch.PatchSize, item.Patch.PatchHash, item.Patch.UrlSuffix));
            }
        }
        list = list.DistinctBy(x => x.Id).ToList();

        await Parallel.ForEachAsync(list, cancellation, async (item, token) =>
        {
            string url = ReleaseManifest.UrlPrefix + item.Id + (item.Suffix ?? ReleaseManifest.UrlSuffix);
            string path = Path.Combine(updateFolder, item.Id);

            await RetryHelper.ExecuteAsync(async retryToken => await DownloadFileAndCheckFileHashAsync(url, path, item.Size, item.Hash, retryToken).ConfigureAwait(false), token).ConfigureAwait(false);

        }).ConfigureAwait(false);

        TotalBytes = 0;
        DownloadBytes = 0;

        await Parallel.ForEachAsync(ReleaseManifest.Files, cancellation, async (item, token) =>
        {
            string path = Path.Combine(installFolder, item.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string idPath = Path.Combine(updateFolder, item.Patch?.Id ?? item.Id);
            if (item.Patch is null && File.Exists(idPath))
            {
                using var fs = File.OpenRead(idPath);
                using var zstd = new ZstandardStream(fs, CompressionMode.Decompress, leaveOpen: true);
                using var output = File.Create(path);
                await zstd.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }
            else if (item.Patch?.Id is not null && File.Exists(idPath) && File.Exists(Path.Combine(installFolder, item.Patch.OldPath)))
            {
                if (await CheckFileHashAsync(path, item.Patch.OldFileHash, item.Patch.OldFileSize, cancellation).ConfigureAwait(false))
                {
                    string temp = path + ".tmp";
                    bool success = false;
                    try
                    {
                        using var fs_diff = new FileSliceStream(idPath, item.Patch.Offset, item.Patch.Length);
                        using var fs_source = File.OpenRead(Path.Combine(installFolder, item.Patch.OldPath));
                        using var fs_target = File.Create(temp);
                        await HPatch.HPatch.TryPatchAsync(fs_source, fs_diff, fs_target, token);
                        success = true;
                    }
                    catch { }
                    if (success)
                    {
                        File.Move(temp, path, true);
                    }
                    else if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
            }
        }).ConfigureAwait(false);
    }



    private async Task CheckFilesAsync(string installFolder, CancellationToken cancellation = default)
    {
        TotalBytes = ReleaseManifest.Size;
        DownloadBytes = 0;

        await Parallel.ForEachAsync(ReleaseManifest.Files, cancellation, async (item, token) =>
        {
            string path = Path.Combine(installFolder, item.Path);
            await RetryHelper.ExecuteAsync(async retryToken =>
            {
                if (await CheckFileHashAsync(path, item.Hash, item.Size, retryToken).ConfigureAwait(false))
                {
                    Interlocked.Add(ref _downloadBytes, item.Size);
                }
                else
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                    await DownloadZstdFileAsync(ReleaseManifest, item, path, retryToken).ConfigureAwait(false);
                    if (!await CheckFileHashAsync(path, item.Hash, item.Size, retryToken).ConfigureAwait(false))
                    {
                        File.Delete(path);
                        throw new Exception($"File hash mismatch after download: {path}");
                    }
                }
            }, cancellation).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }




}
