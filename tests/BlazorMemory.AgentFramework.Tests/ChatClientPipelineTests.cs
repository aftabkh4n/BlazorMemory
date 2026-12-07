using System.Runtime.CompilerServices;
using BlazorMemory.AgentFramework;
using BlazorMemory.Core.Abstractions;
using BlazorMemory.Core.Models;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BlazorMemory.AgentFramework.Tests;

/// <summary>
/// Runs <see cref="BlazorMemoryContextProvider"/> through Agent Framework's real
/// <c>ChatClientBuilder.UseAIContextProviders</c> pipeline, end to end, with a fake inner client.
/// </summary>
public class ChatClientPipelineTests
{
    private sealed class RecordingChatClient : IChatClient
    {
        public List<ChatMessage> Messages { get; } = new();
        public ChatOptions? Options { get; private set; }

        public string Seen =>
            string.Join("\n", Messages.Select(m => m.Text)) + "\n" + Options?.Instructions;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Record(messages, options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Noted, you like pizza.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Record(messages, options);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Noted, ");
            yield return new ChatResponseUpdate(ChatRole.Assistant, "you like pizza.");
        }

        private void Record(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            Messages.AddRange(messages);
            Options = options;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static (IMemoryService Memory, RecordingChatClient Inner, IChatClient Pipeline) Build()
    {
        var memory = Substitute.For<IMemoryService>();
        memory.QueryAsync(Arg.Any<string>(), "u1", Arg.Any<QueryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new MemoryEntry
                {
                    Id = "m1", UserId = "u1", Content = "User is vegetarian",
                    Embedding = [0.1f], LearnedAt = DateTimeOffset.UtcNow
                }
            });
        memory.ExtractAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var provider = new BlazorMemoryContextProvider(
            memory,
            new BlazorMemoryContextProviderOptions { UserIdResolver = _ => "u1" },
            new ServiceCollection().BuildServiceProvider());

        var inner    = new RecordingChatClient();
        var pipeline = new ChatClientBuilder(inner).UseAIContextProviders(provider).Build();
        return (memory, inner, pipeline);
    }

    private static Task AssertExtracted(IMemoryService memory) =>
        memory.Received(1).ExtractAsync(
            Arg.Is<string>(s => s.Contains("I like pizza") && s.Contains("you like pizza")),
            "u1", null, Arg.Any<CancellationToken>());

    [Fact]
    public async Task NonStreaming_Recalls_Before_And_Extracts_After()
    {
        var (memory, inner, pipeline) = Build();
        var agent = new ChatClientAgent(pipeline);

        await agent.RunAsync("I like pizza");

        inner.Seen.Should().Contain("User is vegetarian");
        await AssertExtracted(memory);
    }

    [Fact]
    public async Task Streaming_Recalls_Before_And_Extracts_After()
    {
        var (memory, inner, pipeline) = Build();
        var agent = new ChatClientAgent(pipeline);

        await foreach (var _ in agent.RunStreamingAsync("I like pizza")) { }

        inner.Seen.Should().Contain("User is vegetarian");
        await AssertExtracted(memory);
    }

    // Documents an Agent Framework limitation, not a BlazorMemory bug: the pipeline reads
    // AIAgent.CurrentRunContext and throws before any provider runs when no agent run is active.
    [Fact]
    public async Task Direct_Call_Outside_An_Agent_Run_Throws()
    {
        var (memory, inner, pipeline) = Build();

        var act = () => pipeline.GetResponseAsync("I like pizza");

        await act.Should().ThrowAsync<InvalidOperationException>();
        inner.Messages.Should().BeEmpty();
        await memory.DidNotReceiveWithAnyArgs().QueryAsync(default!, default!, default, default);
    }
}
