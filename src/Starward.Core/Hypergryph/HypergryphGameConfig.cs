using System.Security.Cryptography;
using System.Text;
using Starward.Core.HoYoPlay;

namespace Starward.Core.Hypergryph;

public static class HypergryphGameConfig
{
    /// <summary>Reads the package version written by the official Arknights launcher.</summary>
    /// <exception cref="InvalidDataException">The config identifies a different game or its entry does not match.</exception>
    public static Task<Version?> GetArknightsInstallVersionAsync(
        GameId gameId, string installPath, CancellationToken cancellationToken = default, bool allowIncompleteExecutable = false)
        => ReadInstallVersionAsync(gameId, installPath, allowIncompleteExecutable, finishCommit: false, cancellationToken);

    public static Task<Version?> ResumeArknightsVersionCommitAsync(
        GameId gameId, string installPath, CancellationToken cancellationToken, bool allowIncompleteExecutable)
        => ReadInstallVersionAsync(gameId, installPath, allowIncompleteExecutable, finishCommit: true, cancellationToken);

    private sealed record GameConfig(Version Version, string ExecutableMD5, string Fingerprint);

    private static async Task<Version?> ReadInstallVersionAsync(GameId gameId, string installPath,
        bool allowIncompleteExecutable, bool finishCommit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HypergryphGameConstants.IsArknights(gameId.GameBiz))
        {
            return null;
        }

        string configPath = Path.Combine(installPath, "config.ini");
        GameConfig? config = await ReadConfigAsync(gameId, configPath, cancellationToken);
        if (config is null)
        {
            return null;
        }
        string exePath = Path.Combine(installPath, HypergryphGameConstants.GetGameProfile(gameId).ExeName);
        string actualHash;
        try
        {
            using FileStream executable = File.OpenRead(exePath);
            actualHash = Convert.ToHexString(await MD5.HashDataAsync(executable, cancellationToken));
        }
        catch (FileNotFoundException ex)
        {
            if (allowIncompleteExecutable)
            {
                return null;
            }
            throw new InvalidDataException("The Arknights executable specified by the installed config is missing.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (string.Equals(actualHash, config.ExecutableMD5, StringComparison.OrdinalIgnoreCase))
        {
            return config.Version;
        }

        // The official config is the last file published. Recognize only the exact old config,
        // released game_files and new executable for which this installer prepared a commit.
        string gameFilesPath = Path.Combine(installPath, "game_files");
        if (File.Exists(gameFilesPath))
        {
            using FileStream manifest = File.OpenRead(gameFilesPath);
            string gameFilesMD5 = Convert.ToHexString(await MD5.HashDataAsync(manifest, cancellationToken));
            string pending = GetPendingConfigPath(installPath, config, gameFilesMD5);
            if (File.Exists(pending))
            {
                GameConfig? next = await ReadConfigAsync(gameId, pending, cancellationToken);
                if (next is null || next.Version <= config.Version
                    || !string.Equals(actualHash, next.ExecutableMD5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The pending Arknights config does not match the installed executable.");
                }
                if (finishCommit)
                {
                    File.Move(pending, configPath, true);
                    return next.Version;
                }
                return config.Version;
            }
        }
        if (allowIncompleteExecutable)
        {
            return null;
        }
        throw new InvalidDataException("The Arknights executable does not match its installed config.");
    }

    public static async Task<string> PrepareArknightsVersionCommitAsync(GameId gameId, string installPath,
        string stagedConfig, string stagedExecutable, string targetVersion, string gameFilesMD5, CancellationToken cancellationToken)
    {
        if (gameFilesMD5 is not { Length: 32 } || !gameFilesMD5.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("The Arknights release manifest checksum is invalid.");
        }
        GameConfig? next = await ReadConfigAsync(gameId, stagedConfig, cancellationToken);
        if (next is null || next.Version.ToString() != targetVersion)
        {
            throw new InvalidDataException("The staged Arknights config does not identify the target release.");
        }
        using (FileStream exe = File.OpenRead(stagedExecutable))
        {
            string hash = Convert.ToHexString(await MD5.HashDataAsync(exe, cancellationToken));
            if (!string.Equals(hash, next.ExecutableMD5, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The staged Arknights executable does not match its target config.");
            }
        }
        GameConfig? current = await ReadConfigAsync(gameId, Path.Combine(installPath, "config.ini"), cancellationToken);
        if (current is null || current.Version >= next.Version)
        {
            return stagedConfig;
        }
        string pending = GetPendingConfigPath(installPath, current, gameFilesMD5);
        File.Move(stagedConfig, pending, true);
        return pending;
    }

    private static string GetPendingConfigPath(string installPath, GameConfig source, string gameFilesMD5)
        => Path.Combine(HypergryphInstallMetadata.GetMetadataDirectory(installPath),
            $"arknights-commit-{source.Fingerprint}-{gameFilesMD5.ToUpperInvariant()}.ini");

    private static async Task<GameConfig?> ReadConfigAsync(GameId gameId, string path, CancellationToken cancellationToken)
    {
        Dictionary<string, string> config;
        string fingerprint;
        try
        {
            using FileStream stream = File.OpenRead(path);
            long size = stream.Length;
            if (size is 0 or > 64 * 1024 || size % 16 != 0)
            {
                return null;
            }
            byte[] encrypted = new byte[(int)size];
            await stream.ReadExactlyAsync(encrypted, cancellationToken);
            config = ReadGameSection(HypergryphLauncherClient.DecryptLauncherFile(encrypted));
            fingerprint = Convert.ToHexString(SHA256.HashData(encrypted));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }

        if (!config.TryGetValue("appcode", out string? appCode))
        {
            return null;
        }
        HypergryphGameProfile profile = HypergryphGameConstants.GetGameProfile(gameId);
        if (appCode != profile.GameAppCode || config.GetValueOrDefault("channel") != profile.Channel
            || config.GetValueOrDefault("sub_channel") != profile.SubChannel)
        {
            throw new InvalidDataException("The Arknights installation belongs to a different game or channel.");
        }
        if (!string.Equals(config.GetValueOrDefault("entry"), profile.ExeName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Arknights installation has an unexpected game executable.");
        }
        if (!Version.TryParse(config.GetValueOrDefault("version"), out Version? version))
        {
            return null;
        }
        string? expectedHash = config.GetValueOrDefault("entry_md5");
        if (expectedHash is not { Length: 32 } || !expectedHash.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("The Arknights executable checksum is invalid.");
        }

        return new(version, expectedHash, fingerprint);
    }

    private static Dictionary<string, string> ReadGameSection(byte[] plaintext)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StreamReader(new MemoryStream(plaintext), Encoding.UTF8);
        bool inGameSection = false;
        while (reader.ReadLine() is string line)
        {
            line = line.Trim();
            if (line.StartsWith('['))
            {
                inGameSection = string.Equals(line, "[Game]", StringComparison.OrdinalIgnoreCase);
            }
            else if (inGameSection && !line.StartsWith(';') && !line.StartsWith('#'))
            {
                int delimiter = line.IndexOf('=');
                if (delimiter > 0)
                {
                    values[line[..delimiter].Trim()] = line[(delimiter + 1)..].Trim();
                }
            }
        }
        return values;
    }
}
