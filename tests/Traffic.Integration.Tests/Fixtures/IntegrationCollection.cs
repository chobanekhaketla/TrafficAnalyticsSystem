// Verifies: xUnit collection definition for shared IntegrationCollectionFixture
namespace Traffic.Integration.Tests.Fixtures;

[CollectionDefinition("IntegrationCollection")]
public class IntegrationCollection : ICollectionFixture<IntegrationCollectionFixture>
{
}
