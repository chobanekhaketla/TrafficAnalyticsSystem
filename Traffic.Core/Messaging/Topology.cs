namespace Traffic.Core.Messaging;

public static class Topology
{
    public const string MainExchange = "traffic.telemetry.exchange";
    public const string MainQueue = "telemetry.processing.queue";
    public const string MainRoutingKey = "telemetry.raw";

    public const string DlxExchange = "telemetry.dead-letter.exchange";
    public const string DlxQueue = "telemetry.dead-letter.queue";
    public const string DlxRoutingKey = "dead-letter-poison";

    public const string RetryExchange = "telemetry.retry.exchange";
    public const string RetryQueue = "telemetry.retry.queue";
    public const string RetryRoutingKey = "telemetry.retry";
}
