using System.Runtime.CompilerServices;
using BlazorMemory.ChatClient;
using BlazorMemory.Core.Abstractions;
using BlazorMemory.Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace BlazorMemory.ChatClient.Tests;

// This project deliberately does not reference Microsoft.Agents.AI: every test here is a
// plain IChatClient call with no agent run, the case that threw in v1.1.1.
public class BlazorMemoryChatClientTests
{
    private const string Reply = "Noted, you like pizza.";

    private sealed class CurrentUser { public string Id { get; set; } = "u1"; }

    private sealed class FakeChatClient : IChatClient
    {
        public List<ChatMessage> Received { get; } = new();
        public TaskCompletionSource SecondChunkGate { get; } = new();
        public bool WaitBeforeSecondChunk { get; set; }

        public string ReceivedText => string.Join("\n", Received.Select(m => $"{m.Role}: {m.Text}"));

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Received.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Received.AddRange(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Noted, ");
            if (WaitBeforeSecondChunk)
                await SecondChunkGate.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "you like pizza.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static MemoryEntry Memory(string userId, string content) => new()
    {
        Id = Guid.NewGuid().ToString("N"), UserId = userId, Content = content,
        Embedding = [0.1f], LearnedAt = DateTimeOffset.UtcNow
    };

    private static IMemoryService MemoryFor(params (string UserId, string Content)[] memories)
    {
        var memory = Substitute.For<IMemoryService>();
        memory.QueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<QueryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => memories.Where(m => m.UserId == call.ArgAt<string>(1))
                                     .Select(m => Memory(m.UserId, m.Content)).ToList());
        return memory;
    }

    private static (IChatClient Pipeline, FakeChatClient Inner) Build(
        IMemoryService memory,
        string userId = "u1",
        Action<IServiceCollection>? services = null,
        Action<BlazorMemoryChatClientOptions>? configure = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton(memory)
            .AddSingleton(new CurrentUser { Id = userId });
        services?.Invoke(collection);

        var inner    = new FakeChatClient();
        var pipeline = new ChatClientBuilder(inner)
            .UseBlazorMemory(o =>
            {
                o.UserIdResolver = sp => sp.GetRequiredService<CurrentUser>().Id;
                configure?.Invoke(o);
            })
            .Build(collection.BuildServiceProvider());
        return (pipeline, inner);
    }

    private static Task AssertExtracted(IMemoryService memory, string userId = "u1") =>
        memory.Received(1).ExtractAsync(
            Arg.Is<string>(s => s.Contains("User: I like pizza") && s.Contains("Assistant: " + Reply)),
            userId, null, Arg.Any<CancellationToken>());

    // The v1.1.1 failure case: a direct IChatClient call, no AIAgent, no agent run context.
    [Fact]
    public async Task Plain_IChatClient_Call_Without_Agent_Run_Recalls_And_Extracts()
    {
        var memory = MemoryFor(("u1", "User is vegetarian"));
        var (pipeline, inner) = Build(memory);

        var response = await pipeline.GetResponseAsync("I like pizza");

        response.Text.Should().Be(Reply);
        inner.ReceivedText.Should().Contain("User is vegetarian");
        await AssertExtracted(memory);
    }

    [Fact]
    public async Task Recalled_Memories_Reach_Inner_Client_As_System_Message()
    {
        var (pipeline, inner) = Build(MemoryFor(("u1", "User is vegetarian")));

        await pipeline.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, "You are helpful."),
            new ChatMessage(ChatRole.User, "I like pizza")
        ]);

        inner.Received.Should().HaveCount(3);
        inner.Received[0].Text.Should().Be("You are helpful.");
        inner.Received[1].Role.Should().Be(ChatRole.System);
        inner.Received[1].Text.Should().Contain("User is vegetarian");
        inner.Received[2].Text.Should().Be("I like pizza");
    }

    [Fact]
    public async Task Callers_Message_List_Is_Not_Modified()
    {
        var (pipeline, _) = Build(MemoryFor(("u1", "User is vegetarian")));
        var user     = new ChatMessage(ChatRole.User, "I like pizza");
        var messages = new List<ChatMessage> { user };

        await pipeline.GetResponseAsync(messages);
        await foreach (var _ in pipeline.GetStreamingResponseAsync(messages)) { }

        messages.Should().ContainSingle().Which.Should().BeSameAs(user);
        user.Text.Should().Be("I like pizza");
    }

    [Fact]
    public async Task No_User_Text_Or_No_Memories_Passes_Call_Through_Unchanged()
    {
        var memory = MemoryFor();
        var (pipeline, inner) = Build(memory);

        await pipeline.GetResponseAsync([new ChatMessage(ChatRole.System, "sys")]);
        await pipeline.GetResponseAsync("I like pizza");

        inner.Received.Select(m => m.Text).Should().Equal("sys", "I like pizza");
        await memory.Received(1).QueryAsync("I like pizza", "u1", Arg.Any<QueryOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Streaming_Yields_Every_Update_And_Extracts_After_Completion()
    {
        var memory = MemoryFor(("u1", "User is vegetarian"));
        var (pipeline, inner) = Build(memory);

        var updates = new List<string>();
        await foreach (var u in pipeline.GetStreamingResponseAsync("I like pizza"))
        {
            updates.Add(u.Text);
            await memory.DidNotReceiveWithAnyArgs().ExtractAsync(default!, default!, default, default);
        }

        updates.Should().Equal("Noted, ", "you like pizza.");
        inner.ReceivedText.Should().Contain("User is vegetarian");
        await AssertExtracted(memory);
    }

    [Fact]
    public async Task Streaming_Cancelled_Mid_Stream_Extracts_Nothing()
    {
        var memory = MemoryFor(("u1", "User is vegetarian"));
        var (pipeline, inner) = Build(memory);
        inner.WaitBeforeSecondChunk = true;
        using var cts = new CancellationTokenSource();

        var act = async () =>
        {
            await foreach (var _ in pipeline.GetStreamingResponseAsync("I like pizza", cancellationToken: cts.Token))
                cts.Cancel();
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        await memory.DidNotReceiveWithAnyArgs().ExtractAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Streaming_Stopped_Early_By_Consumer_Extracts_Nothing()
    {
        var memory = MemoryFor();
        var (pipeline, _) = Build(memory);

        await foreach (var _ in pipeline.GetStreamingResponseAsync("I like pizza"))
            break;

        await memory.DidNotReceiveWithAnyArgs().ExtractAsync(default!, default!, default, default);
    }

    [Fact]
    public void Missing_UserIdResolver_Throws()
    {
        var builder = () => new ChatClientBuilder(new FakeChatClient()).UseBlazorMemory(_ => { });
        builder.Should().Throw<ArgumentException>()
            .WithMessage("*UserIdResolver is required*server-side*")
            .Which.ParamName.Should().Be("options");

        var ctor = () => new BlazorMemoryChatClient(
            new FakeChatClient(), new ServiceCollection().BuildServiceProvider(), new BlazorMemoryChatClientOptions());
        ctor.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("options");
    }

    [Fact]
    public async Task Throwing_Memory_Service_Does_Not_Break_The_Call()
    {
        var memory = Substitute.For<IMemoryService>();
        memory.QueryAsync(default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down"));
        memory.ExtractAsync(default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down"));
        var (pipeline, inner) = Build(memory);

        var response = await pipeline.GetResponseAsync("I like pizza");
        var streamed = new List<string>();
        await foreach (var u in pipeline.GetStreamingResponseAsync("I like pizza"))
            streamed.Add(u.Text);

        response.Text.Should().Be(Reply);
        string.Concat(streamed).Should().Be(Reply);
        inner.Received.Should().OnlyContain(m => m.Role == ChatRole.User);
    }

    [Fact]
    public async Task Throwing_UserIdResolver_Does_Not_Break_The_Call_And_Skips_Memory()
    {
        var memory = MemoryFor(("u1", "User is vegetarian"));
        var (pipeline, _) = Build(memory, configure: o => o.UserIdResolver = _ => throw new InvalidOperationException("no user"));

        (await pipeline.GetResponseAsync("I like pizza")).Text.Should().Be(Reply);

        memory.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Two_Users_Never_See_Each_Others_Memories()
    {
        var memory = MemoryFor(("alice", "Alice is vegetarian"), ("bob", "Bob is allergic to nuts"));
        var (alice, aliceInner) = Build(memory, "alice");
        var (bob,   bobInner)   = Build(memory, "bob");

        await alice.GetResponseAsync("I like pizza");
        await bob.GetResponseAsync("I like pizza");

        aliceInner.ReceivedText.Should().Contain("Alice is vegetarian").And.NotContain("Bob");
        bobInner.ReceivedText.Should().Contain("Bob is allergic to nuts").And.NotContain("Alice");
        await AssertExtracted(memory, "alice");
        await AssertExtracted(memory, "bob");
    }

    [Fact]
    public async Task Namespace_Is_Applied_To_Query_And_Extraction()
    {
        var memory = MemoryFor();
        var (pipeline, _) = Build(memory, configure: o => o.Namespace = "coach");

        await pipeline.GetResponseAsync("I like pizza");

        await memory.Received(1).QueryAsync("I like pizza", "u1",
            Arg.Is<QueryOptions?>(q => q!.Namespace == "coach"), Arg.Any<CancellationToken>());
        await memory.Received(1).ExtractAsync(Arg.Any<string>(), "u1", "coach", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExtractAfterResponse_False_Skips_Extraction()
    {
        var memory = MemoryFor();
        var (pipeline, _) = Build(memory, configure: o => o.ExtractAfterResponse = false);

        await pipeline.GetResponseAsync("I like pizza");

        await memory.DidNotReceiveWithAnyArgs().ExtractAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Background_Mode_Enqueues_Instead_Of_Extracting_Inline()
    {
        var memory = MemoryFor();
        var queue  = Substitute.For<IMemoryExtractionQueue>();
        queue.TryEnqueue(Arg.Any<MemoryExtractionWorkItem>()).Returns(true);
        var (pipeline, _) = Build(memory, services: s => s
            .AddSingleton(new ExtractionOptions { Mode = ExtractionMode.Background })
            .AddSingleton(queue));

        await pipeline.GetResponseAsync("I like pizza");

        queue.Received(1).TryEnqueue(Arg.Is<MemoryExtractionWorkItem>(w =>
            w.UserId == "u1" && w.Conversation.Contains("I like pizza") && w.Conversation.Contains(Reply)));
        await memory.DidNotReceiveWithAnyArgs().ExtractAsync(default!, default!, default, default);
    }
}
