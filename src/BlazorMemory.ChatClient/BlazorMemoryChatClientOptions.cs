using BlazorMemory.Core.Models;

namespace BlazorMemory.ChatClient;

/// <summary>
/// Configuration for <see cref="BlazorMemoryChatClient"/>.
/// </summary>
public sealed class BlazorMemoryChatClientOptions
{
    /// <summary>
    /// REQUIRED. Resolves the current user id on each chat call from the
    /// <see cref="IServiceProvider"/> the pipeline was built with (typically an
    /// <see cref="System.Security.Claims.ClaimsPrincipal"/> pulled from
    /// <c>IHttpContextAccessor</c>).
    /// <para>
    /// SECURITY: The user id must come from authenticated server-side context.
    /// Never derive it from client-supplied input (query string, headers,
    /// request body) or from an ambient value the caller can spoof, because
    /// memories are scoped by user id, and a resolver that trusts client input leaks
    /// memories across users.
    /// </para>
    /// </summary>
    public Func<IServiceProvider, string>? UserIdResolver { get; set; }

    /// <summary>
    /// Optional namespace applied to both recall queries and extraction so a
    /// chat client can partition its memories from unrelated data for the same user.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// Query options passed to <see cref="Core.Abstractions.IMemoryService.QueryAsync"/>
    /// when building the memory context injected before each call.
    /// </summary>
    public QueryOptions QueryOptions { get; set; } = new();

    /// <summary>
    /// When true (default), memories are extracted from the latest user message
    /// and the response after each successful call.
    /// </summary>
    public bool ExtractAfterResponse { get; set; } = true;

    internal void Validate()
    {
        if (UserIdResolver is null)
            throw new ArgumentException(
                $"{nameof(BlazorMemoryChatClientOptions)}.{nameof(UserIdResolver)} " +
                "is required. Provide a resolver that returns the authenticated user id from server-side context " +
                "(e.g. IHttpContextAccessor.HttpContext.User); never read the id from client-supplied input.",
                "options");
    }
}
