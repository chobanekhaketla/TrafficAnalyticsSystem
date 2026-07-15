// Verifies: base class for integration tests provides fresh NpgsqlConnection and RabbitMQ channel
using Npgsql;
using RabbitMQ.Client;
using Traffic.Core.Messaging;
using Traffic.Database.Migrations;

namespace Traffic.Integration.Tests.Fixtures;

[Collection("IntegrationCollection")]
public abstract class IntegrationTestBase : IAsyncLifetime
{
    private readonly IntegrationCollectionFixture _fixture;
    private bool _migrated;

    protected IntegrationTestBase(IntegrationCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public virtual async Task InitializeAsync()
    {
        if (!_migrated)
        {
            DbUpRunner.Run(_fixture.PostgresConnectionString);
            _migrated = true;
        }
        await Task.CompletedTask;
    }

    public virtual async Task DisposeAsync()
    {
        await Task.CompletedTask;
    }

    protected async Task<NpgsqlConnection> CreateConnectionAsync()
    {
        var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    protected async Task<IChannel> CreateChannelAsync()
    {
        var factory = new ConnectionFactory
        {
            HostName = _fixture.RabbitMqHost,
            Port = _fixture.RabbitMqPort,
            UserName = _fixture.RabbitMqUsername,
            Password = _fixture.RabbitMqPassword
        };
        var connection = await factory.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();

        await channel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true);
        await channel.QueueDeclareAsync(queue: Topology.MainQueue, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey);

        return channel;
    }
}
