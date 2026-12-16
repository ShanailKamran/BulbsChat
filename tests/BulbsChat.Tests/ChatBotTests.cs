using BulbsChat.Web.Services;
using Xunit;

namespace BulbsChat.Tests;

public class ChatBotTests
{
    [Theory]
    [InlineData("/chat hello there", "hello there")]
    [InlineData("/CHAT  hi ", "hi")]
    [InlineData("/chat", null)]
    [InlineData("/chat   ", null)]
    [InlineData("/chatter hi", null)]
    [InlineData("hello /chat hi", null)]
    public void GetPrompt_only_matches_the_command(string content, string? expected) =>
        Assert.Equal(expected, ChatBotService.GetPrompt(content));

    [Fact]
    public void BuildContext_caps_at_four_messages_ending_with_the_question()
    {
        var history = Enumerable.Range(1, 8).Select(i => (i % 2 == 1 ? "user" : "assistant", $"m{i}")).ToList();
        var ctx = ChatBotService.BuildContext(history, "new");
        Assert.Equal(ChatBotService.ContextMessages, ctx.Count);
        Assert.Equal(["m6", "m7", "m8", "new"], ctx.Select(m => m.Content));
    }

    [Fact]
    public void Normalize_starts_with_user_alternates_and_folds_in_system()
    {
        var list = AuroraLlm.Normalize("sys", [("assistant", "Hi"), ("user", "a"), ("user", "b"), ("assistant", "c")]);
        Assert.Equal(["user", "assistant", "user", "assistant"], list.Select(m => m.Role));
        Assert.Equal("sys", list[0].Content);
        Assert.Equal("a\n\nb", list[2].Content);

        var withUserFirst = AuroraLlm.Normalize("sys", [("user", "q")]);
        Assert.Equal("sys\n\nq", Assert.Single(withUserFirst).Content);
    }
}
