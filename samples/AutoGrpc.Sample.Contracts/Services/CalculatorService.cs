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

    /// <summary>返回 decimal 时自动用字符串承载（proto 没有 decimal 类型），避免浮点精度丢失。</summary>
    public Task<decimal> Divide(decimal a, decimal b, CancellationToken cancellationToken = default)
        => Task.FromResult(b == 0 ? 0m : a / b);
}
