using BlazorMemory.Core.Abstractions;
using BlazorMemory.Core.Engine;
using BlazorMemory.Core.Models;
using BlazorMemory.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BlazorMemory.Core.Tests;

public class RecallExplanationTests
{
    private static MemoryEntry Entry(string id, float similarity, float importance) => new()
    {
        Id              = id,
        UserId          = "u1",
        Content         = id,
        Embedding       = [1f, 0f, 0f],
        LearnedAt       = DateTimeOffset.UtcNow.AddDays(-1),
        ImportanceScore = importance,
        RelevanceScore  = similarity
    };

    // Raw store order is by similarity; importance re-ranks b above a.
    private static MemoryService BuildSut()
    {
        var store      = Substitute.For<IMemoryStore>();
        var embeddings = Substitute.For<IEmbeddingsProvider>();
        embeddings.EmbedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new float[] { 1f, 0f, 0f });
        store.SearchSimilarAsync(Arg.Any<float[]>(), "u1", Arg.Any<int>(), Arg.Any<float>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new[] { Entry("a", 0.9f, 1.0f), Entry("b", 0.8f, 1.5f), Entry("c", 0.75f, 0.3f) });

        var engine = new ExtractionEngine(store, embeddings, Substitute.For<IMemoryExtractor>(),
            NullLogger<ExtractionEngine>.Instance);
        return new MemoryService(store, embeddings, engine, NullLogger<MemoryService>.Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncludeExplanation_False_Matches_Default_Output(bool applyImportance)
    {
        var sut = BuildSut();
        var baseline = await sut.QueryAsync("q", "u1", new QueryOptions { ApplyImportanceScore = applyImportance });
        var off      = await sut.QueryAsync("q", "u1",
            new QueryOptions { ApplyImportanceScore = applyImportance, IncludeExplanation = false });

        off.Select(m => (m.Id, m.RelevanceScore)).Should()
            .Equal(baseline.Select(m => (m.Id, m.RelevanceScore)));
        off.Should().OnlyContain(m => m.Explanation == null);
    }

    [Fact]
    public async Task IncludeExplanation_True_Fills_Similarity_FinalScore_And_Rank()
    {
        var results = await BuildSut().QueryAsync("q", "u1", new QueryOptions { IncludeExplanation = true });

        results.Select(m => m.Id).Should().Equal("b", "a", "c");
        var raw = new Dictionary<string, float> { ["a"] = 0.9f, ["b"] = 0.8f, ["c"] = 0.75f };

        for (var i = 0; i < results.Count; i++)
        {
            var m = results[i];
            var e = m.Explanation!;
            e.Similarity.Should().Be(raw[m.Id]);
            e.Importance.Should().Be(m.ImportanceScore);
            e.FinalScore.Should().Be(e.Similarity * e.Importance);
            e.FinalScore.Should().Be(m.RelevanceScore!.Value);
            e.Rank.Should().Be(i + 1);
            e.Staleness.Should().BeNull();
            e.Reasons.Should().NotBeEmpty();
        }

        results[0].Explanation!.Reasons.Should().Contain("Marked important (x1.5)");
        results[2].Explanation!.Reasons.Should().Contain("Marked unimportant (x0.3)");
    }

    [Fact]
    public async Task IncludeExplanation_Does_Not_Change_Ranking_Or_Scores()
    {
        var sut = BuildSut();
        var off = await sut.QueryAsync("q", "u1", new QueryOptions());
        var on  = await sut.QueryAsync("q", "u1", new QueryOptions { IncludeExplanation = true });

        on.Select(m => (m.Id, m.RelevanceScore)).Should().Equal(off.Select(m => (m.Id, m.RelevanceScore)));
    }

    [Fact]
    public async Task ApplyImportanceScore_False_FinalScore_Equals_Similarity()
    {
        var results = await BuildSut().QueryAsync("q", "u1",
            new QueryOptions { IncludeExplanation = true, ApplyImportanceScore = false });

        results.Select(m => m.Id).Should().Equal("a", "b", "c");
        results.Should().OnlyContain(m => m.Explanation!.FinalScore == m.Explanation.Similarity);
        results.Select(m => m.Explanation!.Rank).Should().Equal(1, 2, 3);
        results[0].Explanation!.Reasons.Should().Contain("Importance not applied to ranking");
    }

    [Fact]
    public async Task Staleness_Is_Reported_Only_When_Requested()
    {
        var results = await BuildSut().QueryAsync("q", "u1",
            new QueryOptions { IncludeExplanation = true, IncludeStalenessScore = true });

        results.Should().OnlyContain(m => m.Explanation!.Staleness == m.StalenessScore && m.StalenessScore != null);
    }
}
