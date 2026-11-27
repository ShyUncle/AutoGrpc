#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Timestamp = Google.Protobuf.WellKnownTypes.Timestamp;
using Duration = Google.Protobuf.WellKnownTypes.Duration;
using Int32Value = Google.Protobuf.WellKnownTypes.Int32Value;
using Int64Value = Google.Protobuf.WellKnownTypes.Int64Value;
using UInt32Value = Google.Protobuf.WellKnownTypes.UInt32Value;
using UInt64Value = Google.Protobuf.WellKnownTypes.UInt64Value;
using FloatValue = Google.Protobuf.WellKnownTypes.FloatValue;
using DoubleValue = Google.Protobuf.WellKnownTypes.DoubleValue;
using BoolValue = Google.Protobuf.WellKnownTypes.BoolValue;
using StringValue = Google.Protobuf.WellKnownTypes.StringValue;
using BytesValue = Google.Protobuf.WellKnownTypes.BytesValue;
using SystemType = System.Type;
using SystemDateTime = System.DateTime;
using SystemDateTimeOffset = System.DateTimeOffset;
using SystemTimeSpan = System.TimeSpan;

namespace AutoGrpc
{
    /// <summary>
    /// DTO ↔ protobuf message 双向映射器（运行时兜底版）。
    /// 热路径由生成器产出的内联赋值代码完成；本类在动态类型 / 反射场景下作为后备。
    /// 使用表达式树预编译字段读写器，首次调用时生成强类型委托并缓存，后续无反射开销。
    /// </summary>
    public static class DtoMapper
    {
        // ---- 缓存：每个 (dtoType, msgType) 对的读写委托集合 ----
        private static readonly Dictionary<(SystemType Dto, SystemType Msg), List<FieldAccessor>> _accessors = new();
        private static readonly object _lock = new();

        // ---- 缓存：类型 → 无参构造工厂 ----
        // 原先用 Activator.CreateInstance 每次反射构造对象（AOT 不友好且有反射开销），
        // 这里改成编译成 () => (object)new T() 的委托并按类型缓存。Expression.New 对
        // 值类型（结构体）也有效，因此 decimal/Guid 这类情形同样能覆盖。
        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<SystemType, Func<object>> _factories = new();

        // ---- 缓存：集合类型 → 工厂（List<T> / Dictionary<K,V> / RepeatedField<T> / MapField<K,V>）----
        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<SystemType, Func<object>> _collectionFactories = new();

        /// <summary>
        /// 获取某类型的无参构造委托。带无参构造函数的类型走编译委托（零反射）；
        /// 值类型走 <c>default(T)</c> 装箱；仅当类型没有无参构造函数时，才回落到 Activator 并在失败时抛清晰异常。
        /// </summary>
        private static object CreateInstance(SystemType type)
        {
            var factory = _factories.GetOrAdd(type, BuildFactory);
            return factory();
        }

        private static Func<object> BuildFactory(SystemType type)
        {
            // 值类型（含 decimal/Guid/DateTime）等价于 default(T) 装箱，用 Expression.Default 生成，
            // 避免 Activator 反射（NativeAOT 下 Activator 走不通）。
            if (type.IsValueType)
            {
                var defaultExpr = System.Linq.Expressions.Expression.Convert(
                    System.Linq.Expressions.Expression.Default(type), typeof(object));
                return System.Linq.Expressions.Expression.Lambda<Func<object>>(defaultExpr).Compile();
            }

            var ctor = type.GetConstructor(SystemType.EmptyTypes);
            if (ctor == null)
            {
                // 没有无参构造：DTO 必须有可访问的无参构造函数，否则无法实例化。
                // 这里明确报错比运行期返回 null 更容易定位问题。
                throw new InvalidOperationException(
                    $"AutoGrpc: 类型 {type.FullName} 没有公共无参构造函数，无法作为 DTO 使用。请补充无参构造函数。");
            }

            var ctorExpr = System.Linq.Expressions.Expression.New(ctor);
            var boxed = System.Linq.Expressions.Expression.Convert(ctorExpr, typeof(object));
            return System.Linq.Expressions.Expression.Lambda<Func<object>>(boxed).Compile();
        }

        /// <summary>创建集合实例（编译委托构造，避免每次反射）。</summary>
        private static object CreateCollection(SystemType type)
            => _collectionFactories.GetOrAdd(type, t =>
            {
                var ctor = t.GetConstructor(SystemType.EmptyTypes)
                           ?? throw new InvalidOperationException($"AutoGrpc: 集合类型 {t.FullName} 缺少无参构造函数。");
                var expr = System.Linq.Expressions.Expression.New(ctor);
                var boxed = System.Linq.Expressions.Expression.Convert(expr, typeof(object));
                return System.Linq.Expressions.Expression.Lambda<Func<object>>(boxed).Compile();
            })();

        private sealed class FieldAccessor
        {
            public string DtoName { get; set; } = "";
            public Func<object, object?>? GetDto { get; set; }
            public Action<object, object?>? SetDto { get; set; }
            public Func<object, object?>? GetMsg { get; set; }
            public Action<object, object?>? SetMsg { get; set; }
            public SystemType DtoFieldType { get; set; } = typeof(object);
            public SystemType MsgFieldType { get; set; } = typeof(object);
        }

        // =====================================================================
        //  公开 API：强类型
        // =====================================================================

        /// <summary>将 DTO 转换为 protobuf message。</summary>
        public static TMsg ToProto<TMsg>(object dto) where TMsg : IMessage, new()
        {
            var msg = new TMsg();
            PopulateMessage(dto, msg);
            return msg;
        }

        /// <summary>
        /// 非泛型版本的 message → DTO 转换：目标类型在运行时才确定时使用。
        /// 泛型入口带 <c>new()</c> 约束，编译期就能挡住没有无参构造的类型；
        /// 这个入口无法享受该约束，因此必须给出清晰的运行时错误。
        /// </summary>
        public static object? FromProto(IMessage msg, SystemType dtoType)
        {
            if (dtoType == null) throw new ArgumentNullException(nameof(dtoType));
            var dto = CreateInstance(dtoType);
            PopulateDto(msg, dto);
            return dto;
        }

        /// <summary>将 protobuf message 转换为 DTO。</summary>
        public static TDto FromProto<TDto>(IMessage msg) where TDto : new()
        {
            var dto = new TDto();
            PopulateDto(msg, dto);
            return dto;
        }

        /// <summary>从 IMessage 中按字段名读取值并转换为指定 .NET 类型。</summary>
        public static T? GetFieldAs<T>(IMessage msg, string fieldName)
        {
            var val = GetMsgFieldValue(msg, fieldName);
            return (T?)ConvertFromProto(val, typeof(T));
        }

        /// <summary>向 IMessage 中按字段名写入 .NET 值（自动转换为 protobuf 类型）。</summary>
        public static void SetField(IMessage msg, string fieldName, object? value)
        {
            var prop = msg.GetType().GetProperty(fieldName, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null) return;
            var converted = ConvertToProto(value, prop.PropertyType);
            prop.SetValue(msg, converted);
        }

        /// <summary>把 DTO 填充到已存在的 message 中。</summary>
        public static void PopulateMessage(object dto, IMessage msg)
        {
            var accessors = GetAccessors(dto.GetType(), msg.GetType());
            foreach (var a in accessors)
            {
                var dtoVal = a.GetDto!(dto);
                var protoVal = ConvertToProto(dtoVal, a.MsgFieldType);
                if (a.SetMsg != null) a.SetMsg(msg, protoVal);
                else MergeInto(a.GetMsg!(msg), protoVal);
            }
        }

        /// <summary>把 message 填充到已存在的 DTO 中。</summary>
        public static void PopulateDto(IMessage msg, object dto)
        {
            var accessors = GetAccessors(dto.GetType(), msg.GetType());
            foreach (var a in accessors)
            {
                var protoVal = a.GetMsg!(msg);
                var dtoVal = ConvertFromProto(protoVal, a.DtoFieldType);
                if (a.SetDto != null) a.SetDto(dto, dtoVal);
                else MergeInto(a.GetDto!(dto), dtoVal);
            }
        }

        /// <summary>是否为只读的集合属性（proto 的 map / repeated 字段）。</summary>
        private static bool IsCollectionProperty(SystemType t)
            => typeof(IDictionary).IsAssignableFrom(t) || typeof(IList).IsAssignableFrom(t);

        /// <summary>向已存在的集合实例原地合并数据（用于没有 setter 的只读集合属性）。</summary>
        private static void MergeInto(object? target, object? source)
        {
            if (target == null || source == null) return;
            if (target is IDictionary targetDict && source is IDictionary sourceDict)
            {
                foreach (DictionaryEntry kv in sourceDict) targetDict[kv.Key] = kv.Value;
                return;
            }
            if (target is IList targetList && source is IEnumerable sourceItems)
            {
                foreach (var item in sourceItems) targetList.Add(item);
            }
        }

        // =====================================================================
        //  公开 API：弱类型（用于通用框架）
        // =====================================================================

        public static object? ConvertToProtoValue(object? dtoValue, SystemType targetProtoType)
            => ConvertToProto(dtoValue, targetProtoType);

        public static object? ConvertFromProtoValue(object? protoValue, SystemType targetDtoType)
            => ConvertFromProto(protoValue, targetDtoType);

        // =====================================================================
        //  访问器构建（首次缓存，之后零反射）
        // =====================================================================

        private static List<FieldAccessor> GetAccessors(SystemType dtoType, SystemType msgType)
        {
            lock (_lock)
            {
                var key = (dtoType, msgType);
                if (_accessors.TryGetValue(key, out var cached)) return cached;

                var list = new List<FieldAccessor>();
                var dtoProps = dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.CanRead && p.CanWrite)
                    .ToList();
                // proto 侧的 map / repeated 字段是只读集合属性（MapField<,> / RepeatedField<> 没有 setter），
                // 不能直接赋值，必须允许它们进入配对表，之后原地合并。
                var msgProps = msgType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.CanRead && (p.CanWrite || IsCollectionProperty(p.PropertyType)))
                    .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

                foreach (var dp in dtoProps)
                {
                    if (!msgProps.TryGetValue(dp.Name, out var mp)) continue;
                    list.Add(new FieldAccessor
                    {
                        DtoName = dp.Name,
                        DtoFieldType = dp.PropertyType,
                        MsgFieldType = mp.PropertyType,
                        GetDto = BuildGetter(dp),
                        SetDto = BuildSetter(dp),
                        GetMsg = BuildGetter(mp),
                        SetMsg = mp.CanWrite ? BuildSetter(mp) : null,
                    });
                }

                _accessors[key] = list;
                return list;
            }
        }

        private static Func<object, object?> BuildGetter(PropertyInfo prop)
        {
            var inst = Expression.Parameter(typeof(object), "inst");
            var cast = Expression.Convert(inst, prop.DeclaringType!);
            var access = Expression.Property(cast, prop);
            var box = Expression.Convert(access, typeof(object));
            return Expression.Lambda<Func<object, object?>>(box, inst).Compile();
        }

        private static Action<object, object?> BuildSetter(PropertyInfo prop)
        {
            var inst = Expression.Parameter(typeof(object), "inst");
            var val = Expression.Parameter(typeof(object), "val");
            var castInst = Expression.Convert(inst, prop.DeclaringType!);
            var castVal = Expression.Convert(val, prop.PropertyType);
            var call = Expression.Call(castInst, prop.SetMethod!, castVal);
            return Expression.Lambda<Action<object, object?>>(call, inst, val).Compile();
        }

        // =====================================================================
        //  类型转换（DTO → proto）
        // =====================================================================

        private static object? ConvertToProto(object? value, SystemType protoType)
        {
            // protobuf 的 google.protobuf.*Value 包装类型在 C# 里被生成为 T?（如 Int32Value -> int?），
            // 目标类型是可空值类型时先剥一层，否则 Convert.ChangeType 会抛
            // InvalidCastException: Invalid cast from 'System.Int32' to 'System.Nullable`1[System.Int32]'。
            var protoUnderlying = Nullable.GetUnderlyingType(protoType);
            if (protoUnderlying != null)
            {
                if (value == null) return null;
                return ConvertToProto(value, protoUnderlying);
            }

            if (value == null)
            {
                if (protoType.IsValueType && Nullable.GetUnderlyingType(protoType) == null)
                    return CreateInstance(protoType);
                return null;
            }

            var dtoType = value.GetType();
            var underlying = Nullable.GetUnderlyingType(dtoType) ?? dtoType;

            // WKT 包装类型（protobuf 3.x 用构造器 + Value 属性）
            if (protoType == typeof(Int32Value)) return new Int32Value { Value = (int)value };
            if (protoType == typeof(Int64Value)) return new Int64Value { Value = (long)Convert.ChangeType(value, typeof(long)) };
            if (protoType == typeof(UInt32Value)) return new UInt32Value { Value = (uint)Convert.ChangeType(value, typeof(uint)) };
            if (protoType == typeof(UInt64Value)) return new UInt64Value { Value = (ulong)Convert.ChangeType(value, typeof(ulong)) };
            if (protoType == typeof(FloatValue)) return new FloatValue { Value = (float)Convert.ChangeType(value, typeof(float)) };
            if (protoType == typeof(DoubleValue)) return new DoubleValue { Value = (double)Convert.ChangeType(value, typeof(double)) };
            if (protoType == typeof(BoolValue)) return new BoolValue { Value = (bool)value };
            // StringValue 承载的不一定真是 string：可空 decimal?/Guid? 也落在 google.protobuf.StringValue 上，
            // 直接 (string)value 会抛 InvalidCastException 或按当前区域格式化，必须走统一转换。
            if (protoType == typeof(StringValue)) return new StringValue { Value = (string)ConvertToProto(value, typeof(string))! };
            if (protoType == typeof(BytesValue))
            {
                if (value is byte[] ba) return new BytesValue { Value = ByteString.CopyFrom(ba) };
                if (value is ByteString bs) return new BytesValue { Value = bs };
            }

            // 时间与时间跨度
            if (protoType == typeof(Timestamp))
            {
                if (value is SystemDateTime dt) return Timestamp.FromDateTime(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime());
                if (value is SystemDateTimeOffset dto) return Timestamp.FromDateTimeOffset(dto);
            }
            if (protoType == typeof(Duration))
            {
                if (value is SystemTimeSpan ts) return Duration.FromTimeSpan(ts);
            }

            // enum
            if (protoType.IsEnum) return Enum.ToObject(protoType, Convert.ToInt32(value));

            // string
            if (protoType == typeof(string))
            {
                if (value is SystemDateTime dtS) return dtS.ToString("O");
                if (value is Guid g) return g.ToString("D");
                if (value is SystemTimeSpan tsS) return tsS.ToString("c");
                // decimal 必须用 InvariantCulture：否则在 de-DE 等区域会写出 "1234,56"，
                // 对端（尤其 Go/Java 客户端）会解析失败。生成器内联路径同样用不变文化，两处必须一致。
                if (value is decimal dec) return dec.ToString(CultureInfo.InvariantCulture);
                return Convert.ToString(value, CultureInfo.InvariantCulture)!;
            }

            // byte[] ↔ ByteString
            if (protoType == typeof(ByteString) && value is byte[] bytes) return ByteString.CopyFrom(bytes);

            // repeated
            if (protoType.IsGenericType)
            {
                var gtd = protoType.GetGenericTypeDefinition();
                if (gtd == typeof(RepeatedField<>))
                {
                    var elemType = protoType.GetGenericArguments()[0];
                    var rf = (IList)CreateInstance(protoType)!;
                    foreach (var item in (IEnumerable)value)
                        rf.Add(ConvertToProto(item, elemType));
                    return rf;
                }
                if (gtd == typeof(MapField<,>))
                {
                    var args = protoType.GetGenericArguments();
                    var mf = (IDictionary)CreateInstance(protoType)!;
                    foreach (DictionaryEntry kv in (IDictionary)value)
                        mf[ConvertToProto(kv.Key, args[0])!] = ConvertToProto(kv.Value, args[1]);
                    return mf;
                }
            }

            // 嵌套消息
            if (typeof(IMessage).IsAssignableFrom(protoType) && value is not IMessage)
            {
                var nested = (IMessage)CreateInstance(protoType)!;
                PopulateMessage(value, nested);
                return nested;
            }

            // 默认：直接 ChangeType
            return Convert.ChangeType(value, protoType);
        }

        // =====================================================================
        //  类型转换（proto → DTO）
        // =====================================================================

        private static object? ConvertFromProto(object? value, SystemType dtoType)
        {
            if (value == null)
            {
                if (dtoType.IsValueType && Nullable.GetUnderlyingType(dtoType) == null)
                    return CreateInstance(dtoType);
                return null;
            }

            var protoType = value.GetType();
            var targetUnderlying = Nullable.GetUnderlyingType(dtoType) ?? dtoType;

            // WKT 解包
            if (value is Int32Value i32) return Cast(i32.Value, targetUnderlying);
            if (value is Int64Value i64) return Cast(i64.Value, targetUnderlying);
            if (value is UInt32Value u32) return Cast(u32.Value, targetUnderlying);
            if (value is UInt64Value u64) return Cast(u64.Value, targetUnderlying);
            if (value is FloatValue fv) return Cast(fv.Value, targetUnderlying);
            if (value is DoubleValue dv) return Cast(dv.Value, targetUnderlying);
            if (value is BoolValue bv) return Cast(bv.Value, targetUnderlying);
            if (value is StringValue sv) return Cast(sv.Value, targetUnderlying);
            if (value is BytesValue bsv)
            {
                if (targetUnderlying == typeof(byte[])) return bsv.Value.ToByteArray();
                return bsv.Value;
            }

            // Timestamp/Duration
            if (value is Timestamp ts)
            {
                if (targetUnderlying == typeof(SystemDateTimeOffset)) return ts.ToDateTimeOffset();
                return ts.ToDateTime();
            }
            if (value is Duration dur) return dur.ToTimeSpan();

            // enum
            if (protoType.IsEnum)
            {
                if (targetUnderlying.IsEnum) return Enum.ToObject(targetUnderlying, (int)value);
                return Cast(Convert.ToInt32(value), targetUnderlying);
            }

            // ByteString → byte[]
            if (value is ByteString bs && targetUnderlying == typeof(byte[])) return bs.ToByteArray();

            // string 反序列化
            if (value is string s)
            {
                if (targetUnderlying == typeof(SystemDateTime) && SystemDateTime.TryParse(s, out var d)) return d;
                if (targetUnderlying == typeof(SystemDateTimeOffset) && SystemDateTimeOffset.TryParse(s, out var d2)) return d2;
                if (targetUnderlying == typeof(Guid) && Guid.TryParse(s, out var g)) return g;
                // decimal 必须按不变文化解析：生成器端用 InvariantCulture 序列化，
                // 若交给 Convert.ChangeType 会按当前线程区域解析，在小数点为逗号的区域会解析失败或得错值。
                if (targetUnderlying == typeof(decimal)) return decimal.Parse(s, NumberStyles.Number, CultureInfo.InvariantCulture);
                if (targetUnderlying == typeof(SystemTimeSpan) && SystemTimeSpan.TryParse(s, out var t)) return t;
                return Cast(s, targetUnderlying);
            }

            // Repeated → List/IList
            if (value is IList rl)
            {
                if (targetUnderlying.IsGenericType)
                {
                    var tgtGtd = targetUnderlying.GetGenericTypeDefinition();
                    var tgtElem = targetUnderlying.GetGenericArguments()[0];
                    if (tgtGtd == typeof(List<>) || tgtGtd == typeof(IList<>) || tgtGtd == typeof(IEnumerable<>)
                        || tgtGtd == typeof(IReadOnlyList<>) || tgtGtd == typeof(ICollection<>) || tgtGtd == typeof(IReadOnlyCollection<>))
                    {
                        var list = (IList)CreateCollection(typeof(List<>).MakeGenericType(tgtElem))!;
                        foreach (var item in rl) list.Add(ConvertFromProto(item, tgtElem));
                        return list;
                    }
                }
            }

            // MapField → Dictionary
            if (value is IDictionary mp)
            {
                if (targetUnderlying.IsGenericType)
                {
                    var tgtGtd = targetUnderlying.GetGenericTypeDefinition();
                    var args = targetUnderlying.GetGenericArguments();
                    if (tgtGtd == typeof(Dictionary<,>) || tgtGtd == typeof(IDictionary<,>)
                        || tgtGtd == typeof(IReadOnlyDictionary<,>))
                    {
                        var dict = (IDictionary)CreateCollection(typeof(Dictionary<,>).MakeGenericType(args[0], args[1]))!;
                        foreach (DictionaryEntry kv in mp)
                            dict[ConvertFromProto(kv.Key, args[0])!] = ConvertFromProto(kv.Value, args[1]);
                        return dict;
                    }
                }
            }

            // 嵌套消息 → DTO
            if (value is IMessage msg && !typeof(IMessage).IsAssignableFrom(targetUnderlying))
            {
                var dto = CreateInstance(targetUnderlying);
                if (dto != null) PopulateDto(msg, dto);
                return dto;
            }

            return Cast(value, targetUnderlying);
        }

        private static object? Cast(object? v, SystemType t)
        {
            if (v == null) return null;
            if (t.IsInstanceOfType(v)) return v;
            if (t.IsEnum) return Enum.ToObject(t, Convert.ToInt32(v));
            return Convert.ChangeType(v, t);
        }

        private static object? GetMsgFieldValue(IMessage msg, string name)
        {
            var prop = msg.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            return prop?.GetValue(msg);
        }
    }

    /// <summary>客户端调用选项的扩展工具（封装 Deadline/Metadata/CT 等）。</summary>
    public static class GrpcCallOptions
    {
        public static global::Grpc.Core.CallOptions Create(
            CancellationToken cancellationToken = default,
            global::Grpc.Core.Metadata? headers = null,
            global::System.DateTime? deadline = null,
            global::System.TimeSpan? timeout = null)
        {
            var opts = new global::Grpc.Core.CallOptions(cancellationToken: cancellationToken, headers: headers);
            if (deadline.HasValue) opts = opts.WithDeadline(deadline.Value);
            if (timeout.HasValue) opts = opts.WithDeadline(global::System.DateTime.UtcNow.Add(timeout.Value));
            return opts;
        }
    }
}
