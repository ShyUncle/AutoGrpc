using AutoGrpc.Tests.Contracts;
using Xunit;
using GenOrder = AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order;

namespace AutoGrpc.Tests;

/// <summary>
/// global usings 解析的回归测试。
/// <para>
/// 生成器过去硬编码一份 global using 清单（System / Collections.Generic / Linq / Threading /
/// Tasks / IO）。项目一旦改 &lt;ImplicitUsings&gt; 或写自定义 global using，
/// 影子编译就解析不出类型，Classify 落到兜底分支，最常见的事故是
/// <c>DateTime?</c> 静默退化成 string（proto 里出现 string 而不是 Timestamp）。
/// 现在改为消费 MSBuild 的 @(Using)，这里锁住结果。
/// </para>
/// </summary>
public class GlobalUsingsTests
{
    /// <summary>
    /// 契约源码里没有写 <c>using System;</c>，DateTime 完全依赖 ImplicitUsings 提供。
    /// 能正确映射成 Timestamp，说明 global usings 被真实读取了。
    /// </summary>
    [Fact]
    public void DateTimeResolvedViaImplicitUsings_MapsToTimestamp()
    {
        var createdAt = typeof(GenOrder).GetProperty("CreatedAt");
        Assert.NotNull(createdAt);
        Assert.Equal("Google.Protobuf.WellKnownTypes.Timestamp", createdAt!.PropertyType.FullName);
    }

    /// <summary>
    /// 反向校验：不能出现"DateTime 被当成字符串"的退化产物。
    /// </summary>
    [Fact]
    public void DateTimeIsNotDegradedToString()
    {
        var createdAt = typeof(GenOrder).GetProperty("CreatedAt");
        Assert.NotEqual(typeof(string), createdAt!.PropertyType);
    }

    /// <summary>
    /// 同理，int? 依赖 System / System.Collections.Generic 等隐式 using 才能解析成包装类型；
    /// 解析失败会退化成 string。
    /// </summary>
    [Fact]
    public void NullableIntResolvedViaImplicitUsings_MapsToInt32()
    {
        var count = typeof(GenOrder).GetProperty("Count");
        Assert.NotNull(count);
        Assert.Equal(typeof(int?), count!.PropertyType);
    }
}