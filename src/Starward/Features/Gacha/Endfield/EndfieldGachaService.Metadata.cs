using Dapper;
using Starward.Features.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Gacha.Endfield;

internal sealed partial class EndfieldGachaService
{
    private const string AkeDataBaseUrl = "https://data.akedata.wiki";
    private const string AkeDataManifestUrl = $"{AkeDataBaseUrl}/manifest.json";
    private const string CharacterIconBaseUrl = $"{AkeDataBaseUrl}/public/images/assets/beyond/dynamicassets/gameplay/ui/sprites/charremoteicon/icon_";
    private const string WeaponIconBaseUrl = $"{AkeDataBaseUrl}/public/images/assets/beyond/dynamicassets/gameplay/ui/sprites/itemicon/";
    private const string GachaInfoVersionKey = "EndfieldGachaInfoVersion";

    private readonly SemaphoreSlim _gachaInfoLock = new(1, 1);

    public async Task<bool> UpdateGachaInfoAsync(CancellationToken cancellationToken = default)
    {
        await _gachaInfoLock.WaitAsync(cancellationToken);
        try
        {
            using JsonDocument manifest = await GetJsonAsync(AkeDataManifestUrl, cancellationToken);
            (string version, string tableCfgPath) = GetLatestTableCfg(manifest.RootElement);

            using var connection = DatabaseService.CreateConnection();
            int cachedItemCount = connection.QueryFirst<int>(
                "SELECT COUNT(*) FROM EndfieldGachaInfo WHERE RecordType = 'weapon';");
            int cachedCharacterCount = connection.QueryFirst<int>(
                "SELECT COUNT(*) FROM EndfieldGachaInfo WHERE RecordType = 'char';");
            string cachedVersion = DatabaseService.GetValue<string>(GachaInfoVersionKey, out _) ?? "";
            if (cachedItemCount > 0 && cachedCharacterCount > 0
                && string.Equals(cachedVersion, version, StringComparison.Ordinal))
            {
                return ResolveMissingCharacterIds(connection) > 0;
            }

            string itemTableUrl = $"{AkeDataBaseUrl}/{tableCfgPath.Trim('/')}/ItemTable.json";
            string characterTableUrl = $"{AkeDataBaseUrl}/{tableCfgPath.Trim('/')}/CharacterTable.json";
            string chineseTextTableUrl = $"{AkeDataBaseUrl}/{tableCfgPath.Trim('/')}/I18nTextTable_CN.json";
            using JsonDocument itemTable = await GetJsonAsync(itemTableUrl, cancellationToken);
            using JsonDocument characterTable = await GetJsonAsync(characterTableUrl, cancellationToken);
            using JsonDocument chineseTextTable = await GetJsonAsync(chineseTextTableUrl, cancellationToken);
            List<EndfieldGachaInfo> weaponInfo = ParseWeaponInfo(itemTable.RootElement);
            List<EndfieldGachaInfo> characterInfo = ParseCharacterInfo(characterTable.RootElement, chineseTextTable.RootElement);
            if (weaponInfo.Count == 0 || characterInfo.Count == 0)
            {
                throw new InvalidOperationException("终末地角色或武器图标元数据为空。");
            }

            using var transaction = connection.BeginTransaction();
            connection.Execute("DELETE FROM EndfieldGachaInfo;", transaction: transaction);
            connection.Execute(
                """
                INSERT INTO EndfieldGachaInfo (RecordType, ItemId, IconId, Icon, ItemName)
                VALUES (@RecordType, @ItemId, @IconId, @Icon, @ItemName);
                """, weaponInfo.Concat(characterInfo), transaction);
            ResolveMissingCharacterIds(connection, transaction);
            transaction.Commit();
            DatabaseService.SetValue(GachaInfoVersionKey, version);
            return true;
        }
        finally
        {
            _gachaInfoLock.Release();
        }
    }

    internal static string GetFallbackIconUrl(string recordType, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return "";
        }
        string escapedItemId = Uri.EscapeDataString(itemId);
        return recordType switch
        {
            "char" => $"{CharacterIconBaseUrl}{escapedItemId}.png",
            "weapon" => $"{WeaponIconBaseUrl}{escapedItemId}.png",
            _ => "",
        };
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    private static (string Version, string TableCfgPath) GetLatestTableCfg(JsonElement manifest)
    {
        string version = GetString(manifest, "latest");
        if (string.IsNullOrWhiteSpace(version) ||
            !manifest.TryGetProperty("versions", out JsonElement versions) ||
            versions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("AKEDatabase 数据清单格式无效。");
        }
        foreach (JsonElement item in versions.EnumerateArray())
        {
            if (string.Equals(GetString(item, "id"), version, StringComparison.Ordinal))
            {
                string tableCfgPath = GetString(item, "tableCfgPath");
                if (!string.IsNullOrWhiteSpace(tableCfgPath))
                {
                    return (version, tableCfgPath);
                }
                break;
            }
        }
        throw new InvalidOperationException("AKEDatabase 数据清单缺少最新版本路径。");
    }

    private static List<EndfieldGachaInfo> ParseWeaponInfo(JsonElement itemTable)
    {
        if (itemTable.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("终末地物品元数据格式无效。");
        }
        var result = new List<EndfieldGachaInfo>();
        foreach (JsonProperty property in itemTable.EnumerateObject())
        {
            string itemId = property.Name;
            if (!itemId.StartsWith("wpn_", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string iconId = GetString(property.Value, "iconId");
            if (string.IsNullOrWhiteSpace(iconId))
            {
                iconId = itemId;
            }
            result.Add(new EndfieldGachaInfo
            {
                RecordType = "weapon",
                ItemId = itemId,
                IconId = iconId,
                Icon = $"{WeaponIconBaseUrl}{Uri.EscapeDataString(iconId)}.png",
                ItemName = "",
            });
        }
        return result;
    }

    private static List<EndfieldGachaInfo> ParseCharacterInfo(JsonElement characterTable, JsonElement chineseTextTable)
    {
        if (characterTable.ValueKind != JsonValueKind.Object || chineseTextTable.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("终末地角色名称元数据格式无效。");
        }
        var result = new List<EndfieldGachaInfo>();
        foreach (JsonProperty property in characterTable.EnumerateObject())
        {
            if (!property.Name.StartsWith("chr_", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.Object
                || !property.Value.TryGetProperty("name", out JsonElement nameReference))
            {
                continue;
            }
            string name = ResolveCharacterName(nameReference, chineseTextTable);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            result.Add(new EndfieldGachaInfo
            {
                RecordType = "char",
                ItemId = property.Name,
                IconId = property.Name,
                Icon = $"{CharacterIconBaseUrl}{Uri.EscapeDataString(property.Name)}.png",
                ItemName = name,
            });
        }
        return result;
    }

    private static string ResolveCharacterName(JsonElement nameReference, JsonElement chineseTextTable)
    {
        if (nameReference.ValueKind == JsonValueKind.String)
        {
            return nameReference.GetString() ?? "";
        }
        if (nameReference.ValueKind != JsonValueKind.Object)
        {
            return "";
        }
        if (nameReference.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(text.GetString()))
        {
            return text.GetString()!;
        }
        if (!nameReference.TryGetProperty("id", out JsonElement id))
        {
            return "";
        }
        string key = id.GetRawText();
        return chineseTextTable.TryGetProperty(key, out JsonElement localized) && localized.ValueKind == JsonValueKind.String
            ? localized.GetString() ?? ""
            : "";
    }

    private static int ResolveMissingCharacterIds(System.Data.IDbConnection connection, System.Data.IDbTransaction? transaction = null)
    {
        return connection.Execute(
            """
            UPDATE EndfieldGachaItem
            SET ItemId = (
                SELECT info.ItemId FROM EndfieldGachaInfo info
                WHERE info.RecordType = 'char' AND info.ItemName = EndfieldGachaItem.ItemName
            )
            WHERE RecordType = 'char' AND (ItemId IS NULL OR ItemId = '')
              AND (SELECT COUNT(*) FROM EndfieldGachaInfo info
                   WHERE info.RecordType = 'char' AND info.ItemName = EndfieldGachaItem.ItemName) = 1;
            """, transaction: transaction);
    }

    private sealed class EndfieldGachaInfo
    {
        public string RecordType { get; set; } = "";

        public string ItemId { get; set; } = "";

        public string IconId { get; set; } = "";

        public string Icon { get; set; } = "";

        public string ItemName { get; set; } = "";
    }
}
