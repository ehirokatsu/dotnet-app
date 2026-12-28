using OMMS.Services;

namespace OMMS.Tests;

public sealed class BedrockRagConversationGateTests
{
    [Fact]
    public async Task ConcurrentTabs_OnlyOneCanAcquireTheSameConversation()
    {
        var gate = new BedrockRagConversationGate();
        var id = Guid.NewGuid();
        var leases = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => gate.TryAcquire(id))));
        try
        {
            Assert.Single(leases, lease => lease is not null);
            using var otherConversation = gate.TryAcquire(Guid.NewGuid());
            Assert.NotNull(otherConversation);
        }
        finally { foreach (var lease in leases) lease?.Dispose(); }
        using var next = gate.TryAcquire(id);
        Assert.NotNull(next);
    }

    [Fact]
    public void OldLeaseDisposedTwice_DoesNotUnlockLaterSend()
    {
        var gate = new BedrockRagConversationGate();
        var id = Guid.NewGuid();
        var old = gate.TryAcquire(id)!;
        old.Dispose();
        using var current = gate.TryAcquire(id);
        Assert.NotNull(current);
        old.Dispose();
        Assert.Null(gate.TryAcquire(id));
    }
}
