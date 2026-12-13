using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Starward.GameInstall.SilverPalace;

internal sealed class SilverPalaceResources(HttpClient http)
{
    private const string LauncherVersion = "1.2.8.2351";
    private const string ServerPublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQ8VBykKJbU402qE1GM6+3Z7D4P+PDhuzi9ibuJzpNXCtsThy+I4c5DQhzA9OkjWq3QU+4TFoXU3f4lluzsACPg==";
    private const string RequestSignatureKey = "dnMwVTlKbzFJejNUcEVmblRPUkhtN0Vo";
    private const string ManifestKey = "dnMwVTlKbzFJejNUcEVmblRPUkhtN0Vo";
    private const string ManifestIv = "MWFPUkZnNXRDMkFUNU1CTQ==";
    private const string Service = "launch-server";

    public async Task<SilverPalaceRelease> GetReleaseAsync(CancellationToken cancellation)
    {
        using var clientKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var serverKey = ECDiffieHellman.Create();
        serverKey.ImportSubjectPublicKeyInfo(Convert.FromBase64String(ServerPublicKey), out _);
        using var cipher = new AesGcm(clientKey.DeriveKeyFromHash(serverKey.PublicKey, HashAlgorithmName.SHA256), 16);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new
        {
            appId = "silver", baseVersion = "", clientIp = "", env = "", region = "", launchPlatform = "official",
        });
        byte[] body = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(body.AsSpan(0, 12));
        cipher.Encrypt(body.AsSpan(0, 12), plain, body.AsSpan(12, plain.Length), body.AsSpan(^16));

        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string nonce = Guid.NewGuid().ToString();
        const string endpoint = "https://launch-server-ob.leyuansu.com/api/v2/launch/getGameDataV7";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(Convert.ToBase64String(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Lys-Client-Pub", Convert.ToBase64String(clientKey.ExportSubjectPublicKeyInfo()));
        request.Headers.Add("Lys-Sign", Sign(body, timestamp, nonce));
        request.Headers.Add("Lys-Timestamp", timestamp);
        request.Headers.Add("Lys-Nonce", nonce);
        request.Headers.Add("Lys-Service", Service);
        request.Headers.Add("lys-request-base64encoded", "true");
        request.Headers.Add("X-Launch-Version", LauncherVersion);
        using var response = await http.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        var envelope = await response.Content.ReadFromJsonAsync<LauncherEnvelope>(cancellationToken: cancellation);
        if (envelope is not { Code: 0, Data: not null })
        {
            throw new InvalidDataException($"Silver Palace version request failed ({envelope?.Code}).");
        }

        byte[] encrypted = Convert.FromBase64String(envelope.Data);
        if (encrypted.Length < 28)
        {
            throw new InvalidDataException("Invalid Silver Palace version response.");
        }
        if (response.Headers.TryGetValues("Lys-Sign", out var signatures)
            && !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signatures.Single()),
                Encoding.ASCII.GetBytes(Sign(encrypted, timestamp, nonce))))
        {
            throw new InvalidDataException("Invalid Silver Palace version response signature.");
        }

        byte[] decoded = new byte[encrypted.Length - 28];
        cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(12, decoded.Length), encrypted.AsSpan(^16), decoded);
        var release = JsonSerializer.Deserialize<SilverPalaceRelease>(decoded, JsonSerializerOptions.Web);
        if (release is null || !Version.TryParse(release.Version?.Current, out _) || release.FileListManifest is null
            || release.MainPackageCdnNodes is not { Length: > 0 })
        {
            throw new InvalidDataException("Incomplete Silver Palace release information.");
        }
        if (release.OpenCdnAuth)
        {
            throw new NotSupportedException("This Silver Palace release requires authenticated CDN downloads.");
        }
        return release;
    }

    public async Task<SilverPalaceManifest> GetManifestAsync(SilverPalaceRelease release, CancellationToken cancellation)
    {
        Exception? lastError = null;
        foreach (string node in release.MainPackageCdnNodes)
        {
            try
            {
                byte[] bytes = await http.GetByteArrayAsync(GetCdnUri(node, release.FileListManifest.ManifestFileUrl), cancellation);
                if (!string.Equals(Convert.ToHexString(MD5.HashData(bytes)), release.FileListManifest.ManifestFileMd5,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Silver Palace file manifest checksum mismatch.");
                }
                using var wrapper = JsonDocument.Parse(bytes);
                byte[] encrypted = wrapper.RootElement.GetProperty("encryptData").GetBytesFromBase64();
                using var aes = Aes.Create();
                aes.Key = Convert.FromBase64String(ManifestKey);
                byte[] decoded = aes.DecryptCbc(encrypted, Convert.FromBase64String(ManifestIv));
                var manifest = JsonSerializer.Deserialize<SilverPalaceManifest>(decoded, JsonSerializerOptions.Web);
                if (manifest?.Version != release.Version.Current || manifest.Files is not { Length: > 0 }
                    || manifest.Files.Any(file => file.Size < 0 || file.Md5?.Length != 32 || !file.Md5.All(Uri.IsHexDigit)))
                {
                    throw new InvalidDataException("Invalid Silver Palace file manifest.");
                }
                return manifest;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                lastError = ex;
            }
        }
        throw new IOException("Failed to load the Silver Palace file manifest.", lastError);
    }

    public static Uri GetCdnUri(string node, string path)
    {
        var origin = new Uri(node, UriKind.Absolute);
        var uri = new Uri(origin, path);
        if (origin.Scheme != Uri.UriSchemeHttps || uri.Scheme != origin.Scheme || uri.Authority != origin.Authority
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("Invalid Silver Palace CDN URL.");
        }
        return uri;
    }

    private static string Sign(byte[] bytes, string timestamp, string nonce)
    {
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        byte[] message = Encoding.UTF8.GetBytes($"{timestamp}\n{nonce}\n{Service}\n{digest}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromBase64String(RequestSignatureKey), message));
    }

    private sealed record LauncherEnvelope(int Code, string? Data);
}

internal sealed record SilverPalaceRelease(SilverPalaceVersion Version, SilverPalaceManifestReference FileListManifest,
    string[] MainPackageCdnNodes, bool OpenCdnAuth);

internal sealed record SilverPalaceVersion(string Current);

internal sealed record SilverPalaceManifestReference(string ManifestFileUrl, string ManifestFileMd5);

internal sealed record SilverPalaceManifest(string Version, SilverPalaceFile[] Files);

internal sealed record SilverPalaceFile([property: JsonPropertyName("file_path")] string Path, long Size,
    [property: JsonPropertyName("full_md5")] string Md5, string Url);
