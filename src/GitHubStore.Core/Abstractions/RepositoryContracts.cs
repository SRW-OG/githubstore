namespace GitHubStore.Core.Abstractions;

/// <summary>Repository management for locally subscribed, public GitHub projects.</summary>
public interface IRepositoryCatalogService
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<AppDetail> PreviewAsync(string repository, CancellationToken ct = default);
    Task<AppDetail> AddAsync(string repository, CategoryId? category = null, CancellationToken ct = default);
    Task RemoveAsync(AppId id, CancellationToken ct = default);
}

/// <summary>Stable reason code; the presentation layer supplies localized messages.</summary>
public sealed class RepositoryCatalogException : Exception
{
    public RepositoryCatalogException(string code, Exception? innerException = null,
        DateTimeOffset? resetAt = null, int? retryAfterSeconds = null)
        : base(code, innerException)
    {
        Code = code;
        ResetAt = resetAt;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public string Code { get; }

    /// <summary>
    /// GitHub 主额度（core）的恢复时间（UTC）。仅在 <see cref="Code"/> 为 <c>rate_limited</c> 且
    /// 响应带 <c>X-RateLimit-Reset</c> 时有值，供界面显示“额度剩余 0，HH:mm 重置”。
    /// </summary>
    public DateTimeOffset? ResetAt { get; }

    /// <summary>
    /// 次级限流（滥用防护）要求的最小等待秒数，来自 <c>Retry-After</c>。仅在
    /// <see cref="Code"/> 为 <c>rate_limited_retry</c> 时有值，供界面显示“请求过快，请 N 秒后重试”。
    /// </summary>
    public int? RetryAfterSeconds { get; }
}
