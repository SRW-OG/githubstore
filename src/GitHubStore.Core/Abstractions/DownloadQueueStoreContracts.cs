namespace GitHubStore.Core.Abstractions;

/// <summary>
/// 下载队列的持久化存储。队列本身是一份严格的 JSON 文档（版本 + 任务列表），
/// 因此存储实现只需原子读写该文档文本；写入失败时调用方保留内存队列。
/// </summary>
public interface IDownloadQueueStore
{
    /// <summary>读取队列文档；从未保存过时返回 null。</summary>
    Task<string?> ReadAsync(CancellationToken ct = default);

    Task WriteAsync(string payloadJson, CancellationToken ct = default);
}
