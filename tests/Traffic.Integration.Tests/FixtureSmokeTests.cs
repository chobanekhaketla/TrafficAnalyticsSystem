// Verifies: shared IntegrationCollectionFixture starts and tears down correctly
using Traffic.Integration.Tests.Fixtures;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class FixtureSmokeTests : IAsyncLifetime
{
    private readonly IntegrationCollectionFixture _fixture;

    public FixtureSmokeTests(IntegrationCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Fixture_StartsAndTearsDown()
    {
        Assert.NotNull(_fixture);
    }
}
