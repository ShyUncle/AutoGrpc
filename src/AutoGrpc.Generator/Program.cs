using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AutoGrpc.Generator
{
    internal sealed class TypeRef
    {
        public string ProtoType = "";      // proto 侧写法：int32 / User / repeated User / google.protobuf.Timestamp
        public string CsType = "";         // proto 消息对应属性的 C# 类型（global:: 限定）
        public bool IsGeneratedMessage;    // 是否是本工具注册的用户消息
    }

    internal sealed class FieldModel
    {
        public string Name = "";
        public string ProtoType = "";
        public int Number;
    }

    internal sealed class MessageModel
    {
        public string Name = "";
        public List<FieldModel> Fields = new List<FieldModel>();
    }

    internal sealed class EnumModel
    {
        public string Name = "";
        public List<KeyValuePair<string, int>> Values = new List<KeyValuePair<string, int>>();
    }

    internal sealed class ParamModel
    {
        public string Name = "";
        public string CsType = "";              // 业务方法里的参数类型（global:: 限定）
        public string ProtoCsType = "";         // proto 消息里该字段的 C# 类型
        public string ProtoTypeName = "";       // proto 消息里该字段的 proto 写法
        public bool IsCancellationToken;
        public bool IsServerCallContext;
        public bool IsClientStream;
        public string ElementDtoCsType = "";
        public string ElementProtoCsType = "";
        public string ElementProtoTypeName = "";
    }

    internal sealed class MethodModel
    {
        public string Name = "";
        public string RpcName = "";
        public string Kind = "Unary";           // Unary / ClientStream / ServerStream / Duplex
        public List<ParamModel> BusinessParams = new List<ParamModel>();

        // 请求
        public string RequestKind = "Empty";    // Empty / Wkt / Wrapper / Dto / Stream
        public string RequestProtoCsType = "";
        public string RequestProtoName = "";
        public string RequestInnerCsType = "";
        public string RequestDtoCsType = "";
        public string RequestDtoProtoCsType = "";
        public string RequestElementProtoCsType = "";
        public string RequestElementProtoName = "";

        // 响应
        public string ResponseKind = "Empty";   // Empty / Wkt / Reply / Dto / Stream
        public string ResponseProtoCsType = "";
        public string ResponseProtoName = "";
        public string ResponseInnerCsType = "";
        public string ResponseDtoCsType = "";
        public string ResponseDtoProtoCsType = "";
        public string ResponseElementProtoCsType = "";
        public string ResponseElementProtoName = "";
        public string ResponseStreamDtoCsType = "";

        public string ValueCsType = "";         // 业务方法返回的“值”类型（剥掉 Task / IAsyncEnumerable）
        public string ReturnShape = "";         // Task / TaskOfT / Other
    }

    internal sealed class ServiceModel
    {
        public string ClassName = "";
        public string ServiceName = "";
        public string Namespace = "";
        public List<MethodModel> Methods = new List<MethodModel>();
    }

    internal static class Program
    {
        private static readonly Dictionary<string, (string Proto, string Cs)> Scalars =
            new Dictionary<string, (string, string)>
            {
                ["Int32"] = ("int32", "int"),
                ["Int64"] = ("int64", "long"),
                ["Int16"] = ("int32", "int"),
                ["SByte"] = ("int32", "int"),
                ["Byte"] = ("int32", "int"),
                ["UInt32"] = ("uint32", "uint"),
                ["UInt64"] = ("uint64", "ulong"),
                ["UInt16"] = ("uint32", "uint"),
                ["Single"] = ("float", "float"),
                ["Double"] = ("double", "double"),
                ["Boolean"] = ("bool", "bool"),
                ["String"] = ("string", "string"),
                ["Char"] = ("string", "string"),
            };

        // 只有带 Value 属性的包装类型才适合做“单标量参数/返回值”的承载者
        private static readonly Dictionary<string, (string Proto, string WktCs, string InnerCs)> WktWrappers =
            new Dictionary<string, (string, string, string)>
            {
                ["int"] = ("google.protobuf.Int32Value", "global::Google.Protobuf.WellKnownTypes.Int32Value", "int"),
                ["long"] = ("google.protobuf.Int64Value", "global::Google.Protobuf.WellKnownTypes.Int64Value", "long"),
                ["uint"] = ("google.protobuf.UInt32Value", "global::Google.Protobuf.WellKnownTypes.UInt32Value", "uint"),
                ["ulong"] = ("google.protobuf.UInt64Value", "global::Google.Protobuf.WellKnownTypes.UInt64Value", "ulong"),
                ["bool"] = ("google.protobuf.BoolValue", "global::Google.Protobuf.WellKnownTypes.BoolValue", "bool"),
                ["float"] = ("google.protobuf.FloatValue", "global::Google.Protobuf.WellKnownTypes.FloatValue", "float"),
                ["double"] = ("google.protobuf.DoubleValue", "global::Google.Protobuf.WellKnownTypes.DoubleValue", "double"),
                ["string"] = ("google.protobuf.StringValue", "global::Google.Protobuf.WellKnownTypes.StringValue", "string"),
                ["byte[]"] = ("google.protobuf.BytesValue", "global::Google.Protobuf.WellKnownTypes.BytesValue", "global::Google.Protobuf.ByteString"),
            };

        // 包装类型名 -> proto 名（用于判断单个参数是否可以用 google.protobuf.*Value 承载）
        private static readonly Dictionary<string, string> NullableWkt =
            new Dictionary<string, string>
            {
                ["Int32"] = "google.protobuf.Int32Value",
                ["Int64"] = "google.protobuf.Int64Value",
                ["UInt32"] = "google.protobuf.UInt32Value",
                ["UInt64"] = "google.protobuf.UInt64Value",
                ["Boolean"] = "google.protobuf.BoolValue",
                ["Single"] = "google.protobuf.FloatValue",
                ["Double"] = "google.protobuf.DoubleValue",
                ["DateTime"] = "google.protobuf.Timestamp",
                ["DateTimeOffset"] = "google.protobuf.Timestamp",
            };

        private static readonly HashSet<string> UnsupportedTypes = new HashSet<string>
        {
            "Stream", "IFormFile", "IFormFileCollection", "HttpContext", "HttpRequest", "HttpResponse",
            "IServiceProvider", "IWebHostEnvironment", "CancellationTokenSource",
        };

        private sealed class Generator
        {
            private readonly string _sourceDir;
            private readonly string _outputDir;
            private readonly string _rootNamespace;
            private readonly string _mode;
            private readonly string _generatedNamespace;
            private readonly string _package;

            private readonly Dictionary<string, MessageModel> _messages = new Dictionary<string, MessageModel>();
            private readonly Dictionary<string, EnumModel> _enums = new Dictionary<string, EnumModel>();
            private readonly HashSet<string> _registered = new HashSet<string>();
            private readonly HashSet<string> _imports = new HashSet<string>();
            private readonly List<string> _warnings = new List<string>();
            private readonly List<ServiceModel> _services = new List<ServiceModel>();

            public Generator(string sourceDir, string outputDir, string rootNamespace, string mode)
            {
                _sourceDir = sourceDir;
                _outputDir = outputDir;
                _rootNamespace = string.IsNullOrWhiteSpace(rootNamespace) ? "AutoGrpc" : rootNamespace;
                _mode = string.IsNullOrWhiteSpace(mode) ? "Both" : mode;
                _generatedNamespace = _rootNamespace + ".Generated";
                _package = SanitizePackage(_rootNamespace);
            }

            private bool IncludeProto => !_mode.Equals("None", StringComparison.OrdinalIgnoreCase);
            private bool IncludeServerBinding => IsMode("Both") || IsMode("Server") || IsMode("Auto");
            private bool IncludeClient => IsMode("Both") || IsMode("Client") || IsMode("Auto");

            private bool IsMode(string value) => _mode.Equals(value, StringComparison.OrdinalIgnoreCase);

            public int Run()
            {
                var compilation = BuildCompilation();

                var serviceTypes = new List<INamedTypeSymbol>();
                foreach (var tree in compilation.SyntaxTrees)
                {
                    var model = compilation.GetSemanticModel(tree);
                    foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                    {
                        var symbol = model.GetDeclaredSymbol(declaration) as INamedTypeSymbol;
                        if (symbol == null) continue;
                        if (HasAttribute(symbol, "GrpcServiceAttribute")) serviceTypes.Add(symbol);
                    }
                }

                foreach (var symbol in serviceTypes.Distinct(SymbolEqualityComparer.Default).OfType<INamedTypeSymbol>())
                {
                    var model = BuildService(symbol);
                    if (model != null) _services.Add(model);
                }

                Directory.CreateDirectory(_outputDir);
                Directory.CreateDirectory(Path.Combine(_outputDir, "Protos"));

                if (IncludeProto)
                {
                    File.WriteAllText(Path.Combine(_outputDir, "Protos", "autogrpc.proto"), GenerateProto());
                }

                if (IncludeServerBinding)
                {
                    foreach (var service in _services)
                    {
                        File.WriteAllText(
                            Path.Combine(_outputDir, service.ServiceName + "GrpcImpl.g.cs"),
                            GenerateBinding(service));
                    }
                }

                if (IncludeClient)
                {
                    foreach (var service in _services)
                    {
                        File.WriteAllText(
                            Path.Combine(_outputDir, service.ServiceName + "Client.g.cs"),
                            GenerateClient(service));
                    }
                }

                foreach (var warning in _warnings)
                {
                    Console.WriteLine("AutoGrpc warning: " + warning);
                }

                Console.WriteLine("AutoGrpc: mode=" + _mode + ", services=" + _services.Count
                                  + ", messages=" + _messages.Count + ", enums=" + _enums.Count);
                return 0;
            }

            // ---------------- 语义分析 ----------------

            private CSharpCompilation BuildCompilation()
            {
                var trees = new List<SyntaxTree>();
                foreach (var file in EnumerateSourceFiles(_sourceDir))
                {
                    trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file));
                }

                var references = new List<MetadataReference>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.IsDynamic) continue;
                    string location;
                    try { location = assembly.Location; }
                    catch { continue; }
                    if (string.IsNullOrEmpty(location) || !File.Exists(location)) continue;
                    if (!seen.Add(location)) continue;
                    try { references.Add(MetadataReference.CreateFromFile(location)); }
                    catch { /* 忽略无法读取的程序集 */ }
                }

                var abstractions = typeof(global::AutoGrpc.GrpcServiceAttribute).Assembly;
                if (!string.IsNullOrEmpty(abstractions.Location) && File.Exists(abstractions.Location) && seen.Add(abstractions.Location))
                {
                    references.Add(MetadataReference.CreateFromFile(abstractions.Location));
                }

                return CSharpCompilation.Create(
                    "AutoGrpc.Analysis",
                    trees,
                    references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            }

            private static IEnumerable<string> EnumerateSourceFiles(string root)
            {
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    string[] files;
                    try { files = Directory.GetFiles(current, "*.cs"); }
                    catch { files = Array.Empty<string>(); }

                    foreach (var file in files)
                    {
                        var directory = Path.GetDirectoryName(file) ?? "";
                        var name = Path.GetFileName(directory);
                        if (name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)) continue;
                        yield return file;
                    }

                    string[] directories;
                    try { directories = Directory.GetDirectories(current); }
                    catch { directories = Array.Empty<string>(); }
                    foreach (var directory in directories)
                    {
                        var name = Path.GetFileName(directory);
                        if (name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)) continue;
                        stack.Push(directory);
                    }
                }
            }

            private static bool HasAttribute(ISymbol symbol, string attributeName)
            {
                foreach (var attribute in symbol.GetAttributes())
                {
                    if (attribute.AttributeClass?.Name == attributeName) return true;
                }
                return false;
            }

            private static string? GetAttributeStringArgument(ISymbol symbol, string attributeName, string propertyName)
            {
                foreach (var attribute in symbol.GetAttributes())
                {
                    if (attribute.AttributeClass?.Name != attributeName) continue;
                    foreach (var argument in attribute.NamedArguments)
                    {
                        if (argument.Key == propertyName && argument.Value.Value is string value) return value;
                    }
                }
                return null;
            }

            private ServiceModel? BuildService(INamedTypeSymbol symbol)
            {
                var serviceName = GetAttributeStringArgument(symbol, "GrpcServiceAttribute", "ServiceName");
                if (string.IsNullOrWhiteSpace(serviceName))
                {
                    serviceName = symbol.Name;
                    if (serviceName!.Length > 1 && serviceName[0] == 'I' && char.IsUpper(serviceName[1]))
                    {
                        serviceName = serviceName.Substring(1);
                    }
                }

                var model = new ServiceModel
                {
                    ClassName = symbol.Name,
                    ServiceName = serviceName!,
                    Namespace = symbol.ContainingNamespace == null || symbol.ContainingNamespace.IsGlobalNamespace
                        ? _rootNamespace
                        : symbol.ContainingNamespace.ToDisplayString(),
                };

                var members = new List<IMethodSymbol>();
                members.AddRange(symbol.GetMembers().OfType<IMethodSymbol>());
                foreach (var @interface in symbol.AllInterfaces)
                {
                    members.AddRange(@interface.GetMembers().OfType<IMethodSymbol>());
                }

                var usedRpcNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var method in members.Distinct(SymbolEqualityComparer.Default).OfType<IMethodSymbol>())
                {
                    if (method.MethodKind != MethodKind.Ordinary) continue;
                    if (method.IsStatic) continue;
                    if (method.DeclaredAccessibility != Accessibility.Public) continue;
                    if (HasAttribute(method, "GrpcIgnoreAttribute")) continue;

                    var methodModel = BuildMethod(method);
                    if (methodModel == null) continue;
                    if (!usedRpcNames.Add(methodModel.RpcName))
                    {
                        _warnings.Add($"服务 {serviceName} 中 RPC 名 {methodModel.RpcName} 重复，已跳过后出现的方法。");
                        continue;
                    }
                    model.Methods.Add(methodModel);
                }

                return model;
            }

            private MethodModel? BuildMethod(IMethodSymbol method)
            {
                var model = new MethodModel { Name = method.Name };
                model.RpcName = model.Name.EndsWith("Async", StringComparison.Ordinal)
                    ? model.Name.Substring(0, model.Name.Length - 5)
                    : model.Name;

                var businessParams = new List<ParamModel>();
                var hasClientStream = false;

                foreach (var parameter in method.Parameters)
                {
                    var paramType = parameter.Type;

                    if (paramType.Name == "CancellationToken")
                    {
                        businessParams.Add(new ParamModel { Name = parameter.Name, IsCancellationToken = true });
                        continue;
                    }

                    if (paramType.Name == "ServerCallContext")
                    {
                        businessParams.Add(new ParamModel { Name = parameter.Name, IsServerCallContext = true });
                        continue;
                    }

                    if (UnsupportedTypes.Contains(paramType.Name))
                    {
                        _warnings.Add($"方法 {method.ContainingType.Name}.{method.Name} 的参数 {parameter.Name} 类型 {paramType.Name} 不受支持，已跳过该方法。");
                        return null;
                    }

                    if (IsAsyncEnumerable(paramType, out var elementType) && elementType != null)
                    {
                        hasClientStream = true;
                        var elementRef = Resolve(elementType);
                        businessParams.Add(new ParamModel
                        {
                            Name = parameter.Name,
                            IsClientStream = true,
                            ElementDtoCsType = Fqn(elementType),
                            ElementProtoCsType = elementRef.CsType,
                            ElementProtoTypeName = elementRef.ProtoType,
                        });
                        continue;
                    }

                    var reference = Resolve(paramType);
                    businessParams.Add(new ParamModel
                    {
                        Name = parameter.Name,
                        CsType = Fqn(paramType),
                        ProtoCsType = reference.CsType,
                        ProtoTypeName = reference.ProtoType,
                    });
                }

                model.BusinessParams = businessParams;

                var normalCount = businessParams.Count(p => !p.IsCancellationToken && !p.IsServerCallContext && !p.IsClientStream);
                if (hasClientStream && normalCount > 0)
                {
                    _warnings.Add($"方法 {method.ContainingType.Name}.{method.Name} 同时包含流式参数与普通参数，暂不支持，已跳过。");
                    return null;
                }

                // 返回类型
                var returnType = method.ReturnType;
                ITypeSymbol? valueType;
                if (IsTaskLike(returnType, out var taskValue))
                {
                    model.ReturnShape = taskValue == null ? "Task" : "TaskOfT";
                    valueType = taskValue;
                }
                else
                {
                    model.ReturnShape = "Other";
                    valueType = returnType;
                }

                var returnsAsyncEnumerable = false;
                if (valueType != null && IsAsyncEnumerable(valueType, out var streamElement) && streamElement != null)
                {
                    returnsAsyncEnumerable = true;
                    valueType = streamElement;
                }

                if (hasClientStream && returnsAsyncEnumerable) model.Kind = "Duplex";
                else if (hasClientStream) model.Kind = "ClientStream";
                else if (returnsAsyncEnumerable) model.Kind = "ServerStream";
                else model.Kind = "Unary";

                model.ValueCsType = valueType == null ? "void" : Fqn(valueType);

                ConfigureRequest(model, hasClientStream);
                ConfigureResponse(model, returnsAsyncEnumerable, valueType);

                return model;
            }

            private void ConfigureRequest(MethodModel model, bool hasClientStream)
            {
                if (hasClientStream)
                {
                    var streamParam = model.BusinessParams.First(p => p.IsClientStream);
                    model.RequestKind = "Stream";
                    model.RequestElementProtoCsType = streamParam.ElementProtoCsType;
                    model.RequestElementProtoName = streamParam.ElementProtoTypeName;
                    return;
                }

                var normal = model.BusinessParams.Where(p => !p.IsCancellationToken && !p.IsServerCallContext).ToList();
                if (normal.Count == 0)
                {
                    model.RequestKind = "Empty";
                    model.RequestProtoCsType = "global::Google.Protobuf.WellKnownTypes.Empty";
                    model.RequestProtoName = "google.protobuf.Empty";
                    _imports.Add("google/protobuf/empty.proto");
                    return;
                }

                if (normal.Count == 1)
                {
                    var single = normal[0];

                    // 单个 DTO：直接用它对应的消息，最贴近原生 proto 风格
                    if (single.ProtoCsType.StartsWith("global::" + _generatedNamespace + ".", StringComparison.Ordinal)
                        && !single.ProtoCsType.Contains("Google.Protobuf"))
                    {
                        model.RequestKind = "Dto";
                        model.RequestDtoCsType = single.CsType;
                        model.RequestDtoProtoCsType = single.ProtoCsType;
                        model.RequestProtoCsType = single.ProtoCsType;
                        model.RequestProtoName = single.ProtoTypeName;
                        return;
                    }

                    // 单个标量：用 google.protobuf.*Value 包装
                    var wrapper = LookupWrapper(single.CsType);
                    if (wrapper.HasValue)
                    {
                        model.RequestKind = "Wkt";
                        model.RequestProtoCsType = wrapper.Value.WktCs;
                        model.RequestProtoName = wrapper.Value.Proto;
                        model.RequestInnerCsType = wrapper.Value.InnerCs;
                        _imports.Add("google/protobuf/wrappers.proto");
                        return;
                    }

                    // 其它单值（枚举、时间、Guid、decimal 等）：生成带 value 字段的包装消息
                    var singleName = model.RpcName + "Request";
                    RegisterSyntheticMessage(singleName, new[]
                    {
                        new FieldModel { Name = "value", ProtoType = single.ProtoTypeName, Number = 1 },
                    });
                    model.RequestKind = "Wrapper";
                    model.RequestProtoCsType = "global::" + _generatedNamespace + "." + singleName;
                    model.RequestProtoName = singleName;
                    model.RequestInnerCsType = single.ProtoCsType;
                    return;
                }

                var requestName = model.RpcName + "Request";
                var fields = new List<FieldModel>();
                var number = 1;
                foreach (var parameter in normal)
                {
                    fields.Add(new FieldModel
                    {
                        Name = LowerFirst(parameter.Name),
                        ProtoType = parameter.ProtoTypeName,
                        Number = number++,
                    });
                }
                RegisterSyntheticMessage(requestName, fields);
                model.RequestKind = "Wrapper";
                model.RequestProtoCsType = "global::" + _generatedNamespace + "." + requestName;
                model.RequestProtoName = requestName;
            }

            private void ConfigureResponse(MethodModel model, bool returnsAsyncEnumerable, ITypeSymbol? valueType)
            {
                if (returnsAsyncEnumerable && valueType != null)
                {
                    var elementRef = Resolve(valueType);
                    model.ResponseKind = "Stream";
                    model.ResponseElementProtoCsType = elementRef.CsType;
                    model.ResponseElementProtoName = elementRef.ProtoType;
                    model.ResponseStreamDtoCsType = Fqn(valueType);
                    return;
                }

                if (valueType == null)
                {
                    model.ResponseKind = "Empty";
                    model.ResponseProtoCsType = "global::Google.Protobuf.WellKnownTypes.Empty";
                    model.ResponseProtoName = "google.protobuf.Empty";
                    _imports.Add("google/protobuf/empty.proto");
                    return;
                }

                var reference = Resolve(valueType);
                if (reference.IsGeneratedMessage)
                {
                    model.ResponseKind = "Dto";
                    model.ResponseDtoCsType = Fqn(valueType);
                    model.ResponseDtoProtoCsType = reference.CsType;
                    model.ResponseProtoCsType = reference.CsType;
                    model.ResponseProtoName = reference.ProtoType;
                    return;
                }

                var wrapper = LookupWrapper(Fqn(valueType));
                if (wrapper.HasValue)
                {
                    model.ResponseKind = "Wkt";
                    model.ResponseProtoCsType = wrapper.Value.WktCs;
                    model.ResponseProtoName = wrapper.Value.Proto;
                    model.ResponseInnerCsType = wrapper.Value.InnerCs;
                    _imports.Add("google/protobuf/wrappers.proto");
                    return;
                }

                var replyName = model.RpcName + "Reply";
                RegisterSyntheticMessage(replyName, new[]
                {
                    new FieldModel { Name = "value", ProtoType = reference.ProtoType, Number = 1 },
                });
                model.ResponseKind = "Reply";
                model.ResponseProtoCsType = "global::" + _generatedNamespace + "." + replyName;
                model.ResponseProtoName = replyName;
                model.ResponseInnerCsType = reference.CsType;
            }

            private static (string Proto, string WktCs, string InnerCs)? LookupWrapper(string csTypeFqn)
            {
                var value = csTypeFqn.Replace("global::", "");
                if (value.EndsWith("?", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1);
                var plain = value.Contains(".") ? value.Substring(value.LastIndexOf('.') + 1) : value;
                if (plain == "Byte" && value.EndsWith("[]", StringComparison.Ordinal)) plain = "byte[]";
                if (value.EndsWith("[]", StringComparison.Ordinal) && value.EndsWith("Byte[]", StringComparison.Ordinal)) plain = "byte[]";

                if (WktWrappers.TryGetValue(plain, out var wrapper)) return wrapper;
                return null;
            }

            private void RegisterSyntheticMessage(string name, IEnumerable<FieldModel> fields)
            {
                if (_messages.ContainsKey(name)) return;
                _messages[name] = new MessageModel { Name = name, Fields = fields.ToList() };
            }

            private static string LowerFirst(string value) =>
                string.IsNullOrEmpty(value) ? value : char.ToLowerInvariant(value[0]) + value.Substring(1);

            private static string Capitalize(string value) =>
                string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

            private static string Fqn(ITypeSymbol type)
            {
                if (type is INamedTypeSymbol nullable && nullable.ConstructedFrom?.SpecialType == SpecialType.System_Nullable_T)
                {
                    return Fqn(nullable.TypeArguments[0]) + "?";
                }

                if (type.SpecialType != SpecialType.None)
                {
                    switch (type.SpecialType)
                    {
                        case SpecialType.System_Int32: return "int";
                        case SpecialType.System_Int64: return "long";
                        case SpecialType.System_UInt32: return "uint";
                        case SpecialType.System_UInt64: return "ulong";
                        case SpecialType.System_Int16: return "short";
                        case SpecialType.System_UInt16: return "ushort";
                        case SpecialType.System_Byte: return "byte";
                        case SpecialType.System_SByte: return "sbyte";
                        case SpecialType.System_Boolean: return "bool";
                        case SpecialType.System_Single: return "float";
                        case SpecialType.System_Double: return "double";
                        case SpecialType.System_String: return "string";
                        case SpecialType.System_Char: return "char";
                        case SpecialType.System_Decimal: return "decimal";
                        case SpecialType.System_DateTime: return "global::System.DateTime";
                        case SpecialType.System_Void: return "void";
                    }
                }

                if (type is IArrayTypeSymbol array && array.ElementType.SpecialType == SpecialType.System_Byte)
                    return "byte[]";

                var prefix = type.ContainingNamespace == null || type.ContainingNamespace.IsGlobalNamespace
                    ? "global::"
                    : "global::" + type.ContainingNamespace.ToDisplayString() + ".";
                return prefix + type.Name;
            }

            private static bool IsTaskLike(ITypeSymbol type, out ITypeSymbol? value)
            {
                value = null;
                if (type.Name != "Task" && type.Name != "ValueTask") return false;
                if (type is INamedTypeSymbol named && named.IsGenericType) value = named.TypeArguments[0];
                return true;
            }

            private static bool IsAsyncEnumerable(ITypeSymbol type, out ITypeSymbol? element)
            {
                element = null;
                if (type.Name != "IAsyncEnumerable") return false;
                if (type is INamedTypeSymbol named && named.IsGenericType) element = named.TypeArguments[0];
                return element != null;
            }

            private TypeRef Resolve(ITypeSymbol type)
            {
                var reference = new TypeRef();

                // 可空值类型
                if (type is INamedTypeSymbol nullable && nullable.ConstructedFrom?.SpecialType == SpecialType.System_Nullable_T)
                {
                    var inner = nullable.TypeArguments[0];
                    var innerKey = inner.SpecialType.ToString().Replace("System_", "");
                    if (NullableWkt.TryGetValue(innerKey, out var wkt))
                    {
                        if (wkt == "google.protobuf.Timestamp")
                        {
                            _imports.Add("google/protobuf/timestamp.proto");
                            reference.ProtoType = wkt;
                            reference.CsType = "global::Google.Protobuf.WellKnownTypes.Timestamp";
                        }
                        else
                        {
                            _imports.Add("google/protobuf/wrappers.proto");
                            reference.ProtoType = wkt;
                            reference.CsType = "global::Google.Protobuf.WellKnownTypes." + wkt.Substring("google.protobuf.".Length);
                        }
                        return reference;
                    }
                    var innerRef = Resolve(inner);
                    reference.ProtoType = innerRef.ProtoType;
                    reference.CsType = innerRef.CsType;
                    reference.IsGeneratedMessage = innerRef.IsGeneratedMessage;
                    return reference;
                }

                if (type.SpecialType != SpecialType.None)
                {
                    var key = type.SpecialType.ToString().Replace("System_", "");
                    if (Scalars.TryGetValue(key, out var scalar))
                    {
                        reference.ProtoType = scalar.Proto;
                        reference.CsType = scalar.Cs;
                        return reference;
                    }
                    if (key == "DateTime")
                    {
                        _imports.Add("google/protobuf/timestamp.proto");
                        reference.ProtoType = "google.protobuf.Timestamp";
                        reference.CsType = "global::Google.Protobuf.WellKnownTypes.Timestamp";
                        return reference;
                    }
                    if (key == "Decimal")
                    {
                        reference.ProtoType = "string";
                        reference.CsType = "string";
                        return reference;
                    }
                    if (key == "Object")
                    {
                        _warnings.Add("存在 object 类型的成员，已按 string 处理。");
                        reference.ProtoType = "string";
                        reference.CsType = "string";
                        return reference;
                    }
                }

                if (type is IArrayTypeSymbol array && array.ElementType.SpecialType == SpecialType.System_Byte)
                {
                    reference.ProtoType = "bytes";
                    reference.CsType = "global::Google.Protobuf.ByteString";
                    return reference;
                }

                if (type is INamedTypeSymbol namedType)
                {
                    if (namedType.Name == "Guid")
                    {
                        reference.ProtoType = "string";
                        reference.CsType = "string";
                        return reference;
                    }

                    if (namedType.Name == "DateTimeOffset")
                    {
                        _imports.Add("google/protobuf/timestamp.proto");
                        reference.ProtoType = "google.protobuf.Timestamp";
                        reference.CsType = "global::Google.Protobuf.WellKnownTypes.Timestamp";
                        return reference;
                    }

                    if (IsCollection(namedType.Name))
                    {
                        var elementRef = Resolve(namedType.TypeArguments[0]);
                        reference.ProtoType = "repeated " + elementRef.ProtoType;
                        reference.CsType = "global::Google.Protobuf.Collections.RepeatedField<" + elementRef.CsType + ">";
                        return reference;
                    }

                    if (IsDictionary(namedType.Name))
                    {
                        var keyRef = Resolve(namedType.TypeArguments[0]);
                        var valueRef = Resolve(namedType.TypeArguments[1]);
                        reference.ProtoType = "map<" + keyRef.ProtoType + ", " + valueRef.ProtoType + ">";
                        reference.CsType = "global::Google.Protobuf.Collections.MapField<" + keyRef.CsType + ", " + valueRef.CsType + ">";
                        return reference;
                    }

                    if (namedType.TypeKind == TypeKind.Enum)
                    {
                        RegisterEnum(namedType);
                        reference.ProtoType = namedType.Name;
                        reference.CsType = "global::" + _generatedNamespace + "." + namedType.Name;
                        return reference;
                    }

                    if (namedType.TypeKind == TypeKind.Class || namedType.TypeKind == TypeKind.Struct)
                    {
                        RegisterMessage(namedType);
                        reference.ProtoType = namedType.Name;
                        reference.CsType = "global::" + _generatedNamespace + "." + namedType.Name;
                        reference.IsGeneratedMessage = true;
                        return reference;
                    }
                }

                reference.ProtoType = "string";
                reference.CsType = "string";
                return reference;
            }

            private static bool IsCollection(string name) =>
                name == "List" || name == "IList" || name == "ICollection" || name == "IEnumerable"
                || name == "IReadOnlyList" || name == "IReadOnlyCollection";

            private static bool IsDictionary(string name) =>
                name == "Dictionary" || name == "IDictionary" || name == "IReadOnlyDictionary";

            private void RegisterEnum(INamedTypeSymbol type)
            {
                var name = type.Name;
                if (!_registered.Add("e:" + name)) return;

                var model = new EnumModel { Name = name };
                foreach (var member in type.GetMembers().OfType<IFieldSymbol>())
                {
                    if (!member.HasConstantValue || member.IsImplicitlyDeclared) continue;
                    if (member.ConstantValue is int value)
                    {
                        model.Values.Add(new KeyValuePair<string, int>(member.Name, value));
                    }
                }

                if (!model.Values.Any(v => v.Value == 0))
                {
                    model.Values.Insert(0, new KeyValuePair<string, int>(name + "_UNSPECIFIED", 0));
                }

                _enums[name] = model;
            }

            private void RegisterMessage(INamedTypeSymbol type)
            {
                var name = type.Name;
                if (!_registered.Add("m:" + name)) return;

                var model = new MessageModel { Name = name };
                var number = 1;
                foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
                {
                    if (property.IsStatic) continue;
                    if (property.DeclaredAccessibility != Accessibility.Public) continue;
                    if (property.GetMethod == null) continue;
                    if (property.Type.SpecialType == SpecialType.System_Object) continue;
                    if (HasAttribute(property, "GrpcIgnoreFieldAttribute")) continue;

                    var explicitNumber = GetExplicitNumber(property);
                    var fieldNumber = explicitNumber ?? number;
                    number = Math.Max(number, fieldNumber) + 1;

                    var reference = Resolve(property.Type);
                    model.Fields.Add(new FieldModel
                    {
                        Name = LowerFirst(property.Name),
                        ProtoType = reference.ProtoType,
                        Number = fieldNumber,
                    });
                }

                _messages[name] = model;
            }

            private static int? GetExplicitNumber(IPropertySymbol property)
            {
                foreach (var attribute in property.GetAttributes())
                {
                    var attributeName = attribute.AttributeClass?.Name;
                    if (attributeName != "GrpcFieldAttribute" && attributeName != "ProtoMemberAttribute") continue;
                    if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is int value) return value;
                }
                return null;
            }

            // ---------------- proto ----------------

            private string GenerateProto()
            {
                var builder = new StringBuilder();
                builder.AppendLine("syntax = \"proto3\";");
                builder.AppendLine();
                builder.AppendLine("option csharp_namespace = \"" + _generatedNamespace + "\";");
                builder.AppendLine("package " + _package + ";");
                builder.AppendLine();

                foreach (var import in _imports.OrderBy(i => i, StringComparer.Ordinal))
                {
                    builder.AppendLine("import \"" + import + "\";");
                }
                if (_imports.Count > 0) builder.AppendLine();

                foreach (var enumModel in _enums.Values.OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    builder.AppendLine("enum " + enumModel.Name + " {");
                    var hasAlias = enumModel.Values.GroupBy(v => v.Value).Any(g => g.Count() > 1);
                    if (hasAlias) builder.AppendLine("  option allow_alias = true;");
                    foreach (var value in enumModel.Values)
                    {
                        builder.AppendLine("  " + enumModel.Name + "_" + value.Key + " = " + value.Value + ";");
                    }
                    builder.AppendLine("}");
                    builder.AppendLine();
                }

                foreach (var message in _messages.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    builder.AppendLine("message " + message.Name + " {");
                    foreach (var field in message.Fields.OrderBy(f => f.Number))
                    {
                        builder.AppendLine("  " + field.ProtoType + " " + field.Name + " = " + field.Number + ";");
                    }
                    builder.AppendLine("}");
                    builder.AppendLine();
                }

                foreach (var service in _services)
                {
                    builder.AppendLine("service " + service.ServiceName + " {");
                    foreach (var method in service.Methods)
                    {
                        builder.AppendLine("  rpc " + method.RpcName + " (" + RequestProtoText(method) + ") returns (" + ResponseProtoText(method) + ");");
                    }
                    builder.AppendLine("}");
                    builder.AppendLine();
                }

                return builder.ToString();
            }

            private static string RequestProtoText(MethodModel method)
            {
                switch (method.RequestKind)
                {
                    case "Stream": return "stream " + method.RequestElementProtoName;
                    default: return method.RequestProtoName;
                }
            }

            private static string ResponseProtoText(MethodModel method)
            {
                switch (method.ResponseKind)
                {
                    case "Stream": return "stream " + method.ResponseElementProtoName;
                    default: return method.ResponseProtoName;
                }
            }

            private static string TaskOf(string type) => "global::System.Threading.Tasks.Task<" + type + ">";

            private static string SanitizePackage(string value)
            {
                var builder = new StringBuilder();
                foreach (var ch in value)
                {
                    builder.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_');
                }
                return builder.ToString();
            }

            // ---------------- 服务端绑定 ----------------

            private string GenerateBinding(ServiceModel service)
            {
                var builder = new StringBuilder();
                builder.AppendLine("// <auto-generated />");
                builder.AppendLine("#nullable enable");
                builder.AppendLine("using System;");
                builder.AppendLine("using System.Collections.Generic;");
                builder.AppendLine("using System.Linq;");
                builder.AppendLine("using System.Reflection;");
                builder.AppendLine("using System.Runtime.CompilerServices;");
                builder.AppendLine("using System.Threading;");
                builder.AppendLine("using System.Threading.Tasks;");
                builder.AppendLine("using Google.Protobuf;");
                builder.AppendLine("using Grpc.Core;");
                builder.AppendLine();
                builder.AppendLine("namespace " + service.Namespace);
                builder.AppendLine("{");
                builder.AppendLine("    /// <summary>AutoGrpc 生成的服务端绑定：把 gRPC 调用转发到你写的业务方法。</summary>");
                builder.AppendLine("    public sealed class " + service.ServiceName + "GrpcImpl : " + BaseTypeName(service));
                builder.AppendLine("    {");
                builder.AppendLine("        private readonly IServiceProvider _serviceProvider;");
                builder.AppendLine("        private readonly global::AutoGrpc.AutoGrpcOptions _options;");
                builder.AppendLine();
                builder.AppendLine("        public " + service.ServiceName + "GrpcImpl(IServiceProvider serviceProvider, global::AutoGrpc.AutoGrpcOptions options)");
                builder.AppendLine("        {");
                builder.AppendLine("            _serviceProvider = serviceProvider;");
                builder.AppendLine("            _options = options;");
                builder.AppendLine("        }");
                builder.AppendLine();

                foreach (var method in service.Methods)
                {
                    EmitBindingMethod(builder, service, method);
                }

                EmitBindingHelpers(builder);
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString();
            }

            private string BaseTypeName(ServiceModel service) =>
                "global::" + _generatedNamespace + "." + service.ServiceName + "." + service.ServiceName + "Base";

            private string ServiceInterfaceCsType(ServiceModel service) =>
                "global::" + service.Namespace + "." + service.ClassName;

            private void EmitBindingMethod(StringBuilder builder, ServiceModel service, MethodModel method)
            {
                var returnType = method.Kind == "ServerStream" || method.Kind == "Duplex"
                    ? "global::System.Threading.Tasks.Task"
                    : TaskOf(method.ResponseProtoCsType);

                var parameters = new List<string>();
                switch (method.Kind)
                {
                    case "Unary":
                        parameters.Add(method.RequestProtoCsType + " request");
                        parameters.Add("ServerCallContext context");
                        break;
                    case "ClientStream":
                        parameters.Add("IAsyncStreamReader<" + method.RequestElementProtoCsType + "> requestStream");
                        parameters.Add("ServerCallContext context");
                        break;
                    case "ServerStream":
                        parameters.Add(method.RequestProtoCsType + " request");
                        parameters.Add("IServerStreamWriter<" + method.ResponseElementProtoCsType + "> responseStream");
                        parameters.Add("ServerCallContext context");
                        break;
                    default:
                        parameters.Add("IAsyncStreamReader<" + method.RequestElementProtoCsType + "> requestStream");
                        parameters.Add("IServerStreamWriter<" + method.ResponseElementProtoCsType + "> responseStream");
                        parameters.Add("ServerCallContext context");
                        break;
                }

                var serviceInterface = ServiceInterfaceCsType(service);

                builder.AppendLine("        public override async " + returnType + " " + method.RpcName + "(" + string.Join(", ", parameters) + ")");
                builder.AppendLine("        {");
                builder.AppendLine("            try");
                builder.AppendLine("            {");
                builder.AppendLine("                var service = (" + serviceInterface + ")(_serviceProvider.GetService(typeof(" + serviceInterface + ")) ?? throw new InvalidOperationException(\"未注册服务实现: " + service.ClassName + "\"));");
                builder.AppendLine("                var method = typeof(" + serviceInterface + ").GetMethod(\"" + method.Name + "\")!;");
                builder.AppendLine("                var args = new object?[" + method.BusinessParams.Count + "];");

                var index = 0;
                foreach (var parameter in method.BusinessParams)
                {
                    if (parameter.IsCancellationToken)
                    {
                        builder.AppendLine("                args[" + index + "] = context.CancellationToken;");
                    }
                    else if (parameter.IsServerCallContext)
                    {
                        builder.AppendLine("                args[" + index + "] = context;");
                    }
                    else if (parameter.IsClientStream)
                    {
                        builder.AppendLine("                args[" + index + "] = ReadStreamAsDto<" + parameter.ElementProtoCsType + ", " + parameter.ElementDtoCsType + ">(requestStream, context.CancellationToken);");
                    }
                    else
                    {
                        builder.AppendLine("                args[" + index + "] = " + ArgumentExpression(method, parameter) + ";");
                    }
                    index++;
                }

                builder.AppendLine("                var result = await InvokeWithFiltersAsync(service, method, args, context).ConfigureAwait(false);");

                if (method.ResponseKind == "Stream")
                {
                    builder.AppendLine("                var items = (IAsyncEnumerable<" + method.ResponseStreamDtoCsType + ">)result!;");
                    builder.AppendLine("                await foreach (var item in items.WithCancellation(context.CancellationToken))");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    await responseStream.WriteAsync(ToProto<" + method.ResponseElementProtoCsType + ">(item)).ConfigureAwait(false);");
                    builder.AppendLine("                }");
                }
                else
                {
                    builder.AppendLine("                return " + ResponseExpression(method) + ";");
                }

                builder.AppendLine("            }");
                builder.AppendLine("            catch (RpcException)");
                builder.AppendLine("            {");
                builder.AppendLine("                throw;");
                builder.AppendLine("            }");
                builder.AppendLine("            catch (Exception ex)");
                builder.AppendLine("            {");
                builder.AppendLine("                throw WrapException(ex);");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
                builder.AppendLine();
            }

            private static string ArgumentExpression(MethodModel method, ParamModel parameter)
            {
                switch (method.RequestKind)
                {
                    case "Dto":
                        return "(" + parameter.CsType + ")global::AutoGrpc.DtoMapper.FromProto(request, typeof(" + parameter.CsType + "))!";
                    case "Wkt":
                        return "(" + parameter.CsType + ")global::AutoGrpc.DtoMapper.GetFieldAs(request, \"Value\", typeof(" + parameter.CsType + "))!";
                    case "Wrapper":
                        return "(" + parameter.CsType + ")global::AutoGrpc.DtoMapper.GetFieldAs(request, \"" + parameter.Name + "\", typeof(" + parameter.CsType + "))!";
                    default:
                        return "null";
                }
            }

            private static string ResponseExpression(MethodModel method)
            {
                switch (method.ResponseKind)
                {
                    case "Empty":
                        return "new global::Google.Protobuf.WellKnownTypes.Empty()";
                    case "Wkt":
                        return "new " + method.ResponseProtoCsType + " { Value = (" + method.ResponseInnerCsType + ")global::AutoGrpc.DtoMapper.ToProtoValue(result, typeof(" + method.ResponseInnerCsType + "))! }";
                    case "Reply":
                        return "new " + method.ResponseProtoCsType + " { Value = (" + method.ResponseInnerCsType + ")global::AutoGrpc.DtoMapper.ToProtoValue(result, typeof(" + method.ResponseInnerCsType + "))! }";
                    default:
                        return "ToProto<" + method.ResponseDtoProtoCsType + ">(result!)";
                }
            }

            private static void EmitBindingHelpers(StringBuilder builder)
            {
                builder.AppendLine("        private static TProto ToProto<TProto>(object value) where TProto : class, IMessage, new()");
                builder.AppendLine("            => global::AutoGrpc.DtoMapper.ToProto<TProto>(value);");
                builder.AppendLine();
                builder.AppendLine("        private static async IAsyncEnumerable<TDto> ReadStreamAsDto<TMessage, TDto>(IAsyncStreamReader<TMessage> reader, [EnumeratorCancellation] CancellationToken cancellationToken)");
                builder.AppendLine("            where TMessage : class, IMessage");
                builder.AppendLine("        {");
                // 只用 Grpc.Core.Api 的 IAsyncStreamReader.MoveNext 手工驱动，
                // 不依赖 Grpc.Net.Common 提供的 ReadAllAsync 扩展，契约层因此不需要引用 Grpc.Net.*
                builder.AppendLine("            while (await reader.MoveNext(cancellationToken).ConfigureAwait(false))");
                builder.AppendLine("            {");
                builder.AppendLine("                yield return (TDto)global::AutoGrpc.DtoMapper.FromProto(reader.Current, typeof(TDto))!;");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.AppendLine("        private async Task<object?> InvokeWithFiltersAsync(object service, MethodInfo method, object?[] args, ServerCallContext context)");
                builder.AppendLine("        {");
                builder.AppendLine("            Func<ValueTask<object?>> handler = async () =>");
                builder.AppendLine("            {");
                builder.AppendLine("                var invoked = method.Invoke(service, args);");
                builder.AppendLine("                if (invoked is Task task)");
                builder.AppendLine("                {");
                builder.AppendLine("                    await task.ConfigureAwait(false);");
                builder.AppendLine("                    return task.GetType().GetProperty(\"Result\")?.GetValue(task);");
                builder.AppendLine("                }");
                builder.AppendLine("                var invokedType = invoked?.GetType();");
                builder.AppendLine("                if (invokedType != null && invokedType.IsGenericType && invokedType.Name.StartsWith(\"ValueTask\", StringComparison.Ordinal))");
                builder.AppendLine("                {");
                builder.AppendLine("                    var asTask = (Task)invokedType.GetMethod(\"AsTask\")!.Invoke(invoked, null)!;");
                builder.AppendLine("                    await asTask.ConfigureAwait(false);");
                builder.AppendLine("                    return asTask.GetType().GetProperty(\"Result\")?.GetValue(asTask);");
                builder.AppendLine("                }");
                builder.AppendLine("                return invoked;");
                builder.AppendLine("            };");
                builder.AppendLine();
                builder.AppendLine("            var filterTypes = new List<Type>();");
                builder.AppendLine("            filterTypes.AddRange(_options.GlobalFilters);");
                builder.AppendLine("            filterTypes.AddRange(GetFilterTypes(service.GetType()));");
                builder.AppendLine("            filterTypes.AddRange(GetFilterTypes(method));");
                builder.AppendLine();
                builder.AppendLine("            var pipeline = handler;");
                builder.AppendLine("            for (var i = filterTypes.Count - 1; i >= 0; i--)");
                builder.AppendLine("            {");
                builder.AppendLine("                var filter = (global::AutoGrpc.IGrpcFilter)(_serviceProvider.GetService(filterTypes[i]) ?? throw new InvalidOperationException(\"未注册过滤器: \" + filterTypes[i]));");
                builder.AppendLine("                var next = pipeline;");
                builder.AppendLine("                pipeline = () => filter.InvokeAsync(new AutoGrpcFilterContextImpl(service, method, args, context), next);");
                builder.AppendLine("            }");
                builder.AppendLine();
                builder.AppendLine("            return await pipeline().ConfigureAwait(false);");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.AppendLine("        private static IEnumerable<Type> GetFilterTypes(MemberInfo member)");
                builder.AppendLine("            => member.GetCustomAttributes<global::AutoGrpc.GrpcFilterAttribute>(true).Select(a => a.FilterType);");
                builder.AppendLine();
                builder.AppendLine("        private RpcException WrapException(Exception exception)");
                builder.AppendLine("        {");
                builder.AppendLine("            var inner = exception is TargetInvocationException invocation && invocation.InnerException != null");
                builder.AppendLine("                ? invocation.InnerException");
                builder.AppendLine("                : exception;");
                builder.AppendLine();
                builder.AppendLine("            foreach (var error in inner.GetType().GetCustomAttributes<global::AutoGrpc.GrpcErrorAttribute>(true))");
                builder.AppendLine("            {");
                builder.AppendLine("                return new RpcException(new Status((StatusCode)error.StatusCode, inner.Message));");
                builder.AppendLine("            }");
                builder.AppendLine();
                builder.AppendLine("            var message = _options.EnableDetailedErrors ? inner.ToString() : inner.Message;");
                builder.AppendLine("            return new RpcException(new Status(StatusCode.Internal, message));");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.AppendLine("        private sealed class AutoGrpcFilterContextImpl : global::AutoGrpc.GrpcFilterContext");
                builder.AppendLine("        {");
                builder.AppendLine("            public override Type ServiceType { get; }");
                builder.AppendLine("            public override string MethodName { get; }");
                builder.AppendLine("            public override object?[] Arguments { get; }");
                builder.AppendLine("            public override ServerCallContext ServerCallContext { get; }");
                builder.AppendLine();
                builder.AppendLine("            public AutoGrpcFilterContextImpl(object service, MethodInfo method, object?[] args, ServerCallContext context)");
                builder.AppendLine("            {");
                builder.AppendLine("                ServiceType = service.GetType();");
                builder.AppendLine("                MethodName = method.Name;");
                builder.AppendLine("                Arguments = args;");
                builder.AppendLine("                ServerCallContext = context;");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
            }

            // ---------------- 客户端 ----------------

            private string GenerateClient(ServiceModel service)
            {
                var nativeClient = "global::" + _generatedNamespace + "." + service.ServiceName + "." + service.ServiceName + "Client";

                var builder = new StringBuilder();
                builder.AppendLine("// <auto-generated />");
                builder.AppendLine("#nullable enable");
                builder.AppendLine("using System;");
                builder.AppendLine("using System.Collections.Generic;");
                builder.AppendLine("using System.Linq;");
                builder.AppendLine("using System.Runtime.CompilerServices;");
                builder.AppendLine("using System.Threading;");
                builder.AppendLine("using System.Threading.Tasks;");
                builder.AppendLine("using Google.Protobuf;");
                builder.AppendLine("using Grpc.Core;");
                builder.AppendLine();
                builder.AppendLine("namespace " + service.Namespace);
                builder.AppendLine("{");
                builder.AppendLine("    /// <summary>AutoGrpc 生成的强类型客户端：调用体验和本地方法一致。</summary>");
                builder.AppendLine("    public sealed class " + service.ServiceName + "Client");
                builder.AppendLine("    {");
                builder.AppendLine("        private readonly " + nativeClient + " _client;");
                builder.AppendLine();
                builder.AppendLine("        public " + service.ServiceName + "Client(" + nativeClient + " client)");
                builder.AppendLine("        {");
                builder.AppendLine("            _client = client;");
                builder.AppendLine("        }");
                builder.AppendLine();
                // 契约层只引用 Grpc.Core.Api，因此这里用 MoveNext 手工驱动，不用 Grpc.Net.Common 的 ReadAllAsync
                builder.AppendLine("        private static async IAsyncEnumerable<TMessage> ReadAll<TMessage>(IAsyncStreamReader<TMessage> reader, [EnumeratorCancellation] CancellationToken cancellationToken)");
                builder.AppendLine("        {");
                builder.AppendLine("            while (await reader.MoveNext(cancellationToken).ConfigureAwait(false))");
                builder.AppendLine("            {");
                builder.AppendLine("                yield return reader.Current;");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
                builder.AppendLine();

                foreach (var method in service.Methods)
                {
                    EmitClientMethod(builder, method);
                }

                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString();
            }

            private void EmitClientMethod(StringBuilder builder, MethodModel method)
            {
                var isIterator = method.Kind == "ServerStream" || method.Kind == "Duplex";

                var parameters = new List<string>();
                foreach (var parameter in method.BusinessParams)
                {
                    if (parameter.IsCancellationToken || parameter.IsServerCallContext) continue;
                    parameters.Add(parameter.IsClientStream
                        ? "IAsyncEnumerable<" + parameter.ElementDtoCsType + "> " + parameter.Name
                        : parameter.CsType + " " + parameter.Name);
                }

                if (isIterator)
                {
                    parameters.Add("[EnumeratorCancellation] CancellationToken cancellationToken = default");
                }
                else
                {
                    parameters.Add("CancellationToken cancellationToken = default");
                }

                string returnType;
                if (isIterator)
                {
                    returnType = "async IAsyncEnumerable<" + method.ResponseStreamDtoCsType + ">";
                }
                else if (method.ResponseKind == "Empty")
                {
                    returnType = "async global::System.Threading.Tasks.Task";
                }
                else
                {
                    returnType = "async global::System.Threading.Tasks.Task<" + method.ValueCsType + ">";
                }

                builder.AppendLine("        public " + returnType + " " + method.RpcName + "(" + string.Join(", ", parameters) + ")");
                builder.AppendLine("        {");

                if (method.RequestKind == "Empty")
                {
                    builder.AppendLine("            var request = new global::Google.Protobuf.WellKnownTypes.Empty();");
                }
                else if (method.RequestKind == "Wkt")
                {
                    var argument = method.BusinessParams.First(p => !p.IsCancellationToken && !p.IsServerCallContext);
                    builder.AppendLine("            var request = new " + method.RequestProtoCsType + "();");
                    builder.AppendLine("            global::AutoGrpc.DtoMapper.SetField(request, \"Value\", " + argument.Name + ");");
                }
                else if (method.RequestKind == "Dto")
                {
                    var argument = method.BusinessParams.First(p => !p.IsCancellationToken && !p.IsServerCallContext);
                    builder.AppendLine("            var request = (" + method.RequestDtoProtoCsType + ")global::AutoGrpc.DtoMapper.ToProto<" + method.RequestDtoProtoCsType + ">(" + argument.Name + ")!;");
                }
                else if (method.RequestKind == "Wrapper")
                {
                    builder.AppendLine("            var request = new " + method.RequestProtoCsType + "();");
                    foreach (var parameter in method.BusinessParams)
                    {
                        if (parameter.IsCancellationToken || parameter.IsServerCallContext) continue;
                        var fieldName = method.BusinessParams.Count(p => !p.IsCancellationToken && !p.IsServerCallContext) == 1
                            ? "Value"
                            : Capitalize(parameter.Name);
                        builder.AppendLine("            global::AutoGrpc.DtoMapper.SetField(request, \"" + fieldName + "\", " + parameter.Name + ");");
                    }
                }

                switch (method.Kind)
                {
                    case "ServerStream":
                        builder.AppendLine("            using var call = _client." + method.RpcName + "(request, cancellationToken: cancellationToken);");
                        builder.AppendLine("            await foreach (var message in ReadAll(call.ResponseStream, cancellationToken))");
                        builder.AppendLine("            {");
                        builder.AppendLine("                yield return (" + method.ResponseStreamDtoCsType + ")global::AutoGrpc.DtoMapper.FromProto(message, typeof(" + method.ResponseStreamDtoCsType + "))!;");
                        builder.AppendLine("            }");
                        break;

                    case "ClientStream":
                        builder.AppendLine("            using var call = _client." + method.RpcName + "(cancellationToken: cancellationToken);");
                        EmitClientStreamWriter(builder, method);
                        EmitClientResponseReturn(builder, method);
                        break;

                    case "Duplex":
                        builder.AppendLine("            using var call = _client." + method.RpcName + "(cancellationToken: cancellationToken);");
                        builder.AppendLine("            var writeTask = global::System.Threading.Tasks.Task.Run(async () =>");
                        builder.AppendLine("            {");
                        builder.AppendLine("                try");
                        builder.AppendLine("                {");
                        EmitClientStreamWriter(builder, method, "    ");
                        builder.AppendLine("                }");
                        builder.AppendLine("                catch { /* 服务端提前结束响应时忽略写入异常 */ }");
                        builder.AppendLine("            });");
                        builder.AppendLine("            await foreach (var message in ReadAll(call.ResponseStream, cancellationToken))");
                        builder.AppendLine("            {");
                        builder.AppendLine("                yield return (" + method.ResponseStreamDtoCsType + ")global::AutoGrpc.DtoMapper.FromProto(message, typeof(" + method.ResponseStreamDtoCsType + "))!;");
                        builder.AppendLine("            }");
                        builder.AppendLine("            await writeTask;");
                        break;

                    default:
                        builder.AppendLine("            using var call = _client." + method.RpcName + "Async(request, cancellationToken: cancellationToken);");
                        EmitClientResponseReturn(builder, method);
                        break;
                }

                builder.AppendLine("        }");
                builder.AppendLine();
            }

            private static void EmitClientStreamWriter(StringBuilder builder, MethodModel method, string indent = "")
            {
                var streamParam = method.BusinessParams.First(p => p.IsClientStream);
                builder.AppendLine(indent + "            await foreach (var item in " + streamParam.Name + ".WithCancellation(cancellationToken))");
                builder.AppendLine(indent + "            {");
                builder.AppendLine(indent + "                await call.RequestStream.WriteAsync(global::AutoGrpc.DtoMapper.ToProto<" + streamParam.ElementProtoCsType + ">(item)).ConfigureAwait(false);");
                builder.AppendLine(indent + "            }");
                builder.AppendLine(indent + "            await call.RequestStream.CompleteAsync().ConfigureAwait(false);");
            }

            private static void EmitClientResponseReturn(StringBuilder builder, MethodModel method)
            {
                builder.AppendLine("            var response = await call.ResponseAsync.ConfigureAwait(false);");
                switch (method.ResponseKind)
                {
                    case "Empty":
                        builder.AppendLine("            return;");
                        break;
                    case "Wkt":
                    case "Reply":
                        builder.AppendLine("            return (" + method.ValueCsType + ")global::AutoGrpc.DtoMapper.GetFieldAs(response, \"Value\", typeof(" + method.ValueCsType + "))!;");
                        break;
                    default:
                        builder.AppendLine("            return (" + method.ValueCsType + ")global::AutoGrpc.DtoMapper.FromProto(response, typeof(" + method.ValueCsType + "))!;");
                        break;
                }
            }
        }

        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: AutoGrpc.Generator <source-dir> <output-dir> [root-namespace] [mode]");
                Console.Error.WriteLine("mode: Both=proto+服务端绑定+客户端; Server=proto+服务端绑定; Client=proto+客户端; None=不生成");
                return 1;
            }

            var sourceDir = Path.GetFullPath(args[0]);
            var outputDir = Path.GetFullPath(args[1]);
            var rootNamespace = args.Length >= 3 && !string.IsNullOrWhiteSpace(args[2]) ? args[2] : "AutoGrpc";
            var mode = args.Length >= 4 && !string.IsNullOrWhiteSpace(args[3]) ? args[3] : "Both";

            // 确保 AutoGrpc.Abstractions 已加载，语义模型才能解析 [GrpcService] 等特性
            GC.KeepAlive(typeof(global::AutoGrpc.GrpcServiceAttribute).Assembly);

            try
            {
                return new Generator(sourceDir, outputDir, rootNamespace, mode).Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("AutoGrpc generator failed: " + ex);
                return 1;
            }
        }
    }
}
