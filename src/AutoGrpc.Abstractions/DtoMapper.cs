#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Google.Protobuf;
// 注意：不能整体引入 Google.Protobuf.WellKnownTypes，它包含名为 Type 的类型，会与 System.Type 冲突
using Timestamp = Google.Protobuf.WellKnownTypes.Timestamp;

namespace AutoGrpc
{
    /// <summary>
    /// 手写 DTO 与 protobuf 生成消息之间的双向映射器。
    ///
    /// 设计原因：protobuf 代码生成必须产出自己的消息类型，而用户希望业务代码里使用
    /// 自己手写的普通 C# 类。两者同名会冲突，因此生成的 proto 消息被放在独立的
    /// "&lt;根命名空间&gt;.Generated" 命名空间下，由本映射器在两者之间转换。
    ///
    /// 映射按属性名（忽略大小写）配对，支持：标量、string、枚举、嵌套消息、
    /// List/IEnumerable -> repeated、Dictionary -> map、可空值类型 -> google.protobuf.*Value 包装、
    /// DateTime/DateTimeOffset -> google.protobuf.Timestamp、byte[] -> bytes、
    /// Guid/decimal -> string。
    /// </summary>
    public static class DtoMapper
    {
        private static readonly Dictionary<string, Type> WrapperScalarTypes = new Dictionary<string, Type>
        {
            { "Int32Value", typeof(int) },
            { "Int64Value", typeof(long) },
            { "UInt32Value", typeof(uint) },
            { "UInt64Value", typeof(ulong) },
            { "BoolValue", typeof(bool) },
            { "FloatValue", typeof(float) },
            { "DoubleValue", typeof(double) },
            { "StringValue", typeof(string) },
        };

        /// <summary>把 DTO 转换为指定类型的 protobuf 消息。</summary>
        public static TMsg ToProto<TMsg>(object dto) where TMsg : class, IMessage, new()
        {
            var message = new TMsg();
            PopulateMessage(message, dto);
            return message;
        }

        /// <summary>把 DTO 的属性填入已有的 protobuf 消息。</summary>
        public static void PopulateMessage(object message, object? source)
        {
            if (message == null || source == null) return;
            var messageType = message.GetType();
            foreach (var sourceProperty in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!sourceProperty.CanRead) continue;
                var messageProperty = FindProperty(messageType, sourceProperty.Name);
                if (messageProperty == null) continue;

                var value = sourceProperty.GetValue(source);
                SetMessageValue(message, messageProperty, value);
            }
        }

        /// <summary>把 protobuf 消息转换为指定 DTO 类型的新实例。</summary>
        public static object? FromProto(object? message, Type dtoType)
        {
            if (message == null) return null;
            var dto = Activator.CreateInstance(dtoType);
            if (dto == null) return null;
            PopulateDto(dto, message);
            return dto;
        }

        /// <summary>把 protobuf 消息的属性填入已有 DTO 实例。</summary>
        public static void PopulateDto(object dto, object message)
        {
            if (dto == null || message == null) return;
            var messageType = message.GetType();
            foreach (var targetProperty in dto.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!targetProperty.CanWrite) continue;
                var sourceProperty = FindProperty(messageType, targetProperty.Name);
                if (sourceProperty == null) continue;

                var raw = sourceProperty.GetValue(message);
                var converted = ConvertFromProto(raw, targetProperty.PropertyType);
                if (converted == null && IsNonNullableValueType(targetProperty.PropertyType)) continue;
                targetProperty.SetValue(dto, converted);
            }
        }

        /// <summary>
        /// 从 protobuf 消息读取某个属性并转换为目标类型。用于多参数方法拆解 Request 包装消息。
        /// </summary>
        public static object? GetFieldAs(object? message, string propertyName, Type targetType)
        {
            if (message == null) return DefaultOf(targetType);
            var property = FindProperty(message.GetType(), propertyName);
            if (property == null) return DefaultOf(targetType);
            var raw = property.GetValue(message);
            return ConvertFromProto(raw, targetType) ?? DefaultOf(targetType);
        }

        /// <summary>
        /// 把单个 DTO 侧的值转换为 protobuf 侧所需的类型。用于给包装消息的字段逐个赋值。
        /// </summary>
        public static object? ToProtoValue(object? value, Type targetType)
        {
            if (value == null) return null;
            return ConvertToProto(value, targetType);
        }

        /// <summary>
        /// 按属性名给 protobuf 消息的字段赋值，内部自动完成 DTO 侧到 proto 侧的转换。
        /// 支持标量、可空包装、枚举、嵌套消息、repeated、map。
        /// </summary>
        public static void SetField(object message, string propertyName, object? value)
        {
            if (message == null) return;
            var property = FindProperty(message.GetType(), propertyName);
            if (property == null) return;
            SetMessageValue(message, property, value);
        }

        private static object? DefaultOf(Type type) =>
            IsNonNullableValueType(type) ? Activator.CreateInstance(type) : null;

        private static bool IsNonNullableValueType(Type type) =>
            type.IsValueType && Nullable.GetUnderlyingType(type) == null;

        private static PropertyInfo? FindProperty(Type type, string name)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property;
            }
            return null;
        }

        private static bool IsRepeated(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition().Name.StartsWith("RepeatedField", StringComparison.Ordinal);

        private static bool IsMap(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition().Name.StartsWith("MapField", StringComparison.Ordinal);

        private static void SetMessageValue(object message, PropertyInfo messageProperty, object? value)
        {
            var targetType = messageProperty.PropertyType;

            if (IsRepeated(targetType)) { FillRepeated(message, messageProperty, value); return; }
            if (IsMap(targetType)) { FillMap(message, messageProperty, value); return; }

            // 源为空：引用类型保持未设置（proto3 默认值），避免生成属性 setter 对 null 抛异常
            if (value == null) return;

            var converted = ConvertToProto(value, targetType);
            if (converted != null) messageProperty.SetValue(message, converted);
        }

        private static void FillRepeated(object message, PropertyInfo messageProperty, object? value)
        {
            var collection = messageProperty.GetValue(message);
            if (collection == null) return;

            var elementType = messageProperty.PropertyType.GetGenericArguments()[0];
            messageProperty.PropertyType.GetMethod("Clear", Type.EmptyTypes)?.Invoke(collection, null);
            if (value is not IEnumerable items) return;

            if (collection is IList list)
            {
                foreach (var item in items)
                {
                    if (item == null) continue;
                    list.Add(ConvertToProto(item, elementType));
                }
                return;
            }

            var addMethod = collection.GetType().GetMethod("Add", new[] { elementType });
            if (addMethod == null) return;
            foreach (var item in items)
            {
                if (item == null) continue;
                addMethod.Invoke(collection, new[] { ConvertToProto(item, elementType) });
            }
        }

        private static void FillMap(object message, PropertyInfo messageProperty, object? value)
        {
            var collection = messageProperty.GetValue(message);
            if (collection == null) return;

            var genericArgs = messageProperty.PropertyType.GetGenericArguments();
            var keyType = genericArgs[0];
            var valueType = genericArgs[1];

            var addMethod = messageProperty.PropertyType.GetMethod("Add", new[] { keyType, valueType });
            if (addMethod == null) return;
            messageProperty.PropertyType.GetMethod("Clear", Type.EmptyTypes)?.Invoke(collection, null);

            if (value is not IEnumerable entries) return;
            foreach (var entry in entries)
            {
                if (entry == null) continue;
                var entryType = entry.GetType();
                var key = entryType.GetProperty("Key")?.GetValue(entry);
                var itemValue = entryType.GetProperty("Value")?.GetValue(entry);
                if (key == null || itemValue == null) continue;
                addMethod.Invoke(collection, new[] { ConvertToProto(key, keyType), ConvertToProto(itemValue, valueType) });
            }
        }

        private static object? ConvertToProto(object value, Type targetType)
        {
            var underlying = Nullable.GetUnderlyingType(targetType);
            if (underlying != null) targetType = underlying;

            if (targetType.IsInstanceOfType(value)) return value;

            // 枚举：按整数编号映射
            if (targetType.IsEnum)
                return Enum.ToObject(targetType, Convert.ToInt32(value, CultureInfo.InvariantCulture));

            // 字符串相关
            if (targetType == typeof(string))
            {
                return value switch
                {
                    string s => s,
                    Guid g => g.ToString(),
                    decimal d => d.ToString(CultureInfo.InvariantCulture),
                    DateTime dt => dt.ToString("o", CultureInfo.InvariantCulture),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                };
            }

            // 时间
            if (targetType == typeof(Timestamp))
            {
                if (value is DateTime dt) return Timestamp.FromDateTime(AsUtc(dt));
                if (value is DateTimeOffset dto) return Timestamp.FromDateTimeOffset(dto);
            }

            // bytes
            if (targetType == typeof(ByteString) && value is byte[] bytes) return ByteString.CopyFrom(bytes);
            if (targetType == typeof(byte[]) && value is ByteString byteString) return byteString.ToByteArray();

            // well-known 包装类型
            if (WrapperScalarTypes.TryGetValue(targetType.Name, out var scalarType))
            {
                var wrapper = Activator.CreateInstance(targetType);
                if (wrapper == null) return null;
                var scalar = Convert.ChangeType(value, scalarType, CultureInfo.InvariantCulture);
                FindProperty(targetType, "Value")?.SetValue(wrapper, scalar);
                return wrapper;
            }

            // 嵌套消息
            if (typeof(IMessage).IsAssignableFrom(targetType))
            {
                var nested = Activator.CreateInstance(targetType);
                if (nested == null) return null;
                PopulateMessage(nested, value);
                return nested;
            }

            return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
        }

        private static object? ConvertFromProto(object? raw, Type targetType)
        {
            var underlying = Nullable.GetUnderlyingType(targetType);
            var effectiveType = underlying ?? targetType;

            if (raw == null) return IsNonNullableValueType(targetType) ? Activator.CreateInstance(targetType) : null;

            if (TryBuildCollection(raw, effectiveType, out var collection)) return collection;

            // well-known 包装类型 -> 标量
            if (raw is IMessage message && WrapperScalarTypes.ContainsKey(message.GetType().Name))
            {
                var inner = FindProperty(message.GetType(), "Value")?.GetValue(message);
                return ConvertFromProto(inner, effectiveType);
            }

            if (raw is Timestamp timestamp && (effectiveType == typeof(DateTime) || effectiveType == typeof(DateTimeOffset)))
            {
                return effectiveType == typeof(DateTimeOffset)
                    ? (object)timestamp.ToDateTimeOffset()
                    : timestamp.ToDateTime();
            }

            if (raw is ByteString bytes && effectiveType == typeof(byte[]))
                return bytes.ToByteArray();

            if (effectiveType.IsEnum)
                return Enum.ToObject(effectiveType, Convert.ToInt32(raw, CultureInfo.InvariantCulture));

            if (effectiveType == typeof(Guid) && raw is string guidText)
                return Guid.Parse(guidText);

            if (effectiveType == typeof(decimal) && raw is string decimalText)
                return decimal.Parse(decimalText, CultureInfo.InvariantCulture);

            if (effectiveType == typeof(DateTime) && raw is string dateText)
            {
                // proto3 里没有「未设置」的字符串，DateTime? 为 null 时序列化出来是空串，回读要还原成 null
                if (string.IsNullOrWhiteSpace(dateText))
                    return underlying != null ? null : (object)default(DateTime);
                return DateTime.Parse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }

            // 嵌套消息 -> DTO
            if (raw is IMessage nestedMessage && !typeof(IMessage).IsAssignableFrom(effectiveType))
                return FromProto(nestedMessage, effectiveType);

            if (effectiveType.IsInstanceOfType(raw)) return raw;

            return Convert.ChangeType(raw, effectiveType, CultureInfo.InvariantCulture);
        }

        private static bool TryBuildCollection(object raw, Type targetType, out object? result)
        {
            result = null;

            // 数组
            if (targetType.IsArray && targetType.GetElementType() is Type elementType)
            {
                if (raw is not IEnumerable arrayItems) return false;
                var items = new List<object?>();
                foreach (var item in arrayItems) items.Add(ConvertFromProto(item, elementType));
                var array = Array.CreateInstance(elementType, items.Count);
                for (var i = 0; i < items.Count; i++) array.SetValue(items[i], i);
                result = array;
                return true;
            }

            if (!targetType.IsGenericType) return false;
            var definition = targetType.GetGenericTypeDefinition();
            var args = targetType.GetGenericArguments();

            // Dictionary<K,V>
            if (definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>)
                || definition == typeof(IReadOnlyDictionary<,>))
            {
                if (raw is not IEnumerable entries) return false;
                var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args[0], args[1]));
                var addMethod = dictionary?.GetType().GetMethod("Add", args);
                if (dictionary == null || addMethod == null) return false;
                foreach (var entry in entries)
                {
                    if (entry == null) continue;
                    var entryType = entry.GetType();
                    var key = entryType.GetProperty("Key")?.GetValue(entry);
                    var value = entryType.GetProperty("Value")?.GetValue(entry);
                    addMethod.Invoke(dictionary, new[] { ConvertFromProto(key, args[0]), ConvertFromProto(value, args[1]) });
                }
                result = dictionary;
                return true;
            }

            // List<T> / IEnumerable<T> / ICollection<T> / IList<T> / IReadOnlyList<T>
            if (definition == typeof(List<>) || definition == typeof(IList<>) || definition == typeof(ICollection<>)
                || definition == typeof(IEnumerable<>) || definition == typeof(IReadOnlyList<>)
                || definition == typeof(IReadOnlyCollection<>))
            {
                if (raw is not IEnumerable items) return false;
                var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(args[0]));
                var addMethod = list?.GetType().GetMethod("Add", args);
                if (list == null || addMethod == null) return false;
                foreach (var item in items) addMethod.Invoke(list, new[] { ConvertFromProto(item, args[0]) });
                result = list;
                return true;
            }

            return false;
        }

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }
}
