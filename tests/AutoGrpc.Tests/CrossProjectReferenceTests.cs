using System.Reflection;
using AutoGrpc.Tests.Contracts;
using Xunit;

namespace AutoGrpc.Tests;

/// <summary>
/// 跨工程类型解析的回归测试。
/// <para>
/// 生成器此前自己拼"影子编译"（AppDomain + ~/.nuget 猜路径），拿不到 ProjectReference 的程序集，
/// 导致 DTO 里引用另一个工程的类型时，proto 只有字段没有 message 定义，protoc 报类型未定义。
/// 现在改为消费 MSBuild 的 @(ReferencePath)，这里锁住该行为。
/// </para>
/// </summary>
public class CrossProjectReferenceTests
{
    /// <summary>
    /// DTO 字段引用另一个工程（AutoGrpc.Tests.Shared）的类型，必须生成对应 message。
    /// 若解析失败，这个类型根本不会出现，用例直接失败。
    /// </summary>
    [Fact]
    public void DtoReferencingTypeFromAnotherProject_GeneratesNestedMessage()
    {
        var genOrder = typeof(IOrderService).Assembly
            .GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order");

        Assert.NotNull(genOrder);

        var total = genOrder!.GetProperty("Total");
        Assert.NotNull(total);

        // 字段类型必须是指向生成 message 的引用，而不是退化成 string
        var propertyType = total!.PropertyType;
        Assert.Equal("Money", propertyType.Name);
        Assert.Equal("AutoGrpc.Tests.Contracts.AutoGrpcGenerated", propertyType.Namespace);
    }

    /// <summary>
    /// 跨工程类型内部的 decimal 也必须走字符串承载。
    /// 若生成器对「引用程序集里的类型」算不出 SpecialType 又没有名称兜底，
    /// System.Decimal 会被当成 DTO 展开成 message Decimal { Byte scale = 1; }，用例即失败。
    /// </summary>
    [Fact]
    public void DecimalInsideCrossProjectType_IsStillString()
    {
        var genMoney = typeof(IOrderService).Assembly
            .GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Money");

        Assert.NotNull(genMoney);
        Assert.Equal(typeof(string), genMoney!.GetProperty("Value")!.PropertyType);
        Assert.Equal(typeof(string), genMoney.GetProperty("Currency")!.PropertyType);

        // 绝不能出现把 System.Decimal 展开成的消息类型
        var bogus = typeof(IOrderService).Assembly
            .GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Decimal");
        Assert.Null(bogus);
    }
}