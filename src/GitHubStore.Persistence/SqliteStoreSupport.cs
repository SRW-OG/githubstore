using System.Globalization;
using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>SQLite 读写共用的类型转换与小工具，集中处理时间、枚举、空值与错误映射。</summary>
internal static class SqliteStoreSupport
{
    // ---- 时间（统一按 ISO 8601 往返格式存文本） ----
    public static string FormatTimestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset ReadTimestamp(SqliteDataReader reader, string column) =>
        DateTimeOffset.Parse(RequiredString(reader, column), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    // ---- 列读取 ----
    public static string RequiredString(SqliteDataReader reader, string column) =>
        reader.GetString(reader.GetOrdinal(column));

    public static string? NullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    public static long RequiredInt64(SqliteDataReader reader, string column) =>
        reader.GetInt64(reader.GetOrdinal(column));

    public static int RequiredInt32(SqliteDataReader reader, string column) =>
        reader.GetInt32(reader.GetOrdinal(column));

    public static long? NullableInt64(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    public static bool RequiredBool(SqliteDataReader reader, string column) =>
        reader.GetInt64(reader.GetOrdinal(column)) != 0;

    /// <summary>按 int 存储的枚举；值不在枚举定义内视为数据损坏。</summary>
    public static TEnum ReadEnum<TEnum>(SqliteDataReader reader, string column) where TEnum : struct, Enum
    {
        var value = reader.GetInt32(reader.GetOrdinal(column));
        if (!Enum.IsDefined(typeof(TEnum), value)) throw new AppStoreException(AppStoreErrorCodes.Corrupt);
        return (TEnum)Enum.ToObject(typeof(TEnum), value);
    }

    public static int EnumToInt<TEnum>(TEnum value) where TEnum : struct, Enum => Convert.ToInt32(value, CultureInfo.InvariantCulture);

    // ---- 参数与命令 ----
    public static void AddParameter(SqliteCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    public static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static long LastInsertRowId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static void TryRollback(SqliteTransaction transaction)
    {
        try { transaction.Rollback(); }
        catch (Exception ex) when (ex is InvalidOperationException or SqliteException) { /* 事务已结束或连接已断，忽略 */ }
    }

    // ---- 错误映射 ----
    public static AppStoreException MapWrite(SqliteException ex)
    {
        var message = ex.Message ?? string.Empty;
        if (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            if (message.Contains("install_receipts.app_identity_id", StringComparison.OrdinalIgnoreCase)
                || message.Contains("app_identities.source_id", StringComparison.OrdinalIgnoreCase))
                return new AppStoreException(AppStoreErrorCodes.DuplicateApp, ex);
            if (message.Contains("install_receipts.target_dir", StringComparison.OrdinalIgnoreCase))
                return new AppStoreException(AppStoreErrorCodes.DuplicateTarget, ex);
            if (message.Contains("install_receipts.install_id", StringComparison.OrdinalIgnoreCase))
                return new AppStoreException(AppStoreErrorCodes.DuplicateInstallId, ex);
            if (message.Contains("manual_apps.path", StringComparison.OrdinalIgnoreCase))
                return new AppStoreException(AppStoreErrorCodes.DuplicatePath, ex);
            if (message.Contains("manual_apps.id", StringComparison.OrdinalIgnoreCase))
                return new AppStoreException(AppStoreErrorCodes.DuplicatePath, ex);
            return new AppStoreException(AppStoreErrorCodes.InvalidRecord, ex);
        }
        if (ex.SqliteErrorCode is 5 or 6) return new AppStoreException(AppStoreErrorCodes.Busy, ex);
        if (ex.SqliteErrorCode is 11 or 26) return new AppStoreException(AppStoreErrorCodes.Corrupt, ex);
        if (ex.SqliteErrorCode is 3 or 8) return new AppStoreException(AppStoreErrorCodes.AccessDenied, ex);
        return new AppStoreException(AppStoreErrorCodes.WriteFailed, ex);
    }

    public static AppStoreException MapRead(SqliteException ex)
    {
        if (ex.SqliteErrorCode is 11 or 26) return new AppStoreException(AppStoreErrorCodes.Corrupt, ex);
        if (ex.SqliteErrorCode is 3 or 8) return new AppStoreException(AppStoreErrorCodes.AccessDenied, ex);
        if (ex.SqliteErrorCode is 5 or 6) return new AppStoreException(AppStoreErrorCodes.Busy, ex);
        return new AppStoreException(AppStoreErrorCodes.ReadFailed, ex);
    }
}
