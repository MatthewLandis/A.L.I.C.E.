using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// Forgetting and erasing wait for your approval card; these are the cards you see.
public class DestructiveToolTests
{
    [Fact]
    public void Forget_shows_the_fact_it_would_remove()
    {
        var card = ChatPipeline.DestructiveCard("forget_memory", Test.Args("""{"id":1,"erase":false}"""), "User's dog is named Biscuit");
        Assert.Equal("Let A.L.I.C.E. forget this memory?", card?.Title);
        Assert.Contains("User's dog is named Biscuit", card?.Detail);
        Assert.Contains("can't be undone", card?.Detail);
    }

    [Fact]
    public void Erase_everywhere_says_your_messages_change_too()
    {
        var card = ChatPipeline.DestructiveCard("forget_memory", Test.Args("""{"id":1,"erase":true}"""), "User's locker code is 4321");
        Assert.Equal("Let A.L.I.C.E. erase this memory everywhere?", card?.Title);
        Assert.Contains("past messages and summaries", card?.Detail);
    }

    [Fact]
    public void Erasing_history_shows_what_would_be_erased()
    {
        var card = ChatPipeline.DestructiveCard("erase_history", Test.Args("""{"information":"the user's address"}"""), null);
        Assert.Equal("Let A.L.I.C.E. erase this from your chat history?", card?.Title);
        Assert.Contains("the user's address", card?.Detail);
    }

    [Theory]
    [InlineData("save_memory", """{"fact":"x"}""")]
    [InlineData("update_memory", """{"id":1,"fact":"x"}""")]
    [InlineData("search_history", """{"query":"x"}""")]
    [InlineData("forget_memory", """{"id":99,"erase":true}""")]   // no such fact: nothing to delete, no card
    public void Other_tools_and_missing_facts_need_no_card(string name, string args) =>
        Assert.Null(ChatPipeline.DestructiveCard(name, Test.Args(args), null));
}
