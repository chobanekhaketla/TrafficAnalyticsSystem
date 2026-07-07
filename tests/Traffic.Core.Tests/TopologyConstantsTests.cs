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
}
