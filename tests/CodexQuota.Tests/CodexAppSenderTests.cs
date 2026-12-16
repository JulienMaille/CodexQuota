using System.Collections.Generic;
using CodexQuota.Services;
using Xunit;

namespace CodexQuota.Tests;

/// <summary>Pins the app-server thread/list parsing used to map sidebar titles to thread UUIDs
/// for deeplink navigation (Schedex/Codex Queue discovery pattern).</summary>
public class CodexAppSenderTests
{
    [Fact]
    public void ParseThreadListResponseReadsThreadsAndCursor()
    {
        const string json = """{"id":2,"result":{"data":[{"id":"11111111-1111-4111-8111-111111111111","name":"Planifier K7","preview":"Planifier K7 Corning svp","updatedAt":1790000000},{"id":"22222222-2222-4222-8222-222222222222","name":null,"preview":"hello","updatedAt":1780000000}],"nextCursor":"abc"}}""";

        var (threads, nextCursor) = CodexAppSender.ParseThreadListResponse(json);

        Assert.Equal("abc", nextCursor);
        Assert.Equal(2, threads.Count);
        Assert.Equal("11111111-1111-4111-8111-111111111111", threads[0].Id);
        Assert.Equal("Planifier K7", threads[0].Name);
        Assert.Null(threads[1].Name);
        Assert.Equal(1790000000, threads[0].UpdatedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"id":2,"error":{"message":"boom"}}""")]
    public void ParseThreadListResponseEmptyOnBadInput(string json)
    {
        var (threads, nextCursor) = CodexAppSender.ParseThreadListResponse(json);

        Assert.Empty(threads);
        Assert.Null(nextCursor);
    }

    [Fact]
    public void ParseThreadListResponseSkipsEntriesWithoutId()
    {
        const string json = """{"id":2,"result":{"data":[{"name":"no id"},{"id":"33333333-3333-4333-8333-333333333333","name":"ok"}]}}""";

        var (threads, _) = CodexAppSender.ParseThreadListResponse(json);

        Assert.Single(threads);
        Assert.Equal("ok", threads[0].Name);
    }

    [Fact]
    public void BuildCatalogMapExcludesAmbiguousTitlesAndSkipsBlanks()
    {
        var rows = new List<(string? Title, string? ThreadId, double UpdatedAt)>
        {
            ("Planifier K7", "old-id", 100),
            ("Planifier K7", "new-id", 200),
            ("Unique title", "unique-id", 150),
            (null, "no-title", 300),
            ("No id", null, 300),
            ("  ", "blank-title", 300),
        };

        var map = CodexAppSender.BuildCatalogMap(rows);

        // Two threads share the Planifier title: guessing the latest could navigate to the
        // wrong chat, so the title is excluded and callers fall back to UI activation.
        Assert.False(map.ContainsKey("Planifier K7"));
        Assert.Equal("unique-id", map["Unique title"]);
        Assert.Single(map);
    }

    [Fact]
    public void BuildThreadNameMapExcludesAmbiguousTitlesAndSeparatesPreviews()
    {
        var threads = new List<(string Id, string? Name, string? Preview, double UpdatedAt)>
        {
            ("old-id", "Same title", "first prompt", 100),
            ("new-id", "Same title", "first prompt", 200),
            ("other-id", null, "unique preview", 150),
        };

        var (byName, byPreview) = CodexAppSender.BuildThreadNameMap(threads);

        Assert.False(byName.ContainsKey("Same title"));
        Assert.False(byPreview.ContainsKey("first prompt"));
        Assert.Equal("other-id", byPreview["unique preview"]);
        Assert.False(byName.ContainsKey("unique preview"));
    }
}
