using System.Reflection;
using AutoGrpc.Tests.Contracts;
using Xunit;

namespace AutoGrpc.Tests;

/// <summary>
/// 生成契约的回归测试。
/// 之前出现过两类问题，都在这里用反射/特性断言兜住：
/// 1) decimal/Guid 被当成 message 生成 `Decimal amount = 1;`，protoc 直接失败；
/// 2) 客户端只有具体类、没有接口，DI 靠构造函数推断。
/// </summary>
public class GeneratedContractTests
{
    [Fact]
    public void ClientInterface_IsGenerated_AndImplementedByClient()
    {
        var contracts = typeof(IOrderService).Assembly;

        var iface = contracts.GetType("AutoGrpc.Tests.Contracts.IOrderServiceClient");
        Assert.NotNull(iface);
        Assert.True(iface!.IsInterface, "IOrderServiceClient 必须是接口");

        var impl = contracts.GetType("AutoGrpc.Tests.Contracts.OrderServiceClient");
        Assert.NotNull(impl);
        Assert.True(iface.IsAssignableFrom(impl), "OrderServiceClient 必须实现 IOrderServiceClient");
    }

    /// <summary>
    /// 客户端必须携带元数据特性，DI 靠它拿到接口与原生客户端类型，
    /// 而不是猜测「唯一的单参数构造函数」。
    /// </summary>
    [Fact]
    public void ClientHasMetadataAttribute_ForExplicitDiRegistration()
    {
        var impl = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.OrderServiceClient")!;
        var attr = impl.GetCustomAttribute<AutoGrpcClientAttribute>();

        Assert.NotNull(attr);
        Assert.Equal("AutoGrpc.Tests.Contracts.IOrderServiceClient", attr!.InterfaceType.FullName);
        Assert.NotNull(attr.NativeClientType);
        Assert.Contains("OrderService", attr.NativeClientType.FullName);
    }

    /// <summary>四种 rpc 形态都要出现在客户端接口上（含流式）。</summary>
    [Fact]
    public void ClientInterface_CoversAllRpcShapes()
    {
        var iface = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.IOrderServiceClient")!;
        var methods = iface.GetMethods().Select(m => m.Name).ToHashSet();

        Assert.Contains("CreateOrder", methods);   // 一元 + 多参数
        Assert.Contains("GetOrder", methods);      // 一元
        Assert.Contains("ListOrders", methods);    // 服务端流
        Assert.Contains("BatchCreate", methods);   // 客户端流
        Assert.Contains("EchoOrders", methods);    // 双向流
    }

    /// <summary>
    /// 生成的 protobuf 消息里，decimal/Guid 必须用 string 承载。
    /// 注意 protobuf 的 wrapper 规则：proto 里写 google.protobuf.StringValue，
    /// C# 侧属性会生成为原生 string（可空语义由 null 表达），而不是 StringValue 对象；
    /// Int32Value 同理生成为 int?。断言必须按这个规则写，否则测的是错误预期。
    /// </summary>
    [Fact]
    public void DecimalAndGuid_AreMappedToStringOnWire()
    {
        var genOrder = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order")!;

        Assert.Equal(typeof(string), genOrder.GetProperty("Amount")!.PropertyType);
        Assert.Equal(typeof(string), genOrder.GetProperty("Key")!.PropertyType);

        // 可空版本：StringValue → C# 原生 string（null 表示未设置）
        Assert.Equal(typeof(string), genOrder.GetProperty("OptionalAmount")!.PropertyType);
        Assert.Equal(typeof(string), genOrder.GetProperty("OptionalKey")!.PropertyType);

        // 时间必须是 Timestamp，不能退化为 string
        Assert.Equal("Google.Protobuf.WellKnownTypes.Timestamp",
            genOrder.GetProperty("CreatedAt")!.PropertyType.FullName);

        // int? 走 Int32Value → C# 侧 int?
        Assert.Equal(typeof(int?), genOrder.GetProperty("Count")!.PropertyType);
    }

    [Fact]
    public void EnumReferencedOnlyByDtoProperty_IsStillEmitted()
    {
        // Order.Status 是 DTO 字段（不是方法签名），生成的枚举类型必须存在
        var enumType = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.OrderStatus");
        Assert.NotNull(enumType);
        Assert.True(enumType!.IsEnum);
        Assert.Contains("Paid", System.Enum.GetNames(enumType));
    }
}