using System.Text.Json;
using BlazorMemory.Core.Abstractions;
using BlazorMemory.Core.Engine;
using BlazorMemory.Core.Models;
using Microsoft.Extensions.Logging;

namespace BlazorMemory.Core.Services;

public sealed class MemoryService : IMemoryService
{
    private readonly IMemoryStore            _store;
    private readonly IVerbatimStore?         _verbatimStore;
    private readonly IEmbeddingsProvider     _embeddings;
    private readonly ExtractionEngine        _engine;
    private readonly ILogger<MemoryService>  _logger;
    private readonly ExtractionOptions       _extractionOptions;
    private readonly IMemoryExtractionQueue? _extractionQueue;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        WriteIndented               = true,
        PropertyNameCaseInsensitive = true
    };

    public MemoryService(
        IMemoryStore store,
        IEmbeddingsProvider embeddings,
        ExtractionEngine engine,
        ILogger<MemoryService> logger,
        IVerbatimStore? verbatimStore = null,
        ExtractionOptions? extractionOptions = null,
        IMemoryExtractionQueue? extractionQueue = null)
    {
        _store             = store;
        _verbatimStore     = verbatimStore;
        _embeddings        = embeddings;
        _engine            = engine;
        _logger            = logger;
        _extractionOptions = extractionOptions ?? new ExtractionOptions();
        _extractionQueue   = extractionQueue;
    }

    public Task ExtractAsync(
        string conversation,
        string userId,
        string? @namespace = null,
        CancellationToken ct = default)
        => _engine.RunAsync(conversation, userId, @namespace, ct);

    public async Task<IReadOnlyList<MemoryEntry>> QueryAsync(
        string context,
        string userId,
        QueryOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new QueryOptions();
        var embedding = await _embeddings.EmbedAsync(context, ct);

        // Fetch a wider candidate pool so post-store filters (age, importance re-ranking)
        // can surface entries that a hard store limit would have buried.
        IReadOnlyList<MemoryEntry> results = await _store.SearchSimilarAsync(
            embedding, userId,
            options.Limit * options.CandidateMultiplier,
            options.Threshold,
            options.Namespace,
            ct);

        WarnOnModelMismatch(results, userId);

        // Capture the store's raw similarity before importance overwrites RelevanceScore.
        if (options.IncludeExplanation)
        {
            results = results
                .Select(m => m with { Explanation = new RecallExplanation { Similarity = m.RelevanceScore ?? 0f } })
                .ToList();
        }

        if (options.MaxAgeInDays.HasValue)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-options.MaxAgeInDays.Value);
            results = results.Where(m => m.LearnedAt >= cutoff).ToList();
        }

        if (options.IncludeStalenessScore)
        {
            results = results
                .Select(m => m.WithStalenessScore(
                    StalenessCalculator.Calculate(m, options.StalenessHalfLifeDays)))
                .ToList();
        }

        if (options.ApplyImportanceScore)
        {
            results = results
                .Select(m => m.WithRelevanceScore((m.RelevanceScore ?? 0f) * m.ImportanceScore))
                .OrderByDescending(m => m.RelevanceScore)
                .ToList();
        }

        var top = results.Take(options.Limit).ToList();
        if (!options.IncludeExplanation)
            return top;

        return top
            .Select((m, i) => m with { Explanation = Explain(m, i + 1, top.Count, options) })
            .ToList();
    }

    private static RecallExplanation Explain(MemoryEntry m, int rank, int count, QueryOptions options)
    {
        var inv        = System.Globalization.CultureInfo.InvariantCulture;
        var similarity = m.Explanation!.Similarity;
        var reasons    = new List<string>
        {
            string.Format(inv, "Similarity {0:0.00} meets threshold {1:0.00}", similarity, options.Threshold)
        };

        if (!options.ApplyImportanceScore)
            reasons.Add("Importance not applied to ranking");
        else if (m.ImportanceScore > ImportanceLevels.Neutral)
            reasons.Add(string.Format(inv, "Marked important (x{0:0.##})", m.ImportanceScore));
        else if (m.ImportanceScore < ImportanceLevels.Neutral)
            reasons.Add(string.Format(inv, "Marked unimportant (x{0:0.##})", m.ImportanceScore));
        else
            reasons.Add("Neutral importance (x1)");

        if (options.MaxAgeInDays.HasValue)
            reasons.Add(string.Format(inv, "Learned within the last {0} days", options.MaxAgeInDays.Value));

        var staleness = options.IncludeStalenessScore ? m.StalenessScore : null;
        if (staleness.HasValue)
            reasons.Add(string.Format(inv, "Staleness {0:0.00} (shown only, not used for ranking)", staleness.Value));

        reasons.Add(string.Format(inv, "Ranked {0} of {1}", rank, count));

        return new RecallExplanation
        {
            Similarity = similarity,
            Importance = m.ImportanceScore,
            Staleness  = staleness,
            FinalScore = m.RelevanceScore ?? 0f,
            Rank       = rank,
            Reasons    = reasons
        };
    }

    public Task<IReadOnlyList<MemoryEntry>> ListAsync(
        string userId,
        string? @namespace = null,
        CancellationToken ct = default)
        => _store.ListAsync(userId, @namespace, ct);

    public Task<MemoryEntry?> GetAsync(string id, CancellationToken ct = default)
        => _store.GetAsync(id, ct);

    public async Task UpdateAsync(string id, string content, CancellationToken ct = default)
    {
        var existing = await _store.GetAsync(id, ct);
        if (existing is null) return;

        var embedding = await _embeddings.EmbedAsync(content, ct);
        await _store.UpdateAsync(existing with
        {
            Content        = content,
            Embedding      = embedding,
            UpdatedAt      = DateTimeOffset.UtcNow,
            EmbeddingModel = _embeddings.ModelIdentifier
        }, ct);
    }

    public Task DeleteAsync(string id, CancellationToken ct = default)
        => _store.DeleteAsync(id, ct);

    public Task ClearAsync(
        string userId,
        string? @namespace = null,
        CancellationToken ct = default)
        => _store.ClearAsync(userId, @namespace, ct);

    public async Task<string> ExportAsync(
        string userId,
        string? @namespace = null,
        CancellationToken ct = default)
    {
        var memories = await _store.ListAsync(userId, @namespace, ct);

        var export = new MemoryExport
        {
            UserId      = userId,
            Namespace   = @namespace,
            ExportedAt  = DateTimeOffset.UtcNow,
            Version     = "1.0",
            Memories    = memories.Select(m => new MemoryExportEntry
            {
                Id        = m.Id,
                Content   = m.Content,
                Namespace = m.Namespace,
                LearnedAt = m.LearnedAt,
                UpdatedAt = m.UpdatedAt,
                Metadata  = m.Metadata
            }).ToList()
        };

        return JsonSerializer.Serialize(export, JsonOpts);
    }

    public async Task ImportAsync(
        string userId,
        string json,
        string? @namespace = null,
        CancellationToken ct = default)
    {
        var export = JsonSerializer.Deserialize<MemoryExport>(json, JsonOpts);
        if (export?.Memories is null || export.Memories.Count == 0) return;

        // Load existing content to skip duplicates
        var existing = await _store.ListAsync(userId, @namespace, ct);
        var existingContents = existing
            .Select(m => m.Content.Trim().ToLowerInvariant())
            .ToHashSet();

        foreach (var entry in export.Memories)
        {
            if (existingContents.Contains(entry.Content.Trim().ToLowerInvariant()))
                continue;

            // Re-embed the content for the new user context
            var embedding = await _embeddings.EmbedAsync(entry.Content, ct);

            await _store.AddAsync(new MemoryEntry
            {
                Id             = Guid.NewGuid().ToString("N"),
                UserId         = userId,
                Namespace      = @namespace ?? entry.Namespace,
                Content        = entry.Content,
                Embedding      = embedding,
                LearnedAt      = entry.LearnedAt,
                UpdatedAt      = entry.UpdatedAt,
                Metadata       = entry.Metadata ?? [],
                EmbeddingModel = _embeddings.ModelIdentifier
            }, ct);
        }
    }

    public Task StoreVerbatimAsync(
        string userId,
        string content,
        Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        return GetVerbatimStore().StoreAsync(new VerbatimMemory
        {
            Id        = Guid.NewGuid().ToString("N"),
            UserId    = userId,
            Content   = content,
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata  = metadata ?? []
        }, ct);
    }

    public Task<IReadOnlyList<VerbatimMemory>> SearchVerbatimAsync(
        string userId,
        string query,
        int limit = 10,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (limit <= 0) return Task.FromResult<IReadOnlyList<VerbatimMemory>>([]);

        var store = GetVerbatimStore();
        return string.IsNullOrWhiteSpace(query)
            ? store.GetRecentAsync(userId, limit, ct)
            : store.SearchAsync(userId, query, limit, ct);
    }

    public Task DeleteVerbatimAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return GetVerbatimStore().DeleteAsync(id, ct);
    }

    public Task ClearVerbatimAsync(string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return GetVerbatimStore().ClearAsync(userId, ct);
    }

    public async Task<string> ExportVerbatimAsync(
        string userId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var memories = await GetVerbatimStore().GetRecentAsync(userId, int.MaxValue, ct);
        var export = new VerbatimMemoryExport
        {
            UserId     = userId,
            ExportedAt = DateTimeOffset.UtcNow,
            Version    = "1.0",
            Memories   = memories.ToList()
        };

        return JsonSerializer.Serialize(export, JsonOpts);
    }

    public async Task ImportVerbatimAsync(
        string userId,
        string json,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var memories = DeserializeVerbatimImport(json);
        if (memories.Count == 0) return;

        var store = GetVerbatimStore();
        var existing = await store.GetRecentAsync(userId, int.MaxValue, ct);
        var existingContents = existing
            .Select(m => m.Content.Trim().ToLowerInvariant())
            .ToHashSet();

        foreach (var memory in memories)
        {
            if (string.IsNullOrWhiteSpace(memory.Content))
                continue;

            var contentKey = memory.Content.Trim().ToLowerInvariant();
            if (!existingContents.Add(contentKey))
                continue;

            await store.StoreAsync(new VerbatimMemory
            {
                Id        = Guid.NewGuid().ToString("N"),
                UserId    = userId,
                Content   = memory.Content,
                CreatedAt = memory.CreatedAt == default ? DateTimeOffset.UtcNow : memory.CreatedAt,
                Metadata  = memory.Metadata
            }, ct);
        }
    }

    public async Task SummarizeOldMemoriesAsync(
        string userId,
        int maxMemories = 50,
        int keepRecent = 20,
        string? @namespace = null,
        CancellationToken ct = default)
    {
        var all = await _store.ListAsync(userId, @namespace, ct);
        if (all.Count <= maxMemories)
            return;

        var toSummarize = all
            .OrderBy(m => m.LearnedAt)
            .Take(all.Count - keepRecent)
            .ToList();

        if (toSummarize.Count == 0)
            return;

        var summaryText = await _engine.SummarizeAsync(toSummarize, ct);

        // Embed and store the summary BEFORE deleting originals so the user's
        // data is never in a state where originals are gone with no summary.
        var embedding = await _embeddings.EmbedAsync(summaryText, ct);
        await _store.AddAsync(new MemoryEntry
        {
            Id             = Guid.NewGuid().ToString("N"),
            UserId         = userId,
            Content        = $"[Summary] {summaryText}",
            Embedding      = embedding,
            LearnedAt      = DateTimeOffset.UtcNow,
            Namespace      = @namespace,
            EmbeddingModel = _embeddings.ModelIdentifier
        }, ct);

        foreach (var m in toSummarize)
        {
            try
            {
                await _store.DeleteAsync(m.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to delete summarized memory {Id}; it may remain as a duplicate.", m.Id);
            }
        }
    }

    public async Task<string> ChatWithMemoryAsync(
        string userMessage,
        string userId,
        Func<string, string, Task<string>> llmCall,
        QueryOptions? queryOptions = null,
        string? @namespace = null,
        CancellationToken ct = default)
    {
        var opts = queryOptions ?? new QueryOptions();
        if (@namespace is not null)
            opts = opts with { Namespace = @namespace };

        var memories     = await QueryAsync(userMessage, userId, opts, ct);
        var systemPrompt = BuildChatSystemPrompt(memories);
        var reply        = await llmCall(systemPrompt, userMessage);

        await ExtractionDispatcher.DispatchAsync(
            _extractionOptions,
            _extractionQueue,
            this,
            _logger,
            $"User: {userMessage}\nAssistant: {reply}",
            userId,
            @namespace,
            ct);

        return reply;
    }

    public async Task<int> ReindexAsync(
        string userId,
        string? @namespace = null,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var all = await _store.ListAsync(userId, @namespace, ct);
        var currentModel = _embeddings.ModelIdentifier;
        int count = 0;

        foreach (var entry in all)
        {
            if (entry.EmbeddingModel == currentModel)
                continue;

            var embedding = await _embeddings.EmbedAsync(entry.Content, ct);
            await _store.UpdateAsync(entry with
            {
                Embedding      = embedding,
                UpdatedAt      = DateTimeOffset.UtcNow,
                EmbeddingModel = currentModel
            }, ct);

            count++;
            progress?.Report(count);
        }

        return count;
    }

    public Task MarkVerbatimImportantAsync(string memoryId, CancellationToken ct = default)
        => GetVerbatimStore().UpdateImportanceAsync(memoryId, ImportanceLevels.Important, ct);

    public Task MarkVerbatimUnimportantAsync(string memoryId, CancellationToken ct = default)
        => GetVerbatimStore().UpdateImportanceAsync(memoryId, ImportanceLevels.Unimportant, ct);

    public Task ResetVerbatimImportanceAsync(string memoryId, CancellationToken ct = default)
        => GetVerbatimStore().UpdateImportanceAsync(memoryId, ImportanceLevels.Neutral, ct);

    public async Task MarkImportantAsync(string memoryId, CancellationToken ct = default)
        => await SetImportanceInternalAsync(memoryId, ImportanceLevels.Important, ct);

    public async Task MarkUnimportantAsync(string memoryId, CancellationToken ct = default)
        => await SetImportanceInternalAsync(memoryId, ImportanceLevels.Unimportant, ct);

    public async Task ResetImportanceAsync(string memoryId, CancellationToken ct = default)
        => await SetImportanceInternalAsync(memoryId, ImportanceLevels.Neutral, ct);

    public async Task SetImportanceAsync(string memoryId, float score, CancellationToken ct = default)
        => await SetImportanceInternalAsync(memoryId, score, ct);

    private async Task SetImportanceInternalAsync(string memoryId, float score, CancellationToken ct)
    {
        var existing = await _store.GetAsync(memoryId, ct);
        if (existing is null) return;

        await _store.UpdateAsync(existing with
        {
            ImportanceScore = score,
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct);
    }

    private void WarnOnModelMismatch(IReadOnlyList<MemoryEntry> results, string userId)
    {
        var currentModel = _embeddings.ModelIdentifier;
        foreach (var m in results)
        {
            if (m.EmbeddingModel is null) continue;
            if (m.EmbeddingModel == currentModel) continue;

            _logger.LogWarning(
                "Memory {Id} for user {UserId} was embedded with model '{StoredModel}' " +
                "but the current provider is '{CurrentModel}'. " +
                "Relevance scores may be meaningless. Call ReindexAsync to re-embed.",
                m.Id, userId, m.EmbeddingModel, currentModel);
            break; // one warning per query is enough
        }
    }

    private static string BuildChatSystemPrompt(IReadOnlyList<MemoryEntry> memories)
    {
        const string basePrompt =
            "You are a helpful, friendly assistant with persistent memory.\n" +
            "You remember things about the user from previous conversations.\n" +
            "Use memories naturally -- don't recite them verbatim, just let them inform your responses.\n" +
            "If you learn something new about the user, acknowledge it warmly.";

        var memoryBlock = MemoryContextBuilder.Build(memories, "What you remember about this user:");
        return memoryBlock.Length == 0
            ? basePrompt
            : $"{basePrompt}\n\n{memoryBlock}";
    }

    private IVerbatimStore GetVerbatimStore()
        => _verbatimStore
           ?? throw new InvalidOperationException(
               "Verbatim memory mode requires an IVerbatimStore registration.");

    private static IReadOnlyList<VerbatimMemory> DeserializeVerbatimImport(string json)
    {
        var export = JsonSerializer.Deserialize<VerbatimMemoryExport>(json, JsonOpts);
        if (export?.Memories is not null)
            return export.Memories;

        return JsonSerializer.Deserialize<List<VerbatimMemory>>(json, JsonOpts)
               ?? [];
    }

    private sealed record VerbatimMemoryExport
    {
        public required string UserId { get; init; }
        public required DateTimeOffset ExportedAt { get; init; }
        public required string Version { get; init; }
        public required List<VerbatimMemory> Memories { get; init; }
    }
}
