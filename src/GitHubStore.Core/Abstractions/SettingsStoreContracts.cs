namespace GitHubStore.Core.Abstractions;

/// <summary>
/// 应用设置的持久化存储。保存的是已经完成凭据保护（DPAPI）的 JSON 负载，
/// 因此存储实现不接触明文密钥，也不改变现有加密与校验语义。
/// </summary>
public interface ISettingsStore
{
    /// <summary>读取已保存的设置 JSON；从未保存过时返回 null。</summary>
    Task<string?> ReadAsync(CancellationToken ct = default);

    /// <summary>整体替换保存设置 JSON（单行）。</summary>
    Task WriteAsync(string payloadJson, CancellationToken ct = default);
}
