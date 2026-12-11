using Dapper;
using Starward.Features.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Gacha.Endfield;

internal sealed partial class EndfieldGachaService
{
    internal async Task<byte[]> ExportAkegfAsync(EndfieldGachaAccount account,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(account.RoleId) || string.IsNullOrWhiteSpace(account.ServerId))
        {
            throw new InvalidOperationException("本地记录缺少角色 ID 或服务器 ID，请先同步该角色。");
        }

        var rows = new JsonArray();
        using (var connection = DatabaseService.CreateConnection())
        {
            var query = new CommandDefinition("""
                SELECT * FROM EndfieldGachaItem
                WHERE AccountKey = @AccountKey
                ORDER BY RecordType, length(SeqId), SeqId;
                """, new { account.AccountKey }, cancellationToken: cancellationToken);
            foreach (var record in await connection.QueryAsync<EndfieldGachaItem>(query))
            {
                rows.Add(CreateAkegfRecord(record));
            }
        }

        var info = new JsonObject
        {
            ["version"] = "v1.1",
            ["export_app"] = "Starward",
            ["export_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        AddOptionalText(info, "export_app_version", AppConfig.AppVersion);
        var group = new JsonObject
        {
            ["region"] = account.Region == EndfieldGachaRegion.Global ? "global" : "cn",
            ["server_id"] = account.ServerId,
            ["uid"] = account.RoleId,
            ["account_uid"] = account.AccountUid,
            ["lang"] = "zh-cn",
            ["list"] = rows,
        };
        var archive = new JsonObject { ["info"] = info, ["endfield"] = new JsonArray(group) };
        return JsonSerializer.SerializeToUtf8Bytes(archive, AppConfig.JsonSerializerOptions);
    }

    private static JsonObject CreateAkegfRecord(EndfieldGachaItem record)
    {
        bool isDraw = record.RecordType is "char" or "weapon";
        var row = new JsonObject { ["kind"] = isDraw ? "draw" : "unknown" };
        AddOptionalText(row, "pool_id", record.PoolId);
        AddOptionalText(row, "item_name", record.ItemName);
        if (record.Rarity is >= 1 and <= 99)
        {
            row["rarity"] = record.Rarity;
        }
        if (long.TryParse(record.GachaTime, NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp))
        {
            if (timestamp is >= 1_000_000_000 and <= 9_999_999_999)
            {
                timestamp *= 1000;
            }
            if (timestamp is >= 1_000_000_000_000 and <= 9_999_999_999_999)
            {
                row["gacha_ts"] = timestamp;
            }
        }
        if (isDraw && !(row.ContainsKey("pool_id") && row.ContainsKey("item_name") &&
                        row.ContainsKey("rarity") && row.ContainsKey("gacha_ts")))
        {
            throw new InvalidOperationException($"抽取流水 {record.SeqId} 缺少有效的卡池、获得物、星级或时间，无法导出。");
        }
        if (record.RecordType is "char" or "weapon")
        {
            row["record_type"] = record.RecordType;
        }
        if (!record.IsSyntheticSeqId)
        {
            AddOptionalText(row, "seq_id", record.SeqId);
        }
        AddOptionalText(row, "item_id", record.ItemId);
        AddOptionalText(row, "pool_name", record.PoolName);
        AddOptionalText(row, "pool_type", record.PoolType);
        if (record.RecordType == "weapon" && record.ItemType != "武器")
        {
            AddOptionalText(row, "weapon_type", record.ItemType);
        }
        if (record.RecordType == "char" && record.IsFree)
        {
            row["is_free"] = true;
        }
        if (record.IsNew)
        {
            row["is_new"] = true;
        }
        return row;
    }

    private static void AddOptionalText(JsonObject row, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            row[name] = value;
        }
    }

    internal int ImportAkegfRole(EndfieldAkegfRole role)
    {
        EndfieldGachaRegion region = role.Region == "global" ? EndfieldGachaRegion.Global : EndfieldGachaRegion.China;
        string accountUid = role.AccountUid;
        string? existingAccountKey = null;
        using (var lookup = DatabaseService.CreateConnection())
        {
            var existing = lookup.QueryFirstOrDefault<EndfieldGachaAccount>(
                "SELECT AccountKey, Uid AS AccountUid, RoleId, RoleName, ServerId, ServerName, LastSyncTime, Region FROM EndfieldGachaAccount WHERE RoleId = @RoleId AND ServerId = @ServerId AND Region = @Region LIMIT 1;",
                new { RoleId = role.Uid, ServerId = role.Server, Region = region });
            if (existing is not null)
            {
                existingAccountKey = existing.AccountKey;
                accountUid = existing.AccountUid;
            }
        }
        var account = new EndfieldGachaAccount
        {
            AccountUid = accountUid,
            Region = region,
            RoleId = role.Uid,
            ServerId = role.Server,
            ServerName = region == EndfieldGachaRegion.Global ? role.Server : "中国",
            LastSyncTime = DateTimeOffset.Now,
        };
        account.AccountKey = existingAccountKey ?? account.RoleId;

        Dictionary<string, int> existingDraws = GetDrawIdentityCounts(account.AccountKey);
        var syntheticSeqIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var items = new List<EndfieldGachaItem>();
        foreach (EndfieldAkegfRecord record in role.Records.Where(x =>
            x.Kind == "draw" && (x.RecordType is "char" or "weapon")))
        {
            bool synthetic = record.SeqId is null;
            string seqId;
            if (synthetic)
            {
                string identity = GetDrawIdentity(record.RecordType!, record.PoolId, record.ItemName,
                    record.Rarity, record.Timestamp, record.IsFree ?? false);
                if (existingDraws.GetValueOrDefault(identity) is int existingCount && existingCount > 0)
                {
                    existingDraws[identity] = existingCount - 1;
                    continue;
                }
                seqId = CreateSyntheticSeqId(identity, syntheticSeqIds);
            }
            else
            {
                seqId = record.SeqId!;
            }
            items.Add(new EndfieldGachaItem
            {
                AccountKey = account.AccountKey,
                RecordType = record.RecordType!,
                SeqId = seqId,
                IsSyntheticSeqId = synthetic,
                ItemId = record.ItemId ?? "",
                ItemName = record.ItemName ?? "",
                ItemType = record.RecordType == "weapon" ? record.WeaponType ?? "武器" : "干员",
                Rarity = (int)(record.Rarity ?? 0),
                IsNew = record.IsNew,
                IsFree = record.IsFree ?? false,
                PoolId = record.PoolId ?? "",
                PoolName = record.Pool ?? "",
                PoolType = record.PoolType ?? "",
                GachaTime = record.Timestamp?.ToString(CultureInfo.InvariantCulture) ?? "",
            });
        }

        using var connection = DatabaseService.CreateConnection();
        using var transaction = connection.BeginTransaction();
        connection.Execute(
            """
            INSERT INTO EndfieldGachaAccount
            (AccountKey, Uid, RoleId, RoleName, ServerId, ServerName, LastSyncTime, Region)
            VALUES (@AccountKey, @AccountUid, @RoleId, @RoleName, @ServerId, @ServerName, @LastSyncTime, @Region)
            ON CONFLICT(AccountKey) DO UPDATE SET LastSyncTime = MAX(LastSyncTime, excluded.LastSyncTime);
            """, account, transaction);
        int inserted = connection.Execute(
            """
            INSERT OR IGNORE INTO EndfieldGachaItem
            (AccountKey, RecordType, SeqId, ItemId, ItemName, ItemType, Rarity, IsNew, IsFree, PoolId, PoolName, PoolType, GachaTime, IsSyntheticSeqId)
            VALUES (@AccountKey, @RecordType, @SeqId, @ItemId, @ItemName, @ItemType, @Rarity, @IsNew, @IsFree, @PoolId, @PoolName, @PoolType, @GachaTime, @IsSyntheticSeqId);
            """, items, transaction);
        ResolveMissingCharacterIds(connection, transaction);
        transaction.Commit();
        return inserted;
    }

    private Dictionary<string, int> GetDrawIdentityCounts(string accountKey)
    {
        using var connection = DatabaseService.CreateConnection();
        return connection.Query<EndfieldGachaItem>(
                "SELECT RecordType, PoolId, ItemName, Rarity, GachaTime, IsFree FROM EndfieldGachaItem WHERE AccountKey = @accountKey;",
                new { accountKey })
            .GroupBy(item => GetDrawIdentity(item.RecordType, item.PoolId, item.ItemName,
                item.Rarity, ParseTimestamp(item.GachaTime), item.IsFree), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    }

    private static long? ParseTimestamp(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp) ? timestamp : null;

    private static string GetDrawIdentity(string recordType, string? poolId, string? itemName, long? rarity,
        long? timestamp, bool isFree) => string.Join('\0', recordType, poolId, itemName,
            rarity?.ToString(CultureInfo.InvariantCulture), timestamp?.ToString(CultureInfo.InvariantCulture), isFree);

    private static string CreateSyntheticSeqId(string identity, Dictionary<string, int> occurrences)
    {
        int occurrence = occurrences.GetValueOrDefault(identity);
        occurrences[identity] = occurrence + 1;
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{identity}\0{occurrence}"));
        return $"akegf:{Convert.ToHexStringLower(bytes)}";
    }
}
