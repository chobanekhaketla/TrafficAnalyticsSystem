using System.Threading.Tasks;
using Traffic.Core.Messages;

namespace Traffic.Core.Interfaces
{
    public interface ITelemetryPublisher
    {
        Task PublishAsync(EventEnvelope envelope);
    }
}