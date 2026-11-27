using AutoGrpc;

namespace AutoGrpc.Tests.Contracts;

public enum OrderStatus
{
    Created = 1,
    Paid = 2,
    Shipped = 3,
}

/// <summary>
/// 回归用 DTO：专门覆盖易踩坑的类型映射。
/// decimal / Guid 必须映射为 proto string（proto3 没有这两个标量），
/// 可空版本走 google.protobuf.StringValue 包装。
/// </summary>
public class Order
{
    [GrpcField(1)] public int Id { get; set; }

    [GrpcField(2)] public string Name { get; set; } = "";

    /// <summary>decimal 必须用字符串承载，否则会生成非法的 `Decimal amount = 1;`。</summary>
    [GrpcField(3)] public decimal Amount { get; set; }

    /// <summary>Guid 同理，必须字符串承载。</summary>
    [GrpcField(4)] public Guid Key { get; set; }

    /// <summary>可空 decimal → google.protobuf.StringValue，往返后仍为 null。</summary>
    [GrpcField(5)] public decimal? OptionalAmount { get; set; }

    /// <summary>可空 Guid → google.protobuf.StringValue。</summary>
    [GrpcField(6)] public Guid? OptionalKey { get; set; }

    [GrpcField(7)] public OrderStatus Status { get; set; }

    /// <summary>DateTime? → google.protobuf.Timestamp。</summary>
    [GrpcField(8)] public DateTime? CreatedAt { get; set; }

    /// <summary>int? → google.protobuf.Int32Value。</summary>
    [GrpcField(9)] public int? Count { get; set; }

    [GrpcField(10)] public List<string> Tags { get; set; } = new();

    [GrpcField(11)] public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>decimal 的集合，验证 repeated string 的逐元素解析。</summary>
    [GrpcField(12)] public List<decimal> Splits { get; set; } = new();

    /// <summary>
    /// 来自另一个工程（AutoGrpc.Tests.Shared）的业务类型。
    /// 回归点：生成器必须能从项目引用里解析它并生成嵌套 message，
    /// 且它内部的 decimal 仍要映射成 string（不能展开成 Decimal 消息）。
    /// </summary>
    [GrpcField(13)] public global::AutoGrpc.Tests.Shared.Money Total { get; set; } = new();
}

/// <summary>
/// 回归用服务契约：四种 rpc 形态 + 多参数包装 + decimal/Guid 直参。
/// </summary>
[GrpcService]
public interface IOrderService
{
    /// <summary>一元 + 多参数（自动生成 XxxRequest 包装消息）。</summary>
    Task<Order> CreateOrder(string name, decimal amount, Guid key,
        CancellationToken cancellationToken = default);

    /// <summary>一元 + 单 DTO 参数。</summary>
    Task<Order> GetOrder(int id, CancellationToken cancellationToken = default);

    /// <summary>服务端流。</summary>
    IAsyncEnumerable<Order> ListOrders(CancellationToken cancellationToken = default);

    /// <summary>客户端流。</summary>
    Task<int> BatchCreate(IAsyncEnumerable<Order> orders, CancellationToken cancellationToken = default);

    /// <summary>双向流。</summary>
    IAsyncEnumerable<Order> EchoOrders(IAsyncEnumerable<Order> orders, CancellationToken cancellationToken = default);
}