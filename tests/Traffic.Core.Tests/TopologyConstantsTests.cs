using Traffic.Core.Messaging;

namespace Traffic.Core.Tests;

public class TopologyConstantsTests
{
    [Fact]
    public void AllConstants_AreNonEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(Topology.MainExchange));
        Assert.False(string.IsNullOrWhiteSpace(Topology.MainQueue));
        Assert.False(string.IsNullOrWhiteSpace(Topology.MainRoutingKey));
        Assert.False(string.IsNullOrWhiteSpace(Topology.DlxExchange));
        Assert.False(string.IsNullOrWhiteSpace(Topology.DlxQueue));
        Assert.False(string.IsNullOrWhiteSpace(Topology.DlxRoutingKey));
        Assert.False(string.IsNullOrWhiteSpace(Topology.RetryExchange));
        Assert.False(string.IsNullOrWhiteSpace(Topology.RetryQueue));
        Assert.False(string.IsNullOrWhiteSpace(Topology.RetryRoutingKey));
    }

    [Fact]
    public void DlxExchange_DiffersFromMainExchange()
    {
        Assert.NotEqual(Topology.MainExchange, Topology.DlxExchange);
    }

    [Fact]
    public void RetryExchange_DiffersFromMainExchange()
    {
        Assert.NotEqual(Topology.MainExchange, Topology.RetryExchange);
    }

    // Design guarantee: all 9 topology constants are pairwise-unique (C(9,2) = 36 combinations)
    [Fact]
    public void AllConstants_ArePairwiseUnique()
    {
        var constants = new[]
        {
            Topology.MainExchange,
            Topology.MainQueue,
            Topology.MainRoutingKey,
            Topology.DlxExchange,
            Topology.DlxQueue,
            Topology.DlxRoutingKey,
            Topology.RetryExchange,
            Topology.RetryQueue,
            Topology.RetryRoutingKey
        };

        for (int i = 0; i < constants.Length; i++)
        {
            for (int j = i + 1; j < constants.Length; j++)
            {
                Assert.NotEqual(constants[i], constants[j]);
            }
        }
    }
}
