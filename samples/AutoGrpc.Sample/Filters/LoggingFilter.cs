using System.Diagnostics;

namespace AutoGrpc.Sample;

/// <summary>
/// 全局过滤器示例：日志 + 耗时统计。
/// 只要实现 IGrpcFilter 并在 AddAutoGrpc 里 AddFilter，它就会包住每一次 RPC 调用。
/// </summary>
public class LoggingFilter : IGrpcFilter
{
    private readonly ILogger<LoggingFilter> _logger;

    public LoggingFilter(ILogger<LoggingFilter> logger)
    {
        _logger = logger;
    }

    public async ValueTask<object?> InvokeAsync(GrpcFilterContext context, Func<ValueTask<object?>> next)
    {
        var method = context.ServiceType.Name + "." + context.MethodName;
        _logger.LogInformation("[AutoGrpc] --> {Method} 参数 {Count} 个", method, context.Arguments.Length);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await next().ConfigureAwait(false);
            _logger.LogInformation("[AutoGrpc] <-- {Method} 成功，耗时 {Elapsed}ms", method, stopwatch.ElapsedMilliseconds);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AutoGrpc] <-- {Method} 失败，耗时 {Elapsed}ms", method, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }
}
