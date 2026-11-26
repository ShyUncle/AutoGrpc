namespace AutoGrpc.Sample;

public class HealthCheckService : IHealthCheckService
{
    public Task<bool> Check(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(true);
    }
}
