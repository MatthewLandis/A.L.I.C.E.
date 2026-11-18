using ALICE.Server.Services;

namespace ALICE.Server.Tests;

public class ApprovalBrokerTests
{
    [Fact]
    public async Task Waits_until_you_answer()
    {
        var broker = new ApprovalBroker();
        var (id, answer) = broker.Ask(CancellationToken.None);

        Assert.False(answer.IsCompleted);           // nothing happens before you click
        Assert.True(broker.TryAnswer(id, approve: true));
        Assert.True(await answer);
    }

    [Fact]
    public async Task Deny_and_unknown_ids()
    {
        var broker = new ApprovalBroker();
        var (id, answer) = broker.Ask(CancellationToken.None);

        Assert.True(broker.TryAnswer(id, approve: false));
        Assert.False(await answer);
        Assert.False(broker.TryAnswer(id, approve: true));                      // already answered
        Assert.False(broker.TryAnswer(Guid.NewGuid().ToString(), approve: true)); // not ours
    }

    [Fact]
    public async Task Leaving_the_page_counts_as_deny()
    {
        var broker = new ApprovalBroker();
        using var cancel = new CancellationTokenSource();
        var (_, answer) = broker.Ask(cancel.Token);

        cancel.Cancel();
        Assert.False(await answer);
    }
}
