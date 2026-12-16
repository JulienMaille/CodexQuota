using System;
using CodexQuota.Services;
using Xunit;

namespace CodexQuota.Tests;

public class CodexCliPromptSenderTests
{
    [Theory]
    [InlineData("{\"type\":\"turn.completed\"}")]
    [InlineData("{\"type\": \"turn.completed\", \"usage\": {}}")]
    [InlineData("{\"type\":\"thread.started\"}\n{\"type\":\"turn.completed\"}\n")]
    public void CompletedTurnIsRecognized(string stdout)
        => Assert.True(CodexCliPromptSender.HasCompletedTurn(stdout));

    [Theory]
    [InlineData("")]
    [InlineData("{\"type\":\"turn.failed\"}")]
    [InlineData("Reading prompt...\n")]
    [InlineData("{not json}")]
    public void IncompleteOutputIsRejected(string stdout)
        => Assert.False(CodexCliPromptSender.HasCompletedTurn(stdout));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7 * 60, 7 * 60)]
    [InlineData(23 * 60 + 59, 23 * 60 + 59)]
    public void ValidMinutesAreKept(int input, int expected)
        => Assert.Equal(expected, WindowStarterSettings.NormalizeMinutes(input));

    [Theory]
    [InlineData(-1)]
    [InlineData(24 * 60)]
    [InlineData(int.MaxValue)]
    public void InvalidMinutesFallBackToDefault(int input)
        => Assert.Equal(WindowStarterSettings.DefaultTimeOfDayMinutes, WindowStarterSettings.NormalizeMinutes(input));

    [Fact]
    public void DefaultScheduleIsSevenAm()
        => Assert.Equal(7 * 60, WindowStarterSettings.DefaultTimeOfDayMinutes);

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("  gpt-x  ", "gpt-x")]
    [InlineData("gpt-5/codex", "gpt-5/codex")]
    [InlineData("a b", "")]
    [InlineData("-bad", "")]
    public void ModelNormalization(string? input, string expected)
        => Assert.Equal(expected, WindowStarterSettings.NormalizeModel(input));

    [Fact]
    public void OverlongModelFallsBackToDefault()
        => Assert.Equal(string.Empty, WindowStarterSettings.NormalizeModel(new string('a', 129)));

    [Fact]
    public void BuildArgumentsOmitsModelWhenEmpty()
    {
        var args = CodexCliPromptSender.BuildArguments("hi", null, "dir");

        Assert.DoesNotContain("--model", args);
        Assert.Equal("exec", args[0]);
        Assert.Equal("hi", args[^1]);
    }

    [Fact]
    public void BuildArgumentsIncludesNormalizedModel()
    {
        var args = CodexCliPromptSender.BuildArguments("hi", "  gpt-test  ", "dir");

        int index = args.IndexOf("--model");
        Assert.True(index >= 0);
        Assert.Equal("gpt-test", args[index + 1]);
        Assert.Equal("hi", args[^1]);
    }

    [Fact]
    public void ParseModelCatalogListsVisibleByPriorityWithFirstAsDefault()
    {
        const string json = """
            {"models":[
                {"slug":"b-model","display_name":"B","visibility":"list","priority":2},
                {"slug":"hidden","visibility":"hide","priority":0},
                {"slug":"a-model","display_name":"A","visibility":"list","priority":1},
                {"slug":"c-model","visibility":"list"}
            ]}
            """;

        var catalog = CodexCliPromptSender.ParseModelCatalog(json);

        Assert.Equal(new[] { "a-model", "b-model", "c-model" }, catalog.Slugs);
        Assert.Equal("a-model", catalog.DefaultSlug);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"models":[]}""")]
    public void ParseModelCatalogEmptyOnBadInput(string json)
    {
        var catalog = CodexCliPromptSender.ParseModelCatalog(json);

        Assert.Empty(catalog.Slugs);
        Assert.Null(catalog.DefaultSlug);
    }
}
