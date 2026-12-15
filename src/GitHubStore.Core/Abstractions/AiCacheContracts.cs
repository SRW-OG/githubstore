namespace GitHubStore.Core.Abstractions;

/// <summary>
/// AI 缓存（README 原文、摘要、中文翻译）的键值存储。键是稳定的缓存标识
/// （例如 <c>ai-cache/readme-&lt;hash&gt;</c>），值为完整的 JSON 文本。
/// </summary>
public interface IAiCacheStore
{
    Task<string?> ReadAsync(string key, CancellationToken ct = default);

    Task WriteAsync(string key, string payloadJson, CancellationToken ct = default);
}
