// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System;
using Typhon.Compiler.Semantics;
using Typhon.Compiler.Syntax;

namespace Typhon.Compiler.Emit
{
    // Assignments: to names (declarations, rebinding, widening), to sequences (unpacking), attributes and items.
    internal sealed partial class ModuleEmitter
    {
        /// <summary>Locals that start as None (scope key | name): their later values decide their type.</summary>
        readonly HashSet<string> _noneLocals = new HashSet<string>();

        /// <summary>Optional value-type names known to hold a value where they are read (see NarrowedBy): read as x.Value, typed T.</summary>
        readonly HashSet<string> _narrowed = new HashSet<string>();

        string KnownType(string name)
        {
            if (_narrowed.Contains(name) && KnownTypeCore(name) is string nt && nt.EndsWith("?")) return nt.Substring(0, nt.Length - 1);
            return KnownTypeCore(name);
        }

        string KnownTypeCore(string name)
        {
            // comprehension variables (innermost first) while their comprehension is emitted
            for (int i = _comprehensionTypes.Count - 1; i >= 0; i--)
                if (_comprehensionTypes[i].Types.TryGetValue(name, out var ct)) return ct;
                else if (_comprehensionTypes[i].Params.Contains(name)) return null;
            for (var s = _scope; s != null; s = s.Parent)
                if (s.Types.TryGetValue(name, out var t)) return t;
            return null;
        }

        void SetType(string name, string type)
        {
            if (_scope != null && type != null) _scope.Types[name] = type;
        }

        /// <summary>yield v; in a generator that receives values, then what was sent in (or thrown in) when it resumes.</summary>
        string EmitYieldValue(YieldExpr y, bool wantSent = false)
        {
            string value = YieldedValue(y);
            if (_scope != null && _scope.AsyncForm)
            {
                if (!wantSent) { _w.Line($"await {GenVar}.Yield({value});"); return null; }
                string got = NewTmp("sent");
                _w.Line($"dynamic {got} = await {GenVar}.Yield({value});");
                SetType(got, "dynamic");
                return got;
            }
            _w.Line($"yield return {value};");
            if (_scope == null || !_scope.ReceivesValues) return null;
            string sent = NewTmp("sent");
            _w.Line($"dynamic {sent} = {GenVar}.__resume();");
            SetType(sent, "dynamic");
            return sent;
        }

        string YieldedValue(YieldExpr y)
        {
            // An unannotated mutable value is shared with the generator's caller,
            // so assignments inside this function do not determine all its items.
            if (Obs != null && !y.From && _scope?.ReturnType == "dynamic" && ElementKey(y.Value, out char kind) is string key)
            {
                if (kind is 'l' or 'q' or 's') Obs.AddElement(key, "dynamic");
                else if (TypeInference.IsMappingKind(kind)) Obs.AddElement(key, "dynamic→dynamic");
            }
            return y.Value == null ? "default!" : _scope?.ReturnType == "dynamic" ? EmitValue(y.Value) : EmitExpr(y.Value, targetTyped: true);
        }

        void EmitAssign(AssignStmt a)
        {
            // x = yield v: the value send() passes in (late-bound: a generator can be sent anything)
            if (a.Value is YieldExpr ay && !ay.From && _scope != null && _scope.ReceivesValues)
            {
                string sent = EmitYieldValue(ay, wantSent: true);
                foreach (var t in a.Targets) EmitAssignTo(t, new NameExpr { Id = sent, Line = a.Line, Col = a.Col }, a);
                return;
            }
            if (a.Value is YieldExpr && _scope?.AsyncForm != true) { Unsupported(a, "using 'yield' as an expression"); return; }
            if (a.Targets.Count == 1) { EmitAssignTo(a.Targets[0], a.Value, a); return; }
            string tmp = NewTmp();
            string method = BoundMethodValue(a.Value);
            _w.Line($"{(IsNone(a.Value) || method != null ? "dynamic?" : "var")} {tmp} = {method ?? EmitValue(a.Value)};");
            // a = b = value: the targets take the value's type (and the inference sees it: xs[i] = node = Node())
            string vt = TypeInference.IsEmptyContainer(a.Value) ? TypeInference.ContainerKind(a.Value) switch
            {
                'l' => "List<dynamic>",
                'd' => "OrderedDictionary<dynamic, dynamic>",
                's' => "HashSet<dynamic>",
                _ => null,
            } : IsNone(a.Value) || method != null || MaybeLateBound(a.Value) ? "dynamic" : NeedsExplicitType(a.Value) ? null : InferType(a.Value);
            if (vt != null && vt != TypeInference.Pending) SetType(tmp, vt); else vt = null;
            foreach (var t in a.Targets) EmitAssignTo(t, new NameExpr { Id = tmp, Line = a.Line, Col = a.Col }, a, rawValue: vt == null ? tmp : null);
        }

        void EmitAssignTo(Expr target, Expr value, Stmt stmt, string rawValue = null)
        {
            if (!_m.IsGdScript && _scope != null && target is NameExpr name && RuntimeClassConstruction(value))
                (_scope.RuntimeClassInstances ??= new HashSet<string>()).Add(name.Id);
            switch (target)
            {
                case NameExpr n:
                {
                    // g = f: g keeps f's function type (calls through g are typed calls of f)
                    _fnTypedUse = rawValue == null && value is NameExpr;
                    try { EmitAssignToName(n, value, stmt, rawValue); }
                    finally { _fnTypedUse = false; }
                    return;
                }
                case TupleExpr _:
                case ListExpr _:
                    EmitAssignToSequence(target, value, stmt, rawValue);
                    return;
                default:
                    EmitAssignToOther(target, value, stmt, rawValue);
                    return;
            }
        }

        bool IsHoistedLocal(string name)
        {
            for (var sc = _scope; sc != null; sc = sc.Parent)
            {
                if (sc.Locals == null) continue;
                return sc.Locals.HoistedPlain.Contains(name) && !_renames.ContainsKey(name);
            }
            return false;
        }

        /// <summary>obj.name where obj is a .NET (or runtime) object and name one of its methods, not a property or field.</summary>
        bool IsDotNetMethod(AttributeExpr a)
        {
            bool ReturnsMethod(string type)
            {
                if (type == null || type == "dynamic" || ClassKeyOfType(type, out _) != null) return false;
                string meta = DotNetMeta(type);
                if (meta == null) return false;
                var members = _r.GetMembers(meta, a.Name);
                return members.Count > 0 && members.All(member => member.IsMethod && !member.IsStatic);
            }

            string type = InferType(a.Target);
            if (type != null) return ReturnsMethod(type);

            // An overloaded factory can return different CLR types with the same instance method.
            // Bind the method on the actual receiver when the factory's result type is ambiguous.
            return a.Target is CallExpr call && DotNetOverloads(call) is { Count: > 0 } overloads &&
                overloads.All(overload => ReturnsMethod(overload.Type));
        }

        string EmitBoundMethod(AttributeExpr a) =>
            $"new global::Typhon.Runtime.PyBoundMethod((object){Paren(EmitExpr(a.Target))}, {CsString(a.Name)})";

        string BoundMethodValue(Expr value)
        {
            if (value is NameExpr importedName)
            {
                if ((AliasTarget(importedName) ?? ImportAlias(importedName)) is AttributeExpr aliased) value = aliased;
                else return NativeImportedMethodValue(importedName);
            }
            if (value is not AttributeExpr a || ImportedBuiltinTypeValue(a) != null) return null;
            if (BuiltinStringMethodValue(a) is string stringMethod) return stringMethod;
            if (UsesBuiltinLength(a)) return EmitAttribute(a);
            if (SourceClassMethodValue(a) is string sourceMethod) return sourceMethod;
            if (InstanceMethodMayBeShadowed(a)) return EmitAttribute(a);
            if (ProjectFunctionAttributeValue(a) is string projectFunction) return projectFunction;
            if (NativeModuleMethodValue(a) is string nativeFunction) return nativeFunction;
            if (NativeUnboundMethodReceiver(a) is string nativeReceiver)
                return $"{Rt("getattr")}({nativeReceiver}, {CsString(a.Name)})";
            if (DotNetStaticMeta(a.Target) is string meta)
            {
                var members = _r.GetMembers(meta, a.Name);
                if (members.Any(m => m.IsMethod && m.IsStatic && (meta.StartsWith("Typhon.Stdlib.") || !(m.TypeParams?.Count > 0))) &&
                    members.All(m => m.IsMethod) && TryTypeExpr(a.Target, out var type))
                    return meta == "Typhon.Stdlib.builtins" ? BuiltinModuleFunction(a.Name) :
                        $"new global::Typhon.Runtime.PyBoundMethod(typeof({type}), {CsString(a.Name)})";
                return null;
            }
            if (IsDotNetMethod(a)) return EmitBoundMethod(a);
            string receiverType = InferType(a.Target);
            if (RuntimeExtensionMethods.Contains(a.Name) &&
                (IsPythonContainer(receiverType) || IsBuiltinSubclass(receiverType) || UsesRuntimeSubscriptReceiver(a.Target, receiverType)) &&
                _r.GetMembers("Typhon.Runtime.Builtins", a.Name).Any(m => m.IsMethod && m.IsStatic && m.Parameters.Count > 0))
                return $"{Rt("getattr")}((object?){Paren(EmitExpr(a.Target))}, {CsString(a.Name)})";
            if (a.Target is NameExpr name && !IsLocal(name.Id) && TryResolveType(name.Id, 0, out _, out _)) return null;
            var cls = a.Target is NameExpr self && self.Id == "self" && HasSelfInScope() ? _cls?.Def :
                ClassKeyOfType(InferType(a.Target), out _) is string key ? ClassDefOfKey(key) : null;
            if (cls == null) return null;
            var method = MethodInHierarchy(cls, a.Name);
            if (method == null)
                return ClassDeclarationResolver(cls).HasRuntimeBaseMember(cls, a.Name, instanceMethod: true) ? EmitBoundMethod(a) : null;
            if (HasDecorator(method.Decorators, "staticmethod") || HasDecorator(method.Decorators, "classmethod") ||
                HasDecorator(method.Decorators, "property") || IsCachedProperty(method)) return null;
            return $"new global::Typhon.Runtime.PyBoundMethod((object){Paren(EmitExpr(a.Target))}, {CsString(a.Name)}, includeNonPublic: true)";
        }

        string SourceClassMethodValue(AttributeExpr member)
        {
            if (DottedName(member.Target) is not string dotted || IsLocal(dotted.Split('.')[0]) ||
                !TryResolveType(dotted, 0, out _, out var owner) || owner == null ||
                MethodInHierarchy(owner, member.Name) is not FunctionDef definition ||
                HasDecorator(definition.Decorators, "property") || IsCachedProperty(definition) ||
                !TryTypeExpr(member.Target, out var classType)) return null;
            return $"{Rt("getattr")}({ClassTypeValue(classType, owner)}, {CsString(member.Name)})";
        }

        string NativeUnboundMethodReceiver(AttributeExpr attribute)
        {
            if (DotNetStaticMeta(attribute.Target) is not string metadata ||
                !metadata.StartsWith("Typhon.Stdlib.") || !IsRuntimeClassMeta(metadata) ||
                _r.GetMembers(metadata, attribute.Name) is not { Count: > 0 } members ||
                !members.All(member => member.IsMethod && !member.IsStatic))
                return null;
            return $"typeof({CsTypeName(metadata)})";
        }

        string NativeModuleMethodValue(AttributeExpr attribute)
        {
            if (DotNetStaticMeta(attribute.Target) is not string metadata ||
                !metadata.StartsWith("Typhon.Stdlib.") || ModuleOrClassValue(attribute.Target) is not string receiver)
                return null;
            return NativeModuleMethodValue(metadata, receiver, attribute.Name);
        }

        string NativeImportedMethodValue(NameExpr name)
        {
            if (_m.IsGdScript || IsShadowed(name.Id)) return null;
            if (ImportAlias(name) is AttributeExpr attribute) return NativeModuleMethodValue(attribute);
            if (StdlibOwner(name.Id) is not string owner || !owner.StartsWith("Typhon.Stdlib.")) return null;
            string module = RuntimeModuleName(owner);
            string receiver = $"global::Typhon.Runtime.PyModule.Of(typeof({CsTypeName(owner)}), {CsString(module)})";
            return NativeModuleMethodValue(owner, receiver, name.Id);
        }

        string NativeModuleMethodValue(string metadata, string receiver, string name)
        {
            var members = _r.GetMembers(metadata, name);
            return members.Count > 0 && members.All(member => member.IsMethod && member.IsStatic)
                ? $"(object?){Rt("getattr")}({receiver}, {CsString(name)})"
                : null;
        }

        /// <summary>A function name being assigned to a variable (its function type is kept).</summary>
        bool _fnTypedUse;

        string AssignedValueType(Expr value)
        {
            string type = InferType(value);
            if (type != null) return type;
            if (value is NameExpr name && (BuiltinTypeValue(name) != null ||
                !IsLocal(name.Id) && TryResolveType(name.Id, 0, out _, out var namedClass) && namedClass != null))
                return "global::System.Type";
            if (value is NameExpr or AttributeExpr && ModuleOrClassValue(value)?.StartsWith("typeof(", StringComparison.Ordinal) == true)
                return "global::System.Type";
            return null;
        }

        bool IsFreshMapping(Expr value) => value is DictExpr or ComprehensionExpr { Kind: ComprehensionKind.Dict } ||
            value is CallExpr { Func: NameExpr { Id: "dict" } } && !IsShadowed("dict");

        AssignStmt InferredMappingSeed(NameExpr name)
        {
            if (_scope?.Locals == null || _scope.Params.Contains(name.Id) || _scope.Locals.Annotations.ContainsKey(name.Id))
                return null;
            return _scope.Locals.InlineDecl.FirstOrDefault(binding => binding.Value.Contains(name.Id) &&
                binding.Key is AssignStmt assignment && IsFreshMapping(assignment.Value)).Key as AssignStmt;
        }

        void ObserveMappingValue(Expr target, Expr value, string receiverType)
        {
            if (Obs == null || value == null || DictTypes(receiverType) is not List<string> types ||
                IsUnknownType(types[1]) || !receiverType.StartsWith("OrderedDictionary<", StringComparison.Ordinal)) return;

            string item = PyType(InferType(value));
            bool incompatible = IsNone(value) && IsValueTypeName(types[1]) || Incompatible(types[1], item);
            string wider = $"OrderedDictionary<{types[0]}, dynamic>";
            if (target is NameExpr name && incompatible && InferredMappingSeed(name) != null)
                Obs.AddConflict(_scopeKey + "|" + name.Id, wider);
            else if (target is AttributeExpr field &&
                (incompatible || item != null && item != TypeInference.Pending && item.TrimEnd('?') != types[1].TrimEnd('?')) &&
                InferredMappingFieldKey(field) is string key)
                Obs.AddConflict(key, wider);
        }

        string InferredMappingFieldKey(AttributeExpr field)
        {
            ClassDef receiver = field.Target is NameExpr { Id: "self" } && HasSelfInScope() ? _cls?.Def :
                ClassKeyOfType(InferType(field.Target), out _) is string classKey ? ClassDefOfKey(classKey) : null;
            if (receiver == null || ImplicitFieldOwner(receiver, field.Name) is not ClassDef owner ||
                CollectImplicitFields(owner)[field.Name].Value.Value is not DictExpr { Keys.Count: > 0 })
                return null;
            var module = owner == _cls?.Def ? _m : _p.DeclaringModule(owner);
            return module != null ? MappingFieldKey(module, owner, field.Name) : null;
        }

        static string MappingFieldKey(ModuleInfo module, ClassDef owner, string name) =>
            TypeInference.ClassKey(module, owner.Name) + "|self." + name;

        const string RuntimeNamespaceDictType = "OrderedDictionary<dynamic, dynamic>";

        internal static bool RuntimeNamespaceCallCandidate(CallExpr call) =>
            call.Args.Count > 1 && call.Func is (NameExpr { Id: "exec" or "eval" } or AttributeExpr { Name: "exec" or "eval" });

        bool RuntimeCodeNamespaceCall(CallExpr call) =>
            !_m.IsGdScript && RuntimeNamespaceCallCandidate(call) &&
            (call.Func is NameExpr name
                ? !IsShadowed(name.Id) && StdlibOwner(name.Id) is (null or "Typhon.Stdlib.builtins")
                : call.Func is AttributeExpr member && DotNetStaticMeta(member.Target) == "Typhon.Stdlib.builtins");

        static bool RuntimeNamespaceArgument(int position, string keyword) =>
            keyword == null ? position is 1 or 2 : keyword is "globals" or "locals";

        void ObserveRuntimeNamespaceArguments(List<Arg> args)
        {
            int position = 0;
            foreach (var argument in args)
            {
                if (argument.Star || argument.DoubleStar) continue;
                int index = argument.Name == null ? position++ : -1;
                if (!RuntimeNamespaceArgument(index, argument.Name)) continue;
                // Runtime code can add keys and values outside the mapping's inferred seed type.
                if (argument.Value is NameExpr name && InferredMappingSeed(name) != null)
                    Obs.AddConflict(_scopeKey + "|" + name.Id, RuntimeNamespaceDictType);
                else if (ElementKey(argument.Value, out char kind) is string key && kind == 'd')
                    Obs.AddElement(key, "dynamic→dynamic");
            }
        }

        void ObserveMutableArguments(List<Arg> args)
        {
            if (Obs == null) return;
            foreach (var argument in args)
            {
                if (argument is not { Star: false, DoubleStar: false, Value: NameExpr name }) continue;
                // An empty container gives no element evidence for a mapping the callee can extend.
                if (InferredMappingSeed(name)?.Value is not DictExpr seed || seed.Values.Count == 0 ||
                    seed.Keys.Any(key => key == null) || !seed.Values.All(TypeInference.IsEmptyContainer)) continue;
                var keyTypes = seed.Keys.Select(key => PyType(InferType(key))).Distinct().ToList();
                if (keyTypes.Contains(TypeInference.Pending)) continue;
                string keyType = keyTypes.Count == 1 ? keyTypes[0] ?? "dynamic" : "dynamic";
                Obs.AddConflict(_scopeKey + "|" + name.Id, $"OrderedDictionary<{keyType}, dynamic>");
            }
        }

        void EmitAssignToName(NameExpr n, Expr value, Stmt stmt, string rawValue)
        {
            // f = obj.method of a .NET object: a callable bound method (a method group has no type C# can store here)
            bool boundMethod = false;
            if (rawValue == null && BoundMethodValue(value) is string bound)
            {
                rawValue = $"(dynamic){bound}";
                boundMethod = true;
            }
            if (rawValue == null && RegexLiteral(value, out var rxPattern, out var rxFlags)) _regexLocals[n.Id] = (rxPattern, rxFlags);
            else _regexLocals.Remove(n.Id);
            {
                {
                    string name = _renames.TryGetValue(n.Id, out var rn) ? rn : n.Id;
                    if (IsInline(stmt, n.Id))
                    {
                        string declType = null;
                        if (_scope.Locals.Annotations.TryGetValue(n.Id, out var ann) && !TypeInference.IsBareContainer(ann)) declType = MapType(ann, stmt);
                        else if (ConflictType(n.Id) is string wider) declType = wider; // rebound to other types later (in a nested block)
                        else if (!_m.IsGdScript && rawValue == null && value is NameExpr { Id: "NotImplemented" } sentinel &&
                            !IsShadowed(sentinel.Id))
                            declType = "dynamic";
                        string inferred = boundMethod ? "dynamic" : rawValue != null ? null : AssignedValueType(value);
                        Declared(n.Id);
                        if (declType != null)
                        {
                            if (rawValue == null && ConflictType(n.Id) == declType && IsFreshMapping(value) &&
                                DictTypes(declType) is List<string> mapping)
                                rawValue = value switch
                                {
                                    DictExpr literal => EmitDict(literal, targetTyped: true, expectedType: declType),
                                    ComprehensionExpr comprehension => EmitComprehension(comprehension, declType),
                                    _ => $"{Rt("__dict_merge_as")}<{mapping[0]}, {mapping[1]}>((object?){Paren(EmitValue(value))})",
                                };
                            _w.Line($"{declType} {Esc(name)} = {rawValue ?? EmitExpr(value, targetTyped: declType != "dynamic")};");
                            SetType(n.Id, declType);
                        }
                        else if (rawValue == null && TypeInference.IsEmptyContainer(value))
                        {
                            // xs = [] / {} / set(): its element type comes from what the code adds to it later (whole-program inference)
                            char kind = TypeInference.ContainerKind(value);
                            _emptyContainers[n.Id] = kind;
                            string t = EmptyContainerType(_scopeKey + "|" + n.Id, kind, value);
                            if (t == null || t.Contains("dynamic") && "lsd".IndexOf(kind) >= 0)
                            {
                                _w.Line($"var {Esc(name)} = {EmitExpr(value)};");
                                // what that emits: a container of dynamic values ([] / {} / set())
                                SetType(n.Id, InferType(value) ?? (kind == 'l' ? "List<dynamic>" : kind == 'd' ? "OrderedDictionary<dynamic, dynamic>" : kind == 's' ? "HashSet<dynamic>" : null));
                            }
                            else { _w.Line($"{t} {Esc(name)} = {EmitEmptyContainer(value, t, kind)};"); SetType(n.Id, t); }
                            if (t != null && t.Contains(TypeInference.Pending)) SetType(n.Id, t);
                        }
                        else if (rawValue == null && TypeInference.NumericListSeed(value) is ListExpr seed && value is BinOpExpr repeat)
                        {
                            string key = _scopeKey + "|" + n.Id;
                            _emptyContainers[n.Id] = 'l';
                            string initial = PyType(InferType(seed.Elts[0]));
                            Obs?.AddElement(key, initial);
                            string listType = EmptyContainerType(key, 'l') ?? $"List<{initial}>";
                            string itemType = GenericArg(listType);
                            if (itemType == TypeInference.Pending) itemType = initial;
                            string list = $"new List<{itemType}> {{ {EmitElementAs(seed.Elts[0], itemType)} }}";
                            bool listFirst = ReferenceEquals(repeat.Left, seed);
                            string count = EmitExpr(listFirst ? repeat.Right : repeat.Left);
                            string arguments = listFirst ? $"{list}, {count}" : $"{count}, {list}";
                            _w.Line($"var {Esc(name)} = {Rt("__repeat")}({arguments});");
                            SetType(n.Id, listType);
                        }
                        else if (rawValue == null && value is LambdaExpr lam)
                        {
                            // f = lambda x: ...: a delegate typed by the calls through f (late-bound until they are known)
                            _lambdaLocals[n.Id] = lam;
                            string ftype = EmitLambdaLocal(lam, _scopeKey + "|λ" + n.Id, out string lambdaCode);
                            _w.Line($"{ftype} {Esc(name)} = {lambdaCode};");
                            SetType(n.Id, ftype);
                        }
                        else if (rawValue == null && NeedsExplicitType(value))
                        {
                            // x = None, then x = Node(...) later: the type of the later values (an object reference can be None)
                            string noneTyped = null;
                            if (IsNone(value))
                            {
                                _noneLocals.Add(_scopeKey + "|" + n.Id);
                                if (Ti != null && Ti.Hoisted.TryGetValue(_scopeKey + "|" + n.Id, out var later) && !TypeInference.IsUnknown(later) &&
                                    !later.Contains(TypeInference.Pending) && !IsValueTypeName(later.TrimEnd('?')) && !later.StartsWith("("))
                                    noneTyped = later;
                            }
                            string t = noneTyped ?? PyType(inferred) ?? ImplicitDynamic(stmt, $"variable '{n.Id}'");
                            _w.Line($"{t} {Esc(name)} = {EmitExpr(value, targetTyped: t != "dynamic")};");
                            SetType(n.Id, t);
                        }
                        else if (rawValue == null && (IsSmallInt(inferred) || _big && IsIntegral(inferred)))
                        {
                            // a .NET int (len of a .NET collection, str.Length, ...) stored in a Python variable is a Python int
                            // (in big-int mode every int variable is a BigInteger, whatever 64-bit value starts it)
                            _w.Line($"{IntT} {Esc(name)} = {EmitExpr(value)};");
                            SetType(n.Id, IntT);
                        }
                        else if (rawValue == null && IsDynamicallyDispatched(value) && PyType(inferred) is string known && !IsUnknownType(known) && known != "object")
                        {
                            // a call with a late-bound argument is dynamic to C#: the variable takes the type Typhon knows
                            _w.Line($"{known} {Esc(name)} = {EmitValue(value)};");
                            SetType(n.Id, known);
                        }
                        else if (inferred == "dynamic")
                        {
                            // a value Typhon binds late though C# knows its class (argparse.Namespace(a=1)): a dynamic variable
                            _w.Line($"dynamic {Esc(name)} = {rawValue ?? EmitValue(value)};");
                            SetType(n.Id, "dynamic");
                        }
                        else
                        {
                            _w.Line($"var {Esc(name)} = {rawValue ?? EmitValue(value)};");
                            // (a call dispatched dynamically whose result Typhon does not know: dynamic, as C# sees it)
                            SetType(n.Id, inferred ?? (rawValue == null && MaybeLateBound(value) ? "dynamic" : null));
                        }
                    }
                    else
                    {
                        string known = KnownType(n.Id) ?? (!IsLocal(n.Id) && _moduleFieldTypes.TryGetValue(n.Id, out var fieldType) ? fieldType : null);
                        string valueType = rawValue == null ? PyType(AssignedValueType(value)) : null;
                        if (rawValue == null && known?.StartsWith(PyTuplePrefix) == true &&
                            (value is TupleExpr || TupleElementTypes(valueType) != null))
                        {
                            // Fixed and variable-length tuple shapes are the same Python container.
                            // Rebinding without an annotation can change the item types as well.
                            string itemType = GenericArg(known);
                            if (Obs != null && itemType is not ("dynamic" or "object" or "object?") &&
                                _scope.Locals?.Annotations.ContainsKey(n.Id) != true)
                            {
                                var parts = value is TupleExpr literal
                                    ? literal.Elts.Select(AssignedValueType).ToList() : TupleElementTypes(valueType);
                                if (parts?.Any(part => IsUnknownType(part) || Incompatible(itemType, part)) == true)
                                    Obs.AddConflict(_scopeKey + "|" + n.Id, "dynamic");
                            }
                            rawValue = EmitAsPyTuple(value, known);
                            valueType = known;
                        }
                        if (Obs != null && rawValue == null && (IsHoistedLocal(n.Id) || _noneLocals.Contains(_scopeKey + "|" + n.Id)))
                            Obs.AddHoisted(_scopeKey + "|" + n.Id, IsNone(value) ? TypeInference.NoneType : valueType);
                        // rebinding to a value of another type (names = names.split(",")) in the block that declared the variable:
                        // every later use sees the new value, so it becomes a new C# variable
                        // rebinding elsewhere (a nested block, a hoisted variable): the variable needs a wider type
                        bool sameBlock = _blocks.Count > 0 && _blocks.Peek().Declared.Contains(n.Id);
                        if (Obs != null && rawValue == null && IsNone(value) && known != null &&
                            !known.EndsWith("?") && IsValueTypeName(known) && IsLocal(n.Id) &&
                            !_scope.Params.Contains(n.Id) && _scope.Locals?.Annotations.ContainsKey(n.Id) != true)
                            Obs.AddConflict(_scopeKey + "|" + n.Id, "dynamic");
                        bool inferredLocal = IsLocal(n.Id) && _scope.Locals?.Annotations.ContainsKey(n.Id) != true;
                        string valueClass = ClassKeyOfType(valueType, out _);
                        bool incompatibleClass = known != valueType &&
                            (valueClass != null && (ClassKeyOfType(known, out _) != null && !DerivesFromType(valueType, known) ||
                                 inferredLocal && IsPythonContainer(known)) ||
                             inferredLocal && IncompatibleWithNativeClass(known, valueType) ||
                             (_scope?.InferredParameters?.Contains(n.Id) == true ||
                              inferredLocal && !_scope.Params.Contains(n.Id)) && IncompatibleScalarAndClass(known, valueType));
                        bool CallableValue(string type) => type is "global::System.Type" or "System.Type" ||
                            FunctionOfType(type, out _, out _);
                        bool differentFunction = known != valueType && CallableValue(known) &&
                            (CallableValue(valueType) || inferredLocal && !IsUnknownType(valueType));
                        bool extractsItem = valueType == "dynamic" && IsPythonContainer(known) &&
                            value is SubscriptExpr { Target: NameExpr source, Index: not SliceExpr } && source.Id == n.Id;
                        bool convertsToString = known is not (null or "dynamic" or "object" or "string") && valueType == "string" &&
                            value is CallExpr { Func: NameExpr { Id: "str" } } && !IsShadowed("str");
                        // The element type can be unknown even when the builtin constructor fixes the collection family.
                        bool changesContainer = valueType == null && known != null &&
                            (IsPythonContainer(known) || TupleItemOrMixed(known) != null) &&
                            value is CallExpr { Func: NameExpr constructor } &&
                            constructor.Id is "tuple" or "list" or "set" or "dict" && !IsShadowed(constructor.Id) &&
                            !ContainerMatches(constructor, known);
                        bool lateContainerRebinding = known != null && IsPythonContainer(known) && IsLocal(n.Id) &&
                            _scope.Locals?.Annotations.ContainsKey(n.Id) != true &&
                            (valueType == "dynamic" || valueType == null && MaybeLateBound(value));
                        // An empty literal has no inferred element type, but it still replaces a different collection or object.
                        bool changesEmptyContainer = rawValue == null && inferredLocal && !IsUnknownType(known) &&
                            known is not ("object" or "object?") &&
                            (value is ListExpr { Elts.Count: 0 } && !known.StartsWith("List<") ||
                             value is DictExpr { Keys.Count: 0 } && !IsDictType(known));
                        if (changesContainer || lateContainerRebinding || changesEmptyContainer) valueType = "dynamic";
                        // A nested block can replace an initial scalar with a value whose type is only known at runtime.
                        bool unknownNestedResult = !sameBlock && IsLocal(n.Id) &&
                            !_scope.Params.Contains(n.Id) && _scope.Locals?.Annotations.ContainsKey(n.Id) != true &&
                            known != null && IsValueTypeName(known.TrimEnd('?')) &&
                            value is CallExpr or NameExpr or AttributeExpr or SubscriptExpr &&
                            (valueType is "dynamic" or "object" or "object?" ||
                             IsUnknownType(valueType) && MaybeLateBound(value));
                        if (unknownNestedResult) valueType = "dynamic";
                        if (Obs != null && valueType != null && known != null && !sameBlock &&
                            (Incompatible(known, valueType) || incompatibleClass || differentFunction || extractsItem || convertsToString ||
                             changesContainer || lateContainerRebinding || changesEmptyContainer || unknownNestedResult ||
                             known == "double" && IsIntegral(valueType) && valueType != "bool" && IsIntConversion(value)))
                            Obs.AddConflict(_scopeKey + "|" + n.Id, IsIntegral(known) && valueType == "double" ? "double" : "dynamic");
                        // total = total + x with a late-bound x on a number variable: the sum may be a float, the variable is late-bound
                        else if (Obs != null && valueType == "dynamic" && (IsNumeric(known) || TupleItemOrMixed(known) != null) &&
                                 value is BinOpExpr vb && ArithmeticOps.Contains(vb.Op))
                            Obs.AddConflict(_scopeKey + "|" + n.Id, "dynamic");
                        // A typed input can be rebound to an expression whose value has no stable CLR type.
                        else if (Obs != null && known != null &&
                            (ClassKeyOfType(known, out _) != null && (valueType == "dynamic" ||
                                 valueType == null && value is BinOpExpr arithmetic && ArithmeticOps.Contains(arithmetic.Op)) ||
                             (IsBytesType(known) || CallableValue(known) && inferredLocal) &&
                                 (valueType is "dynamic" or "object" or "object?" || IsUnknownType(valueType) &&
                                     (MaybeLateBound(value) || CallableValue(known) && value is AttributeExpr or SubscriptExpr)) ||
                             known == "string" && _scope?.Params.Contains(n.Id) == true &&
                                 value is CallExpr or AttributeExpr or SubscriptExpr &&
                                 (IsUnknownType(valueType) || valueType is "dynamic" or "object" or "object?")))
                            Obs.AddConflict(_scopeKey + "|" + n.Id, "dynamic");
                        // (x = int(x) on a float: from here on x is an int, so it gets a new variable too)
                        bool narrows = known == "double" && IsIntegral(valueType) && valueType != "bool";
                        if (valueType != null && (Incompatible(known, valueType) || incompatibleClass || differentFunction || extractsItem || convertsToString || changesContainer || lateContainerRebinding || changesEmptyContainer || narrows) && sameBlock)
                        {
                            string fresh = NewTmp(n.Id + "_");
                            _w.Line($"var {fresh} = {EmitValue(value)};");
                            _blocks.Peek().Renamed.Add(new KeyValuePair<string, string>(n.Id, _renames.TryGetValue(n.Id, out var prev) ? prev : null));
                            _renames[n.Id] = fresh;
                            SetType(n.Id, valueType);
                            return;
                        }
                        bool typed = known != null && known != "dynamic";
                        // A typed storage slot can supply the collection type. An inferred local keeps the
                        // representation of each comprehension, as it does at the original declaration.
                        if (rawValue == null && typed && value is ComprehensionExpr comprehension &&
                            (_scope.Locals?.Annotations.ContainsKey(n.Id) == true || !IsLocal(n.Id) && _moduleFieldTypes.ContainsKey(n.Id)) &&
                            !TypeInference.IsNonePlaceholder(comprehension))
                            rawValue = EmitComprehension(comprehension, known);
                        if (rawValue == null && typed && value is DictExpr mapping && DictTypes(known) != null &&
                            (mapping.Keys.Any(key => key == null) || !IsLocal(n.Id) && _seededModuleMappings.ContainsKey(ModuleFieldKey(n.Id))))
                            rawValue = EmitDict(mapping, targetTyped: true, expectedType: known);
                        // a lambda into a late-bound variable or field: a delegate of dynamic values
                        if (rawValue == null && value is LambdaExpr dl && !typed) { string dtype = EmitLambdaLocal(dl, null, out var dcode); rawValue = $"({dtype}){dcode}"; }
                        _w.Line($"{EmitName(n)} = {rawValue ?? TupleLiteralValue(value, known) ??
                            (typed ? EmitExpr(value, targetTyped: true) : EmitValue(value))};");
                    }
                    return;
                }
            }
        }

        void EmitAssignToSequence(Expr target, Expr value, Stmt stmt, string rawValue)
        {
            {
                {
                    var elts = target is TupleExpr te ? te.Elts : ((ListExpr)target).Elts;
                    int starIdx = elts.FindIndex(e => e is StarredExpr);
                    if (starIdx >= 0) { EmitStarredUnpack(elts, starIdx, value, stmt, rawValue); return; }
                    // a late-bound value (C# cannot deconstruct dynamic) or any other iterable (a, b = range(2) / xs / "ab"):
                    // its items by position, checked for the count
                    string unpackedType = rawValue == null && !(value is TupleExpr) ? IterableType(value) : null;
                    // A specialization can reach a different branch before unpacking. If it
                    // reaches this assignment, Python checks the arity at runtime.
                    if (TupleElementTypes(unpackedType) is List<string> tupleItems && tupleItems.Count != elts.Count ||
                        rawValue == null && value is TupleExpr tuple && tuple.Elts.Count != elts.Count &&
                            !tuple.Elts.Any(item => item is StarredExpr))
                        unpackedType = "dynamic";
                    if (rawValue == null && value is TupleExpr literal &&
                        (HasLateNestedUnpack(elts, InferType(literal)) || NeedsLateUnpackRebinding(elts, InferType(literal), stmt)))
                        unpackedType = "dynamic";
                    if (rawValue == null && !(value is TupleExpr) &&
                        (IsDynamicallyDispatched(value) || value is SubscriptExpr sub && (LateBoundArg(sub.Target) || LateBoundArg(sub.Index))))
                        unpackedType = "dynamic";
                    // a call whose type Typhon cannot tell (it may be dynamic to C#): unpacked by position, which works for any
                    if (unpackedType == null && (rawValue != null && value == null ||
                        rawValue == null && (value is CallExpr or SubscriptExpr or AttributeExpr ||
                            value is NameExpr name && IsLocal(name.Id))))
                        unpackedType = "dynamic";
                    // Python allows a target to be assigned twice in one unpacking; C# does not declare it twice.
                    if (unpackedType == null && elts.Count < 2 ||
                        HasRepeatedUnpackTarget(elts))
                        unpackedType = "dynamic";
                    // An arbitrary Python value stored in a boxed tuple still needs late-bound operations.
                    if (unpackedType is PyTuplePrefix + "object>" or PyTuplePrefix + "object?>")
                        unpackedType = "dynamic";
                    if (unpackedType != null && NeedsLateUnpackRebinding(elts, unpackedType, stmt))
                        unpackedType = "dynamic";
                    if (unpackedType != null && (elts.Count < 2 || unpackedType == "dynamic" || unpackedType == "object" ||
                        HasLateNestedUnpack(elts, unpackedType) ||
                        (TupleElementTypes(unpackedType) == null && !(unpackedType.StartsWith("global::Typhon.Runtime.PyTuple") && elts.Count <= 5) && !HasDeconstruct(unpackedType))))
                    {
                        // a late-bound value (a tuple, a list, a str, a dict at run time): its items by run-time type
                        bool late = IsUnknownType(unpackedType) || unpackedType == "object?";
                        string items = late
                            ? $"{Rt("__iter_dyn")}((object?){Paren(rawValue ?? EmitValue(value))})"
                            : EmitIterable(value);
                        EmitUnpackedItems(elts, stmt, items, late ? "dynamic" : PyType(ElementTypeOf(unpackedType)));
                        return;
                    }
                    bool allInline = elts.All(e => e is NameExpr ne && IsInline(stmt, ne.Id) &&
                        !_scope.Locals.Annotations.ContainsKey(ne.Id) && ConflictType(ne.Id) == null);
                    // best, cand, d0 = None, None, 1: items C# cannot type in a deconstruction (None, a lambda) are assigned one by
                    // one; when a later item reads an earlier target, through temporaries first (Python evaluates the whole tuple)
                    // (attribute targets too: self.a, self.b = {}, 0 gives each field its typed value and records what objects
                    // get assigned from outside their class)
                    if (rawValue == null && value is TupleExpr nt && nt.Elts.Count == elts.Count && !nt.Elts.Any(x => x is StarredExpr) &&
                        elts.All(e => e is NameExpr || e is AttributeExpr) && (nt.Elts.Any(NeedsExplicitType) || elts.Any(e => e is AttributeExpr)))
                    {
                        var targetKeys = new HashSet<string>(elts.Select(e => DottedName(e)).Where(k => k != null));
                        bool reads = nt.Elts.Any(x => { bool r = false; AstWalker.VisitAll(x, nn => { if (nn is NameExpr rn && targetKeys.Contains(rn.Id) || nn is AttributeExpr ra && DottedName(ra) is string rk && targetKeys.Contains(rk)) r = true; }); return r; });
                        if (!reads) { for (int i = 0; i < elts.Count; i++) EmitAssignTo(elts[i], nt.Elts[i], stmt); return; }
                        if (elts.All(e => e is AttributeExpr))
                        {
                            // self.a, self.b = self.b, self.a: all values first
                            var tmps = nt.Elts.Select(x => { string tn = NewTmp("v"); _w.Line($"var {tn} = {EmitValue(x)};"); return tn; }).ToList();
                            for (int i = 0; i < elts.Count; i++) EmitAssignTo(elts[i], nt.Elts[i], stmt, tmps[i]);
                            return;
                        }
                    }
                    // xs[i], xs[-j] = xs[-j], xs[i]: subscript targets (positions from the end are method calls) take the
                    // items of a temporary, left to right, after the whole value is computed (as in Python)
                    if (elts.Any(e => e is SubscriptExpr) && elts.All(e => e is NameExpr || e is SubscriptExpr || e is AttributeExpr) &&
                        (value is TupleExpr || TupleElementTypes(InferType(value)) != null))
                    {
                        string tmp = NewTmp("t");
                        _w.Line($"var {tmp} = {rawValue ?? EmitExpr(value)};");
                        var vparts = value is TupleExpr vtt && vtt.Elts.Count == elts.Count ? vtt.Elts.Select(x => (Expr)x).ToList() : null;
                        for (int i = 0; i < elts.Count; i++)
                        {
                            EmitAssignTo(elts[i], vparts?[i], stmt, $"{tmp}.Item{i + 1}");
                            if (elts[i] is NameExpr tn && IsInline(stmt, tn.Id) && vparts != null) SetType(tn.Id, InferType(vparts[i]));
                        }
                        return;
                    }
                    string valueCode = rawValue ?? EmitExpr(value);
                    if (allInline) _w.Line($"var ({string.Join(", ", elts.Select(e => Esc(((NameExpr)e).Id)))}) = {valueCode};");
                    else _w.Line($"{DeconstructionTarget(target, stmt)} = {valueCode};");
                    if (value is TupleExpr vt && vt.Elts.Count == elts.Count)
                    {
                        for (int i = 0; i < elts.Count; i++)
                            if (elts[i] is NameExpr ne && IsInline(stmt, ne.Id)) SetType(ne.Id, ConflictType(ne.Id) ?? InferType(vt.Elts[i]));
                    }
                    else if (rawValue == null && UnpackPartTypes(InferType(value), elts.Count) is List<string> parts)
                    {
                        // i, u = i_u where i_u is a (long, List<double>): the names get the tuple's element types
                        for (int i = 0; i < elts.Count; i++)
                            if (elts[i] is NameExpr ne && IsInline(stmt, ne.Id)) SetType(ne.Id, ConflictType(ne.Id) ?? parts[i]);
                    }
                    return;
                }
            }
        }

        static bool HasRepeatedUnpackTarget(List<Expr> targets) =>
            targets.SelectMany(NamesIn).GroupBy(name => name).Any(group => group.Count() > 1);

        void EmitUnpackedItems(List<Expr> targets, Stmt stmt, string items, string itemType, HashSet<string> bound = null)
        {
            bound ??= new HashSet<string>();
            string sequence = NewTmp("u");
            _w.Line($"var {sequence} = {Rt("__unpack_items")}({items}, {targets.Count});");
            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                string value = $"{sequence}[{i}]";
                var nested = target is TupleExpr tuple ? tuple.Elts : (target as ListExpr)?.Elts;
                if (nested != null && !nested.Any(x => x is StarredExpr))
                    EmitUnpackedItems(nested, stmt, $"{Rt("__iter_dyn")}((object?){value})", "dynamic", bound);
                else if (target is NameExpr repeated && IsInline(stmt, repeated.Id) && !bound.Add(repeated.Id))
                    _w.Line($"{EmitName(repeated)} = {value};");
                else
                {
                    bool inline = target is NameExpr name && IsInline(stmt, name.Id);
                    bool late = IsUnknownType(itemType) || itemType == "object?";
                    if (inline && late) value = $"(dynamic){Paren(value)}";
                    if (Obs != null && late && !inline && target is NameExpr rebound && IsLocal(rebound.Id) &&
                        !_scope.Params.Contains(rebound.Id) && _scope.Locals?.Annotations.ContainsKey(rebound.Id) != true &&
                        KnownType(rebound.Id) is string original && (IsValueTypeName(original) || original == "string"))
                        Obs.AddConflict(_scopeKey + "|" + rebound.Id, "dynamic");
                    if (late && !inline && target is NameExpr slot &&
                        KnownType(slot.Id) is string type && TupleElementTypes(type) != null)
                        value = $"({type})global::Typhon.Runtime.PyArgs.ConvertArgument((object?){Paren(value)}, typeof({type}))!";
                    EmitAssignTo(target, null, stmt, value);
                    if (inline)
                    {
                        string inlineName = ((NameExpr)target).Id;
                        SetType(inlineName, ConflictType(inlineName) ?? (late ? "dynamic" : itemType));
                    }
                }
            }
        }

        bool NativeReadOnlyAssignment(AttributeExpr member)
        {
            string receiver = InferType(member.Target);
            ClassDef source = member.Target is NameExpr { Id: "self" } && HasSelfInScope() ? _cls?.Def :
                ClassKeyOfType(receiver, out _) is string key ? ClassDefOfKey(key) : null;
            return source != null ? HasNativeBase(source, 0) : HasNativeDescriptor(DotNetMeta(receiver));

            bool HasNativeDescriptor(string metadata) => metadata != null && IsNativePythonClass(metadata) &&
                _r.GetMembers(metadata, member.Name).FirstOrDefault(candidate => !candidate.IsStatic)
                    ?.IsNativeReadOnlyDescriptor == true;

            bool HasNativeBase(ClassDef type, int depth)
            {
                if (depth > 20) return false;
                var resolver = ClassDeclarationResolver(type);
                foreach (var basis in type.Bases)
                    if (resolver.ResolveBase(basis, out var parent, out var metadata) &&
                        (parent != null ? HasNativeBase(parent, depth + 1) : HasNativeDescriptor(metadata)))
                        return true;
                return false;
            }
        }

        void EmitAssignToOther(Expr target, Expr value, Stmt stmt, string rawValue)
        {
            switch (target)
            {
                case AttributeExpr at:
                {
                    if (!_m.IsGdScript && (at.Name == "__class__" || UsesExceptionAttribute(at) || MetaclassMember(at, out _) || TypeObjectMember(at) ||
                        NativeReadOnlyAssignment(at) ||
                        FunctionOfType(InferType(at.Target), out _, out _) || IsTypeParamType(InferType(at.Target)) ||
                        at.Name is ("__name__" or "__qualname__" or "__doc__") && IsUnknownType(InferType(at.Target))) ||
                        at.Target is NameExpr owner && IsClassArgument(owner.Id) || IsInstanceClassDefault(at) || InferType(at.Target) == LocalDataClassType)
                    {
                        string temporary = NewTmp("value");
                        _w.Line($"object? {temporary} = {rawValue ?? EmitLooseValue(value)};");
                        _w.Line($"{Rt("setattr")}((object?){Paren(EmitValue(at.Target))}, {CsString(at.Name)}, {temporary});");
                        return;
                    }
                    var sourceMethodOwner = InstanceMethodOwner(at, out var shadowClass);
                    if (sourceMethodOwner == null) shadowClass = NativePythonInstanceMethodOwner(at);
                    if (sourceMethodOwner != null || shadowClass != null)
                    {
                        if (Obs != null && shadowClass != null)
                            Obs.AddExternal(shadowClass + "|" + at.Name, "dynamic");
                        string temporary = NewTmp("value");
                        _w.Line($"object? {temporary} = {rawValue ?? EmitLooseValue(value)};");
                        _w.Line($"{Rt("setattr")}((object?){Paren(EmitExpr(at.Target))}, {CsString(at.Name)}, {temporary});");
                        return;
                    }
                    if (Obs != null && rawValue == null) RecordExternalAttribute(at, value);
                    if (!_m.IsGdScript && InferType(at.Target) == "dynamic")
                    {
                        string receiver = NewTmp("receiver"), assigned = NewTmp("assigned");
                        string rhs = rawValue ?? BoundMethodValue(value) ?? EmitLooseValue(value);
                        string fresh = rawValue == null && value is DictExpr { Keys.Count: 0 } ? ", freshEmptyDict: true" : "";
                        _w.Line($"{Rt("__setattr_late")}((object?){Paren(rhs)}, (object?){Paren(EmitExpr(at.Target))}, {CsString(at.Name)}, " +
                            $"static ({receiver}, {assigned}) => {receiver}.{Esc(at.Name)} = {assigned}{fresh});");
                        return;
                    }
                    string ft = null;
                    if (at.Target is NameExpr tn && tn.Id == "self" && _cls != null) ft = InferType(at);
                    if (rawValue == null && value is ListExpr spread && spread.Elts.Any(item => item is StarredExpr) &&
                        DotNetStaticMeta(at.Target) != null && InferType(at) is string memberType &&
                        memberType.StartsWith("List<") && memberType.EndsWith(">"))
                    {
                        string element = GenericArg(memberType);
                        var parts = spread.Elts.Select(item => item is StarredExpr star
                            ? $".. global::System.Linq.Enumerable.Cast<{element}>({EmitIterable(star.Value)})"
                            : EmitElementAs(item, element));
                        rawValue = $"[{string.Join(", ", parts)}]";
                    }
                    if (rawValue == null && ft?.StartsWith("global::Typhon.Runtime.deque<") == true &&
                        value is CallExpr deque && deque.Args.All(a => a.Name == "maxlen" && !a.Star && !a.DoubleStar) &&
                        StdlibModuleOf(deque, out string factory) == "Typhon.Stdlib.collections" && factory == "deque")
                        rawValue = EmitEmptyContainer(value, ft, 'q');
                    if (rawValue == null && value is ComprehensionExpr comp && ft != null && ft != "dynamic"
                        && !TypeInference.IsNonePlaceholder(comp))
                        rawValue = EmitComprehension(comp, ft);
                    if (rawValue == null && ft?.StartsWith("OrderedDictionary<", StringComparison.Ordinal) == true &&
                        value is DictExpr mapping && _cls.InferredFieldInitializers.ContainsKey(at.Name))
                        rawValue = EmitDict(mapping, targetTyped: true, expectedType: ft);
                    if (rawValue == null && ft == "HashSet<dynamic>")
                        rawValue = EmitFreshDynamicSet(value);
                    bool lateField = IsUnknownType(ft) || ft == "object?";
                    string lambdaValue = lateField && _cls != null && at.Target is NameExpr { Id: "self" } && value is LambdaExpr lambda
                        ? EmitRuntimeLambda(lambda) : null;
                    string callable = lateField ? BoundMethodValue(value) ??
                        (value is NameExpr builtinName ? BuiltinFunctionAsValue(builtinName) : null) : null;
                    string code = rawValue ?? ModuleOrClassValue(value) ?? lambdaValue ?? callable ??
                        (TypeInference.IsNonePlaceholder(value) && ft != null && ft.StartsWith("List<")
                        ? EmitNonePlaceholder(value, ft) : EmitExpr(value, targetTyped: ft != null && ft != "dynamic"));
                    if (rawValue == null && NarrowingForMember(at, value) is string narrowTo) code = $"checked(({narrowTo})({code}))";
                    _w.Line($"{EmitExpr(at)} = {code};");
                    return;
                }
                case SubscriptExpr sub when HasSourceItemSetter(sub.Target):
                {
                    string key = sub.Index is SliceExpr slice
                        ? $"new global::Typhon.Runtime.PySlice({(slice.Lower == null ? "null" : EmitValue(slice.Lower))}, " +
                          $"{(slice.Upper == null ? "null" : EmitValue(slice.Upper))}, {(slice.Step == null ? "null" : EmitValue(slice.Step))})"
                        : EmitValue(sub.Index);
                    string assigned = rawValue;
                    if (assigned == null)
                    {
                        assigned = NewTmp("assigned");
                        _w.Line($"object? {assigned} = {EmitValue(value)};");
                    }
                    _w.Line($"{Rt("__setitem")}((object?){Paren(EmitValue(sub.Target))}, (object?){Paren(key)}, {assigned});");
                    return;
                }
                case SubscriptExpr sub when sub.Index is SliceExpr sl:
                {
                    // xs[a:b] = ys replaces that part of the list (extended slices need as many values as positions)
                    string tgt = EmitExpr(sub.Target);
                    if (sub.Target is ConstExpr || sub.Target is BinOpExpr || sub.Target is UnaryExpr) tgt = Paren(tgt);
                    string lo = sl.Lower != null ? SliceBound(sl.Lower) : "null", hi = sl.Upper != null ? SliceBound(sl.Upper) : "null";
                    string receiverType = InferType(sub.Target);
                    bool preserveValue = receiverType is null or "dynamic" or "object" or "object?" or "memoryview" or "global::memoryview";
                    string replacement = rawValue ?? (preserveValue ? EmitValue(value) : EmitIterable(value));
                    if (preserveValue)
                    {
                        tgt = $"(object){Paren(tgt)}";
                        replacement = $"(object?){Paren(replacement)}";
                    }
                    _w.Line($"{Rt("setslice")}({tgt}, {lo}, {hi}, {(sl.Step != null ? SliceBound(sl.Step) : "1")}, {replacement});");
                    return;
                }
                case SubscriptExpr sub:
                {
                    if (Obs != null && rawValue == null && ElementKey(sub.Target, out char kind) is string ekey)
                    {
                        string item = PyType(InferType(value)) ?? TypeInference.Unknown;
                        // A seeded dictionary stores actual tuple and delegate objects. A later
                        // write with a different representation cannot enter that CLR value slot.
                        if (_seededModuleMappings.TryGetValue(ekey, out var seed) &&
                            item != seed[1] && item != TypeInference.Pending)
                            item = "dynamic";
                        Obs.AddElement(ekey, TypeInference.IsMappingKind(kind)
                            ? (PyType(InferType(sub.Index)) ?? TypeInference.Unknown) + "→" + (kind == 'c' ? "long" : item)
                            : item);
                    }
                    string et = InferType(sub);
                    // xs[i] = [v] into a list of typed lists: the literal is built with that item type (C# lists are invariant)
                    if (rawValue == null && value is ListExpr sle && sle.Elts.Count > 0 && !sle.Elts.Any(x => x is StarredExpr) && et != null &&
                        et.StartsWith("List<") && !et.Contains("dynamic") && !et.Contains(TypeInference.Pending) && InferType(value) != et)
                        rawValue = $"new {et} {{ {string.Join(", ", sle.Elts.Select(x => EmitElementAs(x, GenericArg(et))))} }}";
                    string receiverType = InferType(sub.Target);
                    ObserveMappingValue(sub.Target, value, receiverType);
                    bool lateTarget = UsesRuntimeSubscriptReceiver(sub.Target, receiverType);
                    if (InferType(sub.Index) == "global::Typhon.Runtime.PySlice" ||
                        (lateTarget || receiverType == null && InferType(sub.Index) == "dynamic") &&
                        (sub.Index is not TupleExpr stk || lateTarget && !stk.Elts.Any(x => x is SliceExpr)))
                    {
                        // (a[x, y] = v: the key is the tuple (x, y))
                        string key = sub.Index is TupleExpr kt && !kt.Parenthesized ? EmitExpr(new TupleExpr { Elts = kt.Elts, Parenthesized = true, Line = kt.Line, Col = kt.Col }) : ModuleOrClassValue(sub.Index) ?? EmitExpr(sub.Index);
                        string assigned = rawValue;
                        if (assigned == null)
                        {
                            assigned = NewTmp("assigned");
                            _w.Line($"object? {assigned} = {EmitValue(value)};");
                        }
                        _w.Line($"{Rt("__setitem")}((object?){Paren(EmitExpr(sub.Target))}, (object?){Paren(key)}, {assigned});");
                        return;
                    }
                    string assignedValue = rawValue ?? ModuleOrClassValue(value) ?? TupleLiteralValue(value, et) ??
                        (et == null || et == "dynamic" ? EmitValue(value) : EmitExpr(value, targetTyped: IsEmptyLiteral(value)));
                    if (_classFieldInitializer && rawValue == null)
                    {
                        string temporary = NewTmp("assigned");
                        _w.Line($"{(et ?? "dynamic")} {temporary} = {assignedValue};");
                        assignedValue = temporary;
                    }
                    _w.Line($"{EmitSubscript(sub, store: true)} = {assignedValue};");
                    return;
                }
                case StarredExpr _:
                    Unsupported(target, "starred assignment targets");
                    return;
                default:
                    Error(target, "cannot assign to this expression");
                    return;
            }
        }

        bool IncompatibleWithNativeClass(string target, string value)
        {
            if (DotNetMeta(target) is not string targetMeta || !IsNativePythonClass(targetMeta) ||
                _r is not RoslynTypeResolver resolver) return false;
            if (DotNetMeta(value) is string valueMeta && IsNativePythonClass(valueMeta))
                return resolver.RuntimeTypeMatches(valueMeta, targetMeta, requireSealed: false) == false;
            return ClassKeyOfType(value?.TrimEnd('?'), out _) is string sourceKey &&
                ClassDefOfKey(sourceKey) is ClassDef source &&
                ProvesSourceClassUnrelatedToNative(source, targetMeta, resolver);
        }

        bool IncompatibleScalarAndClass(string left, string right)
        {
            bool scalarLeft = NumericOrText.Contains(left?.TrimEnd('?'));
            bool scalarRight = NumericOrText.Contains(right?.TrimEnd('?'));
            if (scalarLeft == scalarRight) return false;
            string classType = scalarLeft ? right : left;
            return ClassKeyOfType(classType, out _) != null ||
                DotNetMeta(classType) is string metadata && (IsNativePythonClass(metadata) ||
                    metadata.StartsWith("Typhon.Runtime.", StringComparison.Ordinal) &&
                    _r is RoslynTypeResolver resolver && resolver.IsInstanceType(metadata));
        }

        bool HasSourceItemSetter(Expr expression) =>
            ClassKeyOfType(InferType(expression), out _) is string key &&
            ClassDefOfKey(key) is ClassDef owner && DefinesInHierarchy(owner, "__setitem__");

        string EmitFreshDynamicSet(Expr value)
        {
            if (value is CallExpr { Func: NameExpr { Id: "set" }, Args.Count: 1 } set && !IsShadowed("set") &&
                set.Args[0] is { Name: null, Star: false, DoubleStar: false } arg &&
                InferType(set) != "HashSet<dynamic>")
                return $"{Rt("set")}({Rt("__iter_dyn")}((object?){Paren(EmitExpr(arg.Value))}))";
            if (value is IfExpr conditional)
            {
                if (IsNone(conditional.OrElse) && EmitFreshDynamicSet(conditional.Body) is string body)
                    return $"({Cond(conditional.Test)} ? {body} : null)";
                if (IsNone(conditional.Body) && EmitFreshDynamicSet(conditional.OrElse) is string otherwise)
                    return $"({Cond(conditional.Test)} ? null : {otherwise})";
            }
            return null;
        }

        /// <summary>A call C# binds at run time (a late-bound argument or receiver): its C# type is dynamic.</summary>
        bool IsDynamicallyDispatched(Expr e) =>
            e is CallExpr c && (c.Args.Any(a => InferType(a.Value) == "dynamic" || IsDynamicallyDispatched(a.Value)) ||
                InferType(c.Func) is "dynamic" or "global::System.Type" or "System.Type" ||
                c.Func is AttributeExpr fa && (InferType(fa.Target) == "dynamic" || IsDynamicallyDispatched(fa.Target)) ||
                IsLateRuntimeMethodCall(c, out _));

        /// <summary>Whether a value of this C# type deconstructs into its items (C# tuple syntax); other iterables unpack by position.</summary>
        bool HasDeconstruct(string t) =>
            t.Contains("KeyValuePair<") || t.StartsWith("ValueTuple<") || IsNamedTupleType(t);

        /// <summary>first, *rest, last = xs: the sequence is materialized once, then each target takes its part (Python checks the count).</summary>
        void EmitStarredUnpack(List<Expr> elts, int starIdx, Expr value, Stmt stmt, string rawValue)
        {
            string seq = NewTmp("u");
            _w.Line($"var {seq} = {Rt("list")}({rawValue ?? EmitIterable(value)});");
            int fixedCount = elts.Count - 1;
            _w.Line($"if ({seq}.Count < {fixedCount}) throw new global::System.ArgumentException(\"not enough values to unpack (expected at least {fixedCount}, got \" + {seq}.Count + \")\");");
            string element = rawValue == null ? IterElementType(IterableType(value)) : null;
            string listType = $"List<{(IsUnknownType(element) ? "dynamic" : element)}>";
            for (int i = 0; i < elts.Count; i++)
            {
                if (i != starIdx)
                {
                    EmitAssignTo(elts[i], value, stmt, i < starIdx ? $"{seq}[{i}]" : $"{seq}[{seq}.Count - {elts.Count - i}]");
                    continue;
                }

                Expr target = ((StarredExpr)elts[i]).Value;
                string rest = $"{seq}.GetRange({starIdx}, {seq}.Count - {fixedCount})";
                if (target is NameExpr name)
                {
                    bool inline = IsInline(stmt, name.Id);
                    var annotations = _scope.Locals?.Annotations;
                    bool annotated = annotations?.ContainsKey(name.Id) == true;
                    string known = inline && annotated ? MapType(annotations[name.Id], stmt) : KnownType(name.Id);
                    if (known?.StartsWith("List<", StringComparison.Ordinal) == true && known != listType)
                    {
                        if (Obs != null && !inline && !annotated && IsLocal(name.Id) && !_scope.Params.Contains(name.Id))
                            Obs.AddConflict(_scopeKey + "|" + name.Id, "dynamic");
                        string items = $"global::System.Linq.Enumerable.Cast<{GenericArg(known)}>((global::System.Collections.IEnumerable){rest})";
                        rest = $"{Rt("list")}({items})";
                    }
                    EmitAssignTo(target, value, stmt, rest);
                    if (inline) SetType(name.Id, ConflictType(name.Id) ?? (annotated ? known : listType));
                }
                else EmitAssignTo(target, value, stmt, rest);
            }
        }

        /// <summary>'var x = null' / 'var x = []' have no natural type in C#.</summary>
        static bool NeedsExplicitType(Expr value)
        {
            if (value is ConstExpr c && c.Kind == ConstKind.None) return true;
            if (value is LambdaExpr) return true;
            if (value is ListExpr l && l.Elts.Count == 0) return true;
            if (value is DictExpr d && d.Keys.Count == 0) return true;
            return false;
        }

        string DeconstructionTarget(Expr target, Stmt stmt)
        {
            switch (target)
            {
                case NameExpr n:
                    if (IsInline(stmt, n.Id))
                    {
                        string type = _scope.Locals.Annotations.TryGetValue(n.Id, out var ann) ? MapType(ann, stmt) : ConflictType(n.Id);
                        if (type != null) SetType(n.Id, type);
                        return (type ?? "var") + " " + Esc(n.Id);
                    }
                    return EmitName(n);
                case TupleExpr t: return "(" + string.Join(", ", t.Elts.Select(e => DeconstructionTarget(e, stmt))) + ")";
                case ListExpr l: return "(" + string.Join(", ", l.Elts.Select(e => DeconstructionTarget(e, stmt))) + ")";
                default: return EmitExpr(target);
            }
        }

        static readonly Dictionary<string, string> AugHelpers = new Dictionary<string, string>
        {
            ["/"] = "truediv", ["//"] = "floordiv", ["**"] = "pow", ["%"] = "mod", ["<<"] = "lshift", [">>"] = "rshift",
        };

        string RuntimeAugmentedValue(string current, string right, string op) => op switch
        {
            "+" => $"{Rt("__iadd")}({current}, {right})",
            "*" => $"{Rt("mul")}({current}, {right})",
            "@" => $"{current}.__matmul__({right})",
            _ => AugHelpers.TryGetValue(op, out var helper)
                ? $"{Rt(helper)}({current}, {right})" : $"({current} {op} {Paren(right)})",
        };

        void EmitAugAssign(AugAssignStmt a)
        {
            if (a.Target is AttributeExpr member)
            {
                bool pythonAttribute = member.Target is NameExpr owner && IsClassArgument(owner.Id) || IsInstanceClassDefault(member) ||
                    !_m.IsGdScript && (TypeObjectMember(member) || MetaclassMember(member, out _));
                bool lateReceiver = !pythonAttribute && !_m.IsGdScript && InferType(member.Target) == "dynamic" &&
                    IsUnknownType(InferType(member));
                if (pythonAttribute || lateReceiver)
                {
                    string receiver = NewTmp("receiver"), name = CsString(member.Name);
                    _w.Line($"object? {receiver} = {EmitValue(member.Target)};");
                    if (lateReceiver)
                    {
                        _w.Line($"if ({Rt("__uses_python_attribute_setter")}({receiver}, {name}))");
                        _w.Open();
                    }
                    string current = $"{Rt("getattr")}({receiver}, {name})";
                    string combined = RuntimeAugmentedValue(current, EmitExpr(a.Value), a.Op);
                    _w.Line($"{Rt("setattr")}({receiver}, {name}, (object?){Paren(combined)});");
                    if (!lateReceiver) return;

                    _w.Close();
                    _w.Line("else");
                    _w.Open();
                    EmitAugAssignStorage(a, $"((dynamic){receiver}).{Esc(member.Name)}");
                    _w.Close();
                    return;
                }
            }
            EmitAugAssignStorage(a);
        }

        void EmitAugAssignStorage(AugAssignStmt a, string clrTarget = null)
        {
            // d[k] += v on a late-bound container: read, combine, write back (the container and key evaluated once)
            if (a.Target is SubscriptExpr ds && ds.Index is not SliceExpr &&
                (UsesRuntimeSubscriptReceiver(ds.Target, InferType(ds.Target)) || UsesDictMissingLookup(InferType(ds.Target))) &&
                (ds.Index is not TupleExpr indices || !indices.Elts.Any(index => index is SliceExpr)))
            {
                string c = NewTmp("c"), k = NewTmp("k");
                _w.Line($"object? {c} = {EmitExpr(ds.Target)}, {k} = {ModuleOrClassValue(ds.Index) ?? EmitExpr(ds.Index)};");
                string cur = $"{Rt("__getitem")}({c}, {k})", val = EmitExpr(a.Value);
                string combined = RuntimeAugmentedValue(cur, val, a.Op);
                _w.Line($"{Rt("__setitem")}({c}, {k}, (object?){Paren(combined)});");
                return;
            }
            string lateRead = null, lateWrite = null;
            if (a.Target is NameExpr nameTarget)
            {
                if (LateClassSlot(nameTarget.Id) is string classStorage)
                {
                    lateRead = EmitLateClassName(nameTarget.Id, classStorage);
                    lateWrite = Esc(nameTarget.Id);
                }
                else if (!IsLocal(nameTarget.Id) && _lateModuleFields.Contains(nameTarget.Id))
                {
                    lateRead = EmitNameRead(nameTarget);
                    lateWrite = EmitName(nameTarget);
                }
            }
            string target = clrTarget ?? (lateRead == null ? EmitExpr(a.Target) : NewTmp("updated"));
            if (lateRead != null)
                _w.Line($"dynamic? {target} = {lateRead};");
            string value = EmitExpr(a.Value);
            string tt = InferType(a.Target), vt = InferType(a.Value);
            if (Obs != null && _cls != null && a.Target is AttributeExpr { Target: NameExpr { Id: "self" } } field &&
                ArithmeticOps.Contains(a.Op) && (a.Op == "/" || vt is "double" or "dynamic") &&
                CollectImplicitFields(_cls.Def).TryGetValue(field.Name, out var declaration) && declaration.Key == null &&
                IsNumeric(PyType(InferType(declaration.Value.Value))))
                Obs.AddExternal(TypeInference.ClassKey(_m, _cls.Name) + "|" + field.Name, vt == "dynamic" ? "dynamic" : "double");
            // Concatenation rebinds an immutable tuple to a different shape.
            if (Obs != null && a.Op == "+" && a.Target is NameExpr tupleName &&
                TupleElementTypes(tt) != null && (a.Value is TupleExpr || TupleElementTypes(vt) != null || vt == "dynamic" ||
                    vt?.StartsWith(PyTuplePrefix) == true))
                Obs.AddConflict(_scopeKey + "|" + tupleName.Id, "dynamic");
            // n += 0.5 / n /= 2 on an int variable: it becomes a float
            if (Obs != null && a.Target is NameExpr an && IsIntegral(tt) && tt != "bool" && (a.Op == "/" || vt == "double" && ArithmeticOps.Contains(a.Op)))
                Obs.AddConflict(_scopeKey + "|" + an.Id, "double");
            // n += x with a late-bound x: the result may be a float (or anything): the variable is late-bound too
            else if (Obs != null && a.Target is NameExpr an2 && IsNumeric(tt) && vt == "dynamic" && ArithmeticOps.Contains(a.Op))
                Obs.AddConflict(_scopeKey + "|" + an2.Id, "dynamic");
            // sets and dicts update in place: s |= t, s -= t, s &= t, s ^= t, d |= e
            if (IsSetType(tt) && (a.Op == "|" || a.Op == "-" || a.Op == "&" || a.Op == "^"))
            {
                string method = a.Op == "|" ? "update" : a.Op == "-" ? "difference_update" : a.Op == "&" ? "intersection_update" : "symmetric_difference_update";
                _w.Line($"{target}.{method}({EmitIterable(a.Value)});");
                return;
            }
            if (IsDictType(tt) && a.Op == "|")
            {
                if (LateBoundArg(a.Value) || vt == "object?" || tt.Contains("dynamic"))
                    _w.Line($"global::Typhon.Runtime.Builtins.update((global::System.Collections.IDictionary){Paren(target)}, (object?){Paren(EmitLooseValue(a.Value))});");
                else _w.Line($"{target}.update({value});");
                return;
            }
            // xs += [...] on a list that started empty: its element types
            if (Obs != null && a.Op == "+" && ElementKey(a.Target, out char lkind) is string lkey && (lkind == 'l' || lkind == 'q'))
                Obs.AddElement(lkey, a.Value is ConstExpr ls && ls.Kind == ConstKind.Str || vt == "string" ? "string" : PyType(ElementTypeOf(vt)) ?? TypeInference.Unknown);
            // d[k] += x / counts[word] += 1 on a container that started empty: the key (and value) types
            if (Obs != null && a.Target is SubscriptExpr asub && ElementKey(asub.Target, out char akind) is string akey && TypeInference.IsMappingKind(akind))
                Obs.AddElement(akey, (PyType(InferType(asub.Index)) ?? TypeInference.Unknown) + "→" + (akind == 'c' ? "long" : PyType(vt) ?? TypeInference.Unknown));
            if (vt == "bool" && ArithmeticOps.Contains(a.Op)) value = $"({Paren(value)} ? 1L : 0L)";
            if (_big && vt == TypeInference.BigInt && tt is ("double" or "float") && ArithmeticOps.Contains(a.Op))
                value = $"{Rt("@float")}((object){Paren(value)})";
            if ((a.Op == "//" || a.Op == "%") && PowerOfTwoExponent(a.Value) > 0 && IsIntegral(InferType(a.Target)))
                _w.Line($"{target} = {EmitBinOp(new BinOpExpr { Left = a.Target, Op = a.Op, Right = a.Value, Line = a.Line, Col = a.Col })};");
            else if (AugHelpers.TryGetValue(a.Op, out var helper)) _w.Line($"{target} = {Rt(helper)}({target}, {value});");
            else if (a.Op == "@") _w.Line($"{target} = {target}.__matmul__({value});");
            // list += iterable mutates the list in place (aliases see it), whatever the iterable is
            else if (a.Op == "+" && (IsListy(a.Target) || tt != null && tt.StartsWith("List<")))
            {
                // (items of another type, e.g. List<dynamic> += List<long>: converted one by one)
                string te = ElementTypeOf(tt), ve = a.Value is ConstExpr vs && vs.Kind == ConstKind.Str || vt == "string" ? "string" : ElementTypeOf(vt);
                bool cast = te != null && ve != null && te != ve && ve != TypeInference.Pending && te != TypeInference.Pending;
                // the static call: an extension method cannot be dispatched dynamically (a late-bound value in the list)
                _w.Line(cast ? $"{Rt("__extend_cast")}({target}, {EmitIterable(a.Value)});" : $"global::Typhon.Runtime.Builtins.extend({target}, {EmitIterable(a.Value)});");
            }
            else if (a.Op == "+" && tt?.StartsWith(PyTuplePrefix) == true &&
                (a.Value is TupleExpr || HomogeneousTupleItem(vt) != null || TupleElementTypes(vt) != null))
                _w.Line($"{target} += {EmitAsPyTuple(a.Value, tt)};");
            else if (a.Op == "+" && tt == "dynamic" && (!IsNumeric(vt) || _big))
                _w.Line($"{target} = {Rt("__iadd")}({target}, {value});");
            // String repetition returns a new string, including when a late-bound count is rebound to it.
            else if (a.Op == "*" && a.Target is NameExpr &&
                (tt == "dynamic" && vt == "string" || tt == "string" && (IsIntegral(vt) || vt == "dynamic")))
                _w.Line($"{target} = {Rt("mul")}({target}, {value});");
            else _w.Line($"{target} {a.Op}= {value};");
            if (lateWrite != null) _w.Line($"{lateWrite} = {target};");
        }

        void EmitAnnAssign(AnnAssignStmt a)
        {
            // x: list = [] / freq: defaultdict = defaultdict(int): a bare container annotation adds nothing, the value decides
            if (a.Target is NameExpr bn && a.Value != null && TypeInference.IsBareContainer(a.Annotation))
            {
                EmitAssignTo(a.Target, a.Value, a);
                return;
            }
            if (a.Target is NameExpr n)
            {
                string type = MapType(a.Annotation, a);
                string InitialValue() => a.Value switch
                {
                    null => "default",
                    ComprehensionExpr comprehension => EmitComprehension(comprehension, type),
                    DictExpr mapping when IsDictType(type) => EmitDict(mapping, targetTyped: true, expectedType: type),
                    _ => TupleLiteralValue(a.Value, type) ?? EmitExpr(a.Value, targetTyped: type != "dynamic"),
                };
                if (IsInline(a, n.Id))
                {
                    _w.Line($"{type} {Esc(n.Id)} = {InitialValue()};");
                    SetType(n.Id, type);
                }
                else if (a.Value != null) _w.Line($"{EmitName(n)} = {InitialValue()};");
                return;
            }
            if (a.Target is AttributeExpr at)
            {
                if (a.Value != null)
                {
                    if (at.Target is NameExpr owner && IsClassArgument(owner.Id) || IsInstanceClassDefault(at) ||
                        !_m.IsGdScript && (UsesExceptionAttribute(at) || TypeObjectMember(at) || MetaclassMember(at, out _)))
                        EmitAssignTo(at, a.Value, a);
                    else _w.Line($"{EmitExpr(at)} = {EmitExpr(a.Value, targetTyped: true)};");
                }
                return;
            }
            Unsupported(a, "this annotated assignment target");
        }
    }
}
