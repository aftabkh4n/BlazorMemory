using Microsoft.Extensions.AI;

namespace BlazorMemory.ChatClient;

/// <summary>
/// <see cref="ChatClientBuilder"/> extensions for BlazorMemory.
/// </summary>
public static class ChatClientBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="BlazorMemoryChatClient"/> to the pipeline. The
    /// <see cref="IServiceProvider"/> given to <see cref="ChatClientBuilder.Build"/> is used to
    /// resolve <c>IMemoryService</c> and is passed to the user id resolver on every call,
    /// so register the chat client with the same lifetime as your memory services (scoped
    /// by default). Throws <see cref="ArgumentException"/> if no
    /// <see cref="BlazorMemoryChatClientOptions.UserIdResolver"/> is configured.
    /// </summary>
    public static ChatClientBuilder UseBlazorMemory(
        this ChatClientBuilder builder,
        Action<BlazorMemoryChatClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new BlazorMemoryChatClientOptions();
        configure(options);
        options.Validate();

        return builder.Use((inner, services) => new BlazorMemoryChatClient(inner, services, options));
    }
}
