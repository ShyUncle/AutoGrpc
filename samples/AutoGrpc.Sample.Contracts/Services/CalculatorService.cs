using AutoGrpc;

namespace AutoGrpc.Sample;

/// <summary>
/// 契约可以直接标在普通类上，连接口都不用写。
/// 这种情况实现就写在这个类里，生成的服务绑定会从容器解析它本身。
/// </summary>
[GrpcService]
public class CalculatorService
{
    /// <summary>多参数一元调用：自动生成 AddRequest 包装消息。</summary>
    public Task<int> Add(int a, int b, CancellationToken cancellationToken = default)
        => Task.FromResult(a + b);

    /// <summary>三参数混合类型：多参数自动包装。</summary>
    public Task<double> Multiply(double a, double b, double scale, CancellationToken cancellationToken = default)
        => Task.FromResult(a * b * scale);
}
