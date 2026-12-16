using System.Runtime.CompilerServices;
using System.Text;
using BlazorMemory.Core.Abstractions;
using BlazorMemory.Core.Models;
using BlazorMemory.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlazorMemory.ChatClient;

/// <summary>
/// <see cref="DelegatingChatClient"/> that gives any <see cref="IChatClient"/> long-term memory.
/// Before each call it recalls memories for the current user and adds them as a system
/// message; after a successful call it extracts new memories from the latest user message
/// and the response. Works on plain <see cref="IChatClient"/> calls, with no agent run.
/// Memory failures are logged and never fail the chat call.
/// </summary>
public sealed class BlazorMemoryChatClient : DelegatingChatClient
{
    private const string Header = "What you remember about this user:";

    private readonly IServiceProvider                _services;
    private readonly BlazorMemoryChatClientOptions   _options;
    private readonly ILogger                         _logger;

    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="services">
    /// Provider that resolves <see cref="IMemoryService"/> and is passed to
    /// <see cref="BlazorMemoryChatClientOptions.UserIdResolver"/> on each call.
    /// </param>
    /// <param name="options">Options. <see cref="BlazorMemoryChatClientOptions.UserIdResolver"/> is required.</param>
    public BlazorMemoryChatClient(
        IChatClient innerClient,
        IServiceProvider services,
        BlazorMemoryChatClientOptions options)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _services = services;
        _options  = options;
        _logger   = services.GetService<ILogger<BlazorMemoryChatClient>>()
                    ?? NullLogger<BlazorMemoryChatClient>.Instance;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var turn     = await BeginTurnAsync(messages, cancellationToken).ConfigureAwait(false);
        var response = await base.GetResponseAsync(turn.Messages, options, cancellationToken).ConfigureAwait(false);
        await EndTurnAsync(turn, response.Text, cancellationToken).ConfigureAwait(false);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn  = await BeginTurnAsync(messages, cancellationToken).ConfigureAwait(false);
        var reply = new StringBuilder();

        await foreach (var update in base.GetStreamingResponseAsync(turn.Messages, options, cancellationToken)
                                         .ConfigureAwait(false))
        {
            reply.Append(update.Text);
            yield return update;
        }

        // Reached only when the stream completed normally: a throw, a cancellation
        // or a consumer that stops early never gets here, so nothing is extracted.
        await EndTurnAsync(turn, reply.ToString(), cancellationToken).ConfigureAwait(false);
    }

    private sealed record Turn(IEnumerable<ChatMessage> Messages, string? UserText, string? UserId);

    private async Task<Turn> BeginTurnAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        var userText = LatestUserText(messages);
        string? userId = null;
        try
        {
            userId = _options.UserIdResolver!(_services);
            if (string.IsNullOrWhiteSpace(userId))
            {
                _logger.LogWarning("BlazorMemoryChatClient: UserIdResolver returned no user id; call continues without memory.");
                return new Turn(messages, userText, null);
            }

            if (string.IsNullOrWhiteSpace(userText))
                return new Turn(messages, userText, userId);

            var opts = _options.Namespace is null
                ? _options.QueryOptions
                : _options.QueryOptions with { Namespace = _options.Namespace };

            var memories = await _services.GetRequiredService<IMemoryService>()
                .QueryAsync(userText, userId, opts, ct).ConfigureAwait(false);
            var block = MemoryContextBuilder.Build(memories, Header);

            return string.IsNullOrEmpty(block)
                ? new Turn(messages, userText, userId)
                : new Turn(WithMemoryMessage(messages, block), userText, userId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "BlazorMemoryChatClient recall failed; call continues without memory context.");
            return new Turn(messages, userText, userId);
        }
    }

    private async Task EndTurnAsync(Turn turn, string? replyText, CancellationToken ct)
    {
        if (!_options.ExtractAfterResponse || turn.UserId is null || ct.IsCancellationRequested)
            return;
        if (string.IsNullOrWhiteSpace(turn.UserText) && string.IsNullOrWhiteSpace(replyText))
            return;

        try
        {
            await ExtractionDispatcher.DispatchAsync(
                _services.GetService<ExtractionOptions>() ?? new ExtractionOptions(),
                _services.GetService<IMemoryExtractionQueue>(),
                _services.GetRequiredService<IMemoryService>(),
                _logger,
                $"User: {turn.UserText}\nAssistant: {replyText}",
                turn.UserId,
                _options.Namespace,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "BlazorMemoryChatClient extraction dispatch failed after response.");
        }
    }

    // Copies the caller's list and places the memory block after any leading system messages.
    private static List<ChatMessage> WithMemoryMessage(IEnumerable<ChatMessage> messages, string block)
    {
        var copy  = new List<ChatMessage>(messages);
        var index = 0;
        while (index < copy.Count && copy[index].Role == ChatRole.System)
            index++;
        copy.Insert(index, new ChatMessage(ChatRole.System, block));
        return copy;
    }

    private static string? LatestUserText(IEnumerable<ChatMessage> messages)
    {
        ChatMessage? latest = null;
        foreach (var m in messages)
            if (m.Role == ChatRole.User)
                latest = m;
        return latest?.Text;
    }
}
