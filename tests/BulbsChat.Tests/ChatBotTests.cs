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

public class LlmMemoryCheckTests
{
    [Fact]
    public void Refuses_a_model_bigger_than_free_memory_and_counts_loaded_models_as_free()
    {
        const long gb = 1_000_000_000;
        // 35 GB model, 16 GB RAM + 2 GB VRAM free, 5 GB model loaded -> ~24 GB free < 36 GB needed
        Assert.NotNull(BulbsChat.Web.Endpoints.LlmEndpoints.CheckMemory(35 * gb, 16 * 1024, 2 * 1024, 5 * gb));
        // 5 GB model fits in the same situation
        Assert.Null(BulbsChat.Web.Endpoints.LlmEndpoints.CheckMemory(5 * gb, 16 * 1024, 2 * 1024, 5 * gb));
    }
}
