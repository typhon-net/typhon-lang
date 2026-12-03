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
    // Statements: blocks, expression statements, return/raise, if, del, try and with.
    internal sealed partial class ModuleEmitter
    {
        readonly Dictionary<string, string> _renames = new Dictionary<string, string>();

        bool IsInline(Node stmt, string name) => _scope?.Locals != null && _scope.Locals.IsInline(stmt, name);

        /// <summary>Per block being emitted: the names it declares, and the renames (rebinding to another type) to undo at its end.</summary>
        sealed class BlockFrame
        {
            public readonly HashSet<string> Declared = new HashSet<string>();
            public readonly List<KeyValuePair<string, string>> Renamed = new List<KeyValuePair<string, string>>();
        }

        readonly Stack<BlockFrame> _blocks = new Stack<BlockFrame>();

        void EmitBlockStatements(List<Stmt> stmts, string nonNegativeUntilAssigned = null, IEnumerable<string> preDeclared = null, string narrowed = null)
        {
            var frame = new BlockFrame();
            if (preDeclared != null) foreach (var p in preDeclared) frame.Declared.Add(p);
            _blocks.Push(frame);
            // a name known non-negative on entry (while i < j: ... j > i >= 0) stays so up to the first statement that rebinds it;
            // likewise an optional value known to be there (if x is not None:)
            bool guarding = nonNegativeUntilAssigned != null && _nonNegative.Add(nonNegativeUntilAssigned);
            bool narrowing = narrowed != null && _narrowed.Add(narrowed);
            List<string> survivingGuards = null;
            foreach (var s in stmts)
            {
                if (guarding && BindsName(s, nonNegativeUntilAssigned)) { _nonNegative.Remove(nonNegativeUntilAssigned); guarding = false; }
                if (narrowing && BindsName(s, narrowed)) { _narrowed.Remove(narrowed); narrowing = false; }
                if (survivingGuards != null)
                    for (int index = survivingGuards.Count - 1; index >= 0; index--)
                    {
                        string name = survivingGuards[index];
                        if (!BindsName(s, name)) continue;
                        _narrowed.Remove(name);
                        survivingGuards.RemoveAt(index);
                    }
                EmitStmt(s);
                if (s is IfStmt { OrElse.Count: 0 } guard &&
                    NarrowedBy(guard.Test, whenTrue: false) is string nonNull && !CanFallThrough(guard.Body) &&
                    _narrowed.Add(nonNull))
                    (survivingGuards ??= new List<string>()).Add(nonNull);
            }
            if (survivingGuards != null)
                foreach (string name in survivingGuards) _narrowed.Remove(name);
            if (guarding) _nonNegative.Remove(nonNegativeUntilAssigned);
            if (narrowing) _narrowed.Remove(narrowed);
            _blocks.Pop();
            for (int i = frame.Renamed.Count - 1; i >= 0; i--)
            {
                var kv = frame.Renamed[i];
                if (kv.Value == null) _renames.Remove(kv.Key); else _renames[kv.Key] = kv.Value;
            }
        }

        void Declared(string name) { if (_blocks.Count > 0) _blocks.Peek().Declared.Add(name); }

        /// <summary>Can a value of type v not be stored in a variable of type t? (only clear cases: Python value types that differ)</summary>
        internal static bool Incompatible(string t, string v)
        {
            if (t == null || v == null || t == v || t == "dynamic" || v == "dynamic" || t == "object" || t == TypeInference.Pending || v == TypeInference.Pending) return false;
            if (IsIntegral(t) && IsIntegral(v) || t == "double" && IsIntegral(v) || t == v + "?") return false;
            if (t.StartsWith("List<") && v.StartsWith("IEnumerable<")) return true;
            if (t.StartsWith(PyGeneratorPrefix) && (v.StartsWith("IEnumerable<") || v.StartsWith("global::Typhon.Runtime.PyIterator<"))) return true;
            bool Plain(string x) => IsIntegral(x) || PrimitiveCsTypes.Contains(x) || x.StartsWith("List<") || x.StartsWith("HashSet<") || IsDictType(x) || TupleElementTypes(x) != null ||
                                    x is "global::Typhon.Runtime.PyAttrDict" or "global::Typhon.Runtime.PyBytes" or "global::Typhon.Runtime.PyByteArray" or "global::memoryview" or "memoryview" ||
                                    x is "global::System.Type" or "System.Type" ||
                                    x is "global::Typhon.Stdlib.re.Match" or "global::Typhon.Stdlib.re.BytesMatch" ||
                                    x.StartsWith("global::Typhon.Runtime.PyTuple<") || x.StartsWith("global::Typhon.Runtime.PyIterator<");
            return Plain(t.TrimEnd('?')) && Plain(v.TrimEnd('?'));
        }

        void EmitBlock(List<Stmt> stmts, string prologue = null, string nonNegativeUntilAssigned = null, string narrowed = null)
        {
            _w.Open();
            if (prologue != null) _w.Line(prologue);
            EmitBlockStatements(stmts, nonNegativeUntilAssigned, narrowed: narrowed);
            _w.Close();
        }

        void EmitStmt(Stmt s)
        {
            LineDirective(s);
            if (!_dry && _p.EmitsSignalChecks && s is not GlobalStmt && s.Line > 0)
                _w.Line("global::Typhon.Stdlib._signal.Poll();");
            if (_scope?.TraceToken is string trace && s is not GlobalStmt && s.Line > 0)
                _w.Line($"{trace}.Line({s.Line});");
            switch (s)
            {
                case ExprStmt e: EmitExprStmt(e); break;
                case AssignStmt a: EmitAssign(a); break;
                case AugAssignStmt a: EmitAugAssign(a); break;
                case AnnAssignStmt a: EmitAnnAssign(a); break;
                case PassStmt _: break;
                case BreakStmt _:
                    // leaving a loop that has an 'else' marks it as broken out of, so its else block is skipped
                    if (_breakFlags.Count > 0 && _breakFlags.Peek() != null) _w.Line($"{_breakFlags.Peek()} = true;");
                    _w.Line("break;");
                    break;
                case ContinueStmt _: _w.Line("continue;"); break;
                case ReturnStmt r: EmitReturn(r); break;
                case RaiseStmt r: EmitRaise(r); break;
                case GlobalStmt _: break;
                case ImportStmt _:
                case ImportFromStmt _: EmitProjectImports(s); break;
                case AssertStmt a when a.Msg == null && IsTestModule && _scope != null && AssertWithValues(a): break;
                case AssertStmt a:
                    _w.Line($"if (!{Paren(Cond(a.Test))}) throw new global::Typhon.Runtime.AssertionError({(a.Msg != null ? "str(" + EmitExpr(a.Msg) + ")" : "\"assertion failed\"")});");
                    break;
                case DelStmt d: EmitDel(d); break;
                case IfStmt i: EmitIf(i, isElif: false); break;
                case WhileStmt w:
                {
                    string flag = LoopElseFlag(w.OrElse, w.Body);
                    _w.Line($"while ({Cond(w.Test)})");
                    _breakFlags.Push(flag);
                    EmitBlock(w.Body, nonNegativeUntilAssigned: WhileGuardedName(w.Test), narrowed: NarrowedBy(w.Test, whenTrue: true));
                    _breakFlags.Pop();
                    EmitLoopElse(w.OrElse, flag);
                    break;
                }
                case ForStmt f: EmitFor(f); break;
                case MatchStmt m: EmitMatch(m); break;
                case TryStmt t: EmitTry(t); break;
                case WithStmt w: EmitWith(w); break;
                case FunctionDef f when _classFieldInitializer && _cls.ClassBodyImplementations.TryGetValue(f, out string implementation):
                    var capturedDefaults = f.Params.Where(CapturesClassBodyDefault)
                        .Select(parameter => new Arg { Name = parameter.Name, Value = parameter.Default }).ToList();
                    string defaults = capturedDefaults.Count > 0 ? ", " + KeywordArgs(capturedDefaults) : "";
                    string classFunction = $"global::Typhon.Runtime.PyClassDescriptors.ClassBodyFunction(" +
                        $"typeof({_cls.CsSelfType}), {CsString(f.Name)}, {CsString(implementation)}{defaults})";
                    if (f.Name == "__new__")
                        classFunction = $"{Rt("staticmethod")}({classFunction})";
                    else if (f.Decorators.Count == 1)
                        classFunction = $"{Rt("__invoke")}((object?){Paren(EmitValue(f.Decorators[0]))}, [{classFunction}])";
                    _w.Line($"{Esc(f.Name)} = {classFunction};");
                    break;
                case FunctionDef f: EmitLocalFunction(f); break;
                case ClassBodyInitialization initialization:
                    EmitClassInitialization(initialization.Definition);
                    break;
                case ConditionalClassBinding binding:
                    if (_conditionalClassDefaults.TryGetValue(binding.Definition, out var initializers))
                        foreach (var initialize in initializers) EmitStmt(initialize);
                    if (!_m.IsGdScript)
                        EmitClassInitialization(binding.Definition);
                    _w.Line($"{ClassActivation(binding.Definition)} = true;");
                    if (_m.RuntimeCodeMode != null)
                        _w.Line($"__typhon_execution.Export({CsString(binding.Definition.Name)}, {ClassTypeValue(Esc(binding.Definition.Name), binding.Definition)});");
                    break;
                case ClassDef c: EmitLocalDataClass(c); break;
                default: Unsupported(s, s.GetType().Name); break;
            }
        }

        void EmitExprStmt(ExprStmt e)
        {
            if (_scope?.DisplaysExpressionValues == true && e.Value is not CallExpr { Func: NameExpr { Id: "__typhon_export" } })
            {
                _w.Line($"global::Typhon.Runtime.Builtins.__display_runtime_result({EmitExpr(e.Value)});");
                return;
            }
            if (e.Value is CallExpr fallbackCall && fallbackCall.Func is AttributeExpr fallback && UsesNativeInheritedFallback(fallback))
            {
                _w.Line(InvokeLogicalMethod(fallback, $"(object?){Paren(EmitValue(fallback.Target))}", fallbackCall.Args) + ";");
                return;
            }
            if (e.Value is CallExpr positionalCall && NativeInstancePositionalOnly(positionalCall) is AttributeExpr positionalMethod)
            {
                _w.Line(InvokeLogicalMethod(positionalMethod, $"(object?){Paren(EmitValue(positionalMethod.Target))}", positionalCall.Args) + ";");
                return;
            }
            // d.sort() / d.append(x) on a late-bound value as a statement: the method may return nothing (void), so an if
            // statement, not a conditional expression, chooses between the runtime's method and the object's own
            // (also on an attribute of a value whose type is not known: late-bound in C# then too, pred_info.successors.append(x))
            if (e.Value is CallExpr dc && dc.Func is AttributeExpr dm &&
                LateRuntimeMethodReceiver(dm.Target, dc.Args, statement: true) &&
                !(dm.Target is NameExpr dmn && (ModuleRef(dmn.Id) != null || _dotnetAliases.ContainsKey(dmn.Id) || TryResolveType(dmn.Id, 0, out _, out _))) &&
                !(dm.Target is CallExpr dsc && dsc.Func is NameExpr dsn && dsn.Id == "super") && !dc.Args.Any(a => a.Star || a.DoubleStar) &&
                IsRuntimeMethod(dm.Name, dc.Args) && !LateCallableSourceProperty(dm))
            {
                if (Obs != null) RecordCall(CallTarget(dc, out _), dc.Args);
                // Match expression dispatch: a late receiver may have its own method
                // even when a built-in method with the same name cannot accept these arguments.
                if (!HasCompatibleRuntimeExtension(dm.Name, dc.Args))
                {
                    _w.Line(InvokeLogicalMethod(dm, $"(object?){Paren(EmitExpr(dm.Target))}", dc.Args) + ";");
                    return;
                }
                string r = NewTmp("r");
                string rest = EmitArgs(dc.Args, dynamicCall: true);
                string dataCall = CouldCallSourceDataAttribute(dm.Name)
                    ? $"else if ({Rt("__uses_python_data_attribute")}((object?){r}, {CsString(dm.Name)})) " +
                        InvokeLogicalMethod(dm, $"(object?){r}", dc.Args) + "; "
                    : "";
                _w.Line($"{{ dynamic {r} = {EmitExpr(dm.Target)}; if ({Rt("__uses_builtin_method")}({r}, {CsString(dm.Name)})) global::Typhon.Runtime.Builtins.{Esc(dm.Name)}({r}{(rest.Length > 0 ? ", " : "")}{rest}); {dataCall}else {r}.{Esc(dm.Name)}({rest}); }}");
                return;
            }
            switch (e.Value)
            {
                case IfExpr conditional:
                    _w.Line($"if ({Cond(conditional.Test)})");
                    EmitBlock(new List<Stmt> { new ExprStmt { Value = conditional.Body, Line = conditional.Body.Line, Col = conditional.Body.Col } });
                    _w.Line("else");
                    EmitBlock(new List<Stmt> { new ExprStmt { Value = conditional.OrElse, Line = conditional.OrElse.Line, Col = conditional.OrElse.Col } });
                    return;
                case ConstExpr c when c.Kind == ConstKind.Str || c.Kind == ConstKind.Ellipsis: return; // docstring / ...
                case YieldExpr y:
                    if (y.From && _scope?.AsyncForm == true) _w.Line(StripParens(EmitExpr(y)) + ";");
                    else if (y.From) Unsupported(y, "'yield from' outside a synchronous generator");
                    else EmitYieldValue(y);
                    return;
                // Mapping.register(Context) / _collections_abc.Sequence.register(X): a virtual subclass of an ABC of the typing-only
                // modules; nothing at run time in Typhon
                case CallExpr rc when rc.Func is AttributeExpr ra && ra.Name == "register" && DottedName(ra.Target) is string rdn && !IsLocal(rdn.Split('.')[0]) &&
                                      (_typingOnlyNames.Contains(rdn.Split('.')[0]) ||
                                       // (Complex.register(complex) on a Typhon ABC that defines no register of its own)
                                       TryResolveType(rdn, 0, out _, out var regClass) && regClass != null &&
                                       !HasVirtualSubclasses(regClass) && !DefinesInHierarchy(regClass, "register")):
                    return;
                case CallExpr _:
                case AwaitExpr _:
                    _statementCall = e.Value as CallExpr;
                    string call = StripParens(EmitExpr(e.Value));
                    // A translated call can be a C# test expression, which still runs for side effects.
                    if (call.StartsWith("(") && InferType(e.Value) == "bool")
                        EmitDiscardedValue(call);
                    else
                        _w.Line(call + ";");
                    _statementCall = null;
                    return;
                default:
                    EmitDiscardedValue(EmitExpr(e.Value));
                    return;
            }
        }

        // A generated local keeps the evaluation independent of any Python binding named "_".
        void EmitDiscardedValue(string value) =>
            _w.Line($"{(value == "null" ? "object?" : "var")} {NewTmp("ignored")} = {value};");

        static string StripParens(string code)
        {
            if (code.StartsWith("(await ") && code.EndsWith(")")) return code.Substring(1, code.Length - 2);
            return code;
        }


        bool KnownNoneResult(CallExpr call)
        {
            if (ConditionalClassReference(call.Func) || TryTypeExpr(call.Func, out _)) return false;
            if (TryBaseQualifiedMember(call, out var member, out var targetClass, out var targetMeta, out bool directBase) &&
                directBase && call.Args.All(argument => !argument.Star && !argument.DoubleStar) &&
                BaseQualifiedNativeOverloads(targetClass, targetMeta, member.Name) is { Count: > 0 } inheritedOverloads)
                return inheritedOverloads.All(method => method.ReturnsVoid);
            if (!_m.IsGdScript && _cls != null && !IsShadowed("super") &&
                call.Func is AttributeExpr { Target: CallExpr { Func: NameExpr { Id: "super" }, Args.Count: 0 } } inherited &&
                InheritedDotNetOverloads(_cls.Def, inherited.Name, fromSuper: true) is { Count: > 0 } baseOverloads)
                return baseOverloads.All(method => method.ReturnsVoid);
            if (TyphonCallee(call, out _) is not FunctionDef callee)
                return DotNetOverloads(call) is { Count: > 0 } overloads && overloads.All(method => method.ReturnsVoid);
            if (callee.IsAsync ||
                _p.Modules.Values.Any(module => module.Ast?.MethodDecorators.ContainsKey(callee) == true) ||
                AstWalker.ContainsOutsideNestedScopes(callee.Body, node => node is YieldExpr))
                return false;
            if (call.Func is AttributeExpr attribute)
            {
                if (InstanceMethodMayBeShadowed(attribute)) return false;
                var receiver = attribute.Target is NameExpr { Id: "self" } ? _cls?.Def :
                    ClassKeyOfType(InferType(attribute.Target), out _) is string key ? ClassDefOfKey(key) : null;
                if (receiver != null && FamilyReturnsValue(receiver, callee.Name)) return false;
            }
            return IsNone(callee.Returns) || callee.Returns == null &&
                !AstWalker.ContainsOutsideNestedScopes(callee.Body, node => node is ReturnStmt { Value: not null } result && !IsNone(result.Value)) &&
                (CanFallThrough(callee.Body) || AstWalker.ContainsOutsideNestedScopes(callee.Body, node => node is ReturnStmt));
        }

        void EmitReturn(ReturnStmt r)
        {
            if (_scope != null && _scope.IsGenerator)
            {
                // return v: the value StopIteration carries (next(), send(), yield from)
                if (_scope.AsyncForm)
                {
                    _w.Line(r.Value != null && !IsNone(r.Value) ? $"return (object?){Paren(EmitValue(r.Value))};" : "return null;");
                    return;
                }
                if (r.Value != null && !IsNone(r.Value))
                {
                    if (_scope.ReceivesValues) _w.Line($"{GenVar}.__return = (object?){Paren(EmitValue(r.Value))};");
                    else Unsupported(r, "returning a value from a generator");
                }
                _w.Line("yield break;");
                return;
            }
            string rt = _scope?.ReturnType;
            string bound = rt is null or "dynamic" or "object" ? BoundMethodValue(r.Value) : null;
            var call = r.Value as CallExpr;
            bool returnsNone = call != null && KnownNoneResult(call);
            if (Obs != null && rt?.StartsWith("List<", StringComparison.Ordinal) == true &&
                ElementKey(r.Value, out char kind) is string key && kind == 'l' && !UnsureType(GenericArg(rt)))
                Obs.AddExpectedElement(key, GenericArg(rt));
            if (Obs != null && _retKey != null)
                Obs.AddReturn(_retKey, r.Value == null || IsNone(r.Value) || returnsNone ? TypeInference.NoneType :
                    bound != null ? "dynamic" : PyType(InferType(r.Value)) ?? TypeInference.Unknown);
            if (r.Value == null || IsNone(r.Value))
            {
                _w.Line(rt is null or "void" ? "return;" : "return null;");
                return;
            }
            if (bound != null) { _w.Line($"return {ProfileReturn(bound)};"); return; }
            if (returnsNone)
            {
                EmitExprStmt(new ExprStmt { Value = call });
                _w.Line(rt is null or "void" ? "return;" : $"return {ProfileReturn("null")};");
                return;
            }
            string result = TupleLiteralValue(r.Value, rt) ?? FrozenSetReturn(r.Value, rt) ??
                (r.Value is ComprehensionExpr comprehension ? EmitComprehension(comprehension, rt) :
                    rt == "dynamic" && r.Value is LambdaExpr lambda ? EmitRuntimeLambda(lambda) :
                    EmitExpr(r.Value, targetTyped: rt != null && rt != "dynamic" && rt != "void"));
            _w.Line($"return {ProfileReturn(result)};");

            string ProfileReturn(string value)
            {
                if (rt == "void") return value;
                if (_scope?.TraceToken is string trace)
                    value = $"global::Typhon.Runtime.PyTracing.Return<{rt ?? "dynamic"}>({trace}, {value})";
                return _scope?.ProfileToken is string profile
                    ? $"global::Typhon.Runtime.PyProfiling.Result<{rt ?? "dynamic"}>({profile}, {value})" : value;
            }
        }

        string FrozenSetReturn(Expr value, string targetType)
        {
            if (targetType?.StartsWith("IReadOnlySet<") != true ||
                value is not CallExpr { Func: NameExpr { Id: "frozenset" }, Args.Count: 1 } call ||
                IsShadowed("frozenset") || call.Args[0].Name != null || call.Args[0].Star || call.Args[0].DoubleStar)
                return null;
            string itemType = GenericArg(targetType);
            if (ElementTypeOf(InferType(call)) == itemType) return null;
            string iterable = $"{Rt("__iter_dyn")}((object?){Paren(EmitValue(call.Args[0].Value))})";
            return $"{Rt("frozenset")}<{itemType}>(global::System.Linq.Enumerable.Cast<{itemType}>({iterable}))";
        }

        bool IsTestModule => _staticTypes.Contains("Typhon.Stdlib.pytest") || _dotnetAliases.ContainsValue("Typhon.Stdlib.pytest");

        /// <summary>
        /// assert a == b in a test module: both sides are evaluated once into temporaries, so a failure can report their
        /// values as pytest does (assert 4 == 5). False (nothing emitted) when the operands' types are not known.
        /// </summary>
        bool AssertWithValues(AssertStmt a)
        {
            if (!(a.Test is CompareExpr ce) || ce.Ops.Count != 1) return false;
            string lt = InferType(ce.Left), rt = InferType(ce.Comparators[0]);
            if (lt == null || rt == null || lt == TypeInference.Pending || rt == TypeInference.Pending || lt == "void" || rt == "void") return false;
            string l = NewTmp("left"), r = NewTmp("right");
            _w.Open();
            _w.Line($"{lt} {l} = {EmitExpr(ce.Left, targetTyped: true)};");
            _w.Line($"{rt} {r} = {EmitExpr(ce.Comparators[0], targetTyped: true)};");
            _renames[l] = l; _renames[r] = r;
            SetType(l, lt); SetType(r, rt);
            try
            {
                var cmp = new CompareExpr { Left = new NameExpr { Id = l, Line = a.Line, Col = a.Col }, Ops = ce.Ops, Comparators = { new NameExpr { Id = r, Line = a.Line, Col = a.Col } }, Line = a.Line, Col = a.Col };
                string op = ce.Ops[0];
                LineDirective(a); // (a failure's traceback points at the assert, not at the lines before it)
                _w.Line($"if (!{Paren(Cond(cmp))}) throw new global::Typhon.Runtime.AssertionError(\"assertion failed\") {{ Detail = \"assert \" + repr((object?){l}) + {CsString(" " + op + " ")} + repr((object?){r}) }};");
            }
            finally { _renames.Remove(l); _renames.Remove(r); }
            _w.Close();
            return true;
        }

        void EmitRaise(RaiseStmt r)
        {
            if (r.Exc == null)
            {
                _w.Line(_m.IsGdScript ? "throw;" : $"throw {Rt("__reraise")}();");
                return;
            }
            if (!_m.IsGdScript)
            {
                string error = (r.Exc is NameExpr || r.Exc is AttributeExpr) && TryTypeExpr(r.Exc, out var exceptionType)
                    ? $"new {exceptionType}()" : EmitValue(r.Exc);
                string cause = r.Cause == null ? "null" : $"(object?){Paren(EmitValue(r.Cause))}";
                _w.Line($"throw {Rt("__prepare_exception")}((object?){Paren(error)}, {cause}, {(r.Cause == null ? "false" : "true")});");
                return;
            }
            if (r.Exc is NameExpr || r.Exc is AttributeExpr)
            {
                if (TryTypeExpr(r.Exc, out var typeCode)) { _w.Line($"throw new {typeCode}();"); return; }
            }
            // raise "message" (Python 2): a TypeError when it runs, as in Python 3
            string et = InferType(r.Exc);
            if (et == "string" || et != null && (IsIntegral(et) || et == "double" || et == "bool"))
            {
                _w.Line("throw new global::System.InvalidCastException(\"exceptions must derive from BaseException\");");
                return;
            }
            _w.Line($"throw {EmitExpr(r.Exc)};");
        }

        readonly HashSet<string> _narrowedInstanceVariables = new HashSet<string>();

        bool? DisjointLiteralMembership(Expr test)
        {
            if (test is not CompareExpr { Ops.Count: 1, Comparators.Count: 1 } comparison ||
                comparison.Ops[0] is not ("in" or "not in")) return null;
            ConstKind? disjoint = InferType(comparison.Left) switch
            {
                "string" => ConstKind.Bytes,
                PyBytesType => ConstKind.Str,
                _ => null,
            };
            if (disjoint == null) return null;
            var elements = comparison.Comparators[0] switch
            {
                ListExpr list => list.Elts,
                TupleExpr tuple => tuple.Elts,
                SetExpr set => set.Elts,
                _ => null,
            };
            return elements != null && elements.All(element => element is ConstExpr constant && constant.Kind == disjoint)
                ? comparison.Ops[0] == "not in" : null;
        }

        bool? DisjointSealedInstanceTest(Expr test)
        {
            if (test is not CallExpr { Func: NameExpr { Id: "isinstance" }, Args.Count: 2 } check ||
                IsShadowed("isinstance") || check.Args.Any(argument => argument.Star || argument.DoubleStar || argument.Name != null) ||
                check.Args[0].Value is not NameExpr receiver || !IsLocal(receiver.Id)) return null;
            string actual = KnownType(receiver.Id);
            bool sealedTextOrBytes = actual == "string" || IsBytesType(actual);
            return IsDisjoint(check.Args[1].Value) ? false : null;

            bool IsDisjoint(Expr expectedType)
            {
                if (expectedType is TupleExpr tuple)
                    return tuple.Elts.All(IsDisjoint);
                if (expectedType is NameExpr builtin && !IsShadowed(builtin.Id))
                {
                    if (builtin.Id == "tuple" && actual is ("System.Type" or "global::System.Type")) return true;
                    if (sealedTextOrBytes && builtin.Id is "int" or "float" or "bool" or "complex") return true;
                    if (sealedTextOrBytes && builtin.Id is "str" or "bytes" or "bytearray" or "tuple")
                        return actual != MapType(builtin, test);
                    if (builtin.Id is "int" or "float" or "bool" or "complex" or "str" or "bytes" or "bytearray" or "tuple")
                        return DisjointNativeBuiltin(builtin);
                }
                return sealedTextOrBytes && DotNetMeta(actual) is string actualMeta &&
                    DottedName(expectedType) is string expectedName &&
                    TryResolveType(expectedName, 0, out string expected, out var declared) &&
                    declared == null && expected != null && IsRuntimeClassMeta(expected) && !MayHaveVirtualSubclasses(expected, declared) &&
                    _r is RoslynTypeResolver resolver && resolver.RuntimeTypeMatches(actualMeta, expected, requireSealed: true) == false;
            }

            bool DisjointNativeBuiltin(NameExpr builtin)
            {
                if (_r is not RoslynTypeResolver resolver || DotNetMeta(actual) is not string nativeType ||
                    !IsNativePythonClass(nativeType) || DotNetMeta(MapType(builtin, test)) is not string target ||
                    resolver.RuntimeTypeMatches(nativeType, target, requireSealed: true) != false)
                    return false;

                // Python permits additional representations for these two builtins.
                return builtin.Id switch
                {
                    "int" => resolver.RuntimeTypeMatches(nativeType, "Typhon.Runtime.PyInteger", requireSealed: false) == false,
                    "str" => resolver.RuntimeTypeMatches(nativeType, "Typhon.Runtime.PyString", requireSealed: false) == false &&
                             resolver.RuntimeTypeMatches(nativeType, "Typhon.Runtime.PyStrEnum", requireSealed: false) == false,
                    _ => true,
                };
            }
        }

        void EmitIf(IfStmt i, bool isElif)
        {
            // A type test can guard reads of another representation before the parameter is reassigned.
            if (Obs != null && !_m.IsGdScript &&
                i.Test is CallExpr { Func: NameExpr { Id: "isinstance" }, Args.Count: 2 } check &&
                !IsShadowed("isinstance") &&
                check.Args.All(arg => arg.Name == null && !arg.Star && !arg.DoubleStar) &&
                check.Args[0].Value is NameExpr parameter && _scope?.Params.Contains(parameter.Id) == true &&
                KnownType(parameter.Id) is string currentType && !IsUnknownType(currentType) &&
                (!IsTypeish(check.Args[1].Value) || _scope.InferredParameters?.Contains(parameter.Id) == true &&
                    IncompatibleScalarAndClass(currentType, MapType(check.Args[1].Value, i.Test))) &&
                AssignsName(i.Body, parameter.Id))
                Obs.AddConflict(_scopeKey + "|" + parameter.Id, "dynamic");
            // A failing type test short-circuits the remaining operands of an and expression.
            Expr evaluatedTest = i.Test;
            if (i.Test is BoolOpExpr { Op: "and", Values.Count: > 1 } conjunction &&
                DisjointSealedInstanceTest(conjunction.Values[0]) == false)
                evaluatedTest = conjunction.Values[0];
            // An exact representation cannot satisfy a disjoint type or literal test.
            // Evaluate the reachable part of the test before emitting the reachable suite.
            if (!_m.IsGdScript && _scope?.IsGenerator != true &&
                (DisjointLiteralMembership(evaluatedTest) ?? DisjointSealedInstanceTest(evaluatedTest)) is bool matches)
            {
                if (isElif)
                {
                    _w.Line("else");
                    _w.Open();
                }
                EmitDiscardedValue(Cond(evaluatedTest));
                EmitBlock(matches ? i.Body : i.OrElse);
                if (isElif) _w.Close();
                return;
            }
            // A final isinstance test also narrows the receiver after the earlier conditions pass.
            Expr narrowingTest = i.Test is BoolOpExpr { Op: "and" } and ? and.Values.Last() : i.Test;
            if (IsInstanceNarrowing(narrowingTest, i.Body, out var nn, out var ncls))
            {
                string original = $"(object?){Paren(EmitName(nn))}";
                string pv = NewTmp(nn.Id + "_");
                bool pattern = narrowingTest == i.Test && narrowingTest is CallExpr instance &&
                    !ConditionalClassReference(instance.Args[1].Value);
                string condition = pattern ? $"{original} is {ncls} {pv}" : Cond(i.Test);
                string prologue = pattern ? null : $"{ncls} {pv} = ({ncls}){original};";
                _w.Line($"{(isElif ? "else if" : "if")} ({condition})");
                bool hadRename = _renames.TryGetValue(nn.Id, out var oldRename);
                bool hadType = _scope.Types.TryGetValue(nn.Id, out var oldType);
                _renames[nn.Id] = pv;
                _scope.Types[nn.Id] = ncls;
                _narrowedInstanceVariables.Add(pv);
                try { EmitBlock(i.Body, prologue); }
                finally
                {
                    _narrowedInstanceVariables.Remove(pv);
                    if (hadRename) _renames[nn.Id] = oldRename; else _renames.Remove(nn.Id);
                    if (hadType) _scope.Types[nn.Id] = oldType; else _scope.Types.Remove(nn.Id);
                }
            }
            else if (IsVirtualInstanceBranch(narrowingTest, i.Body, out var virtualName))
            {
                // A virtual instance need not have the receiver's inferred CLR
                // representation. Preserve the Python predicate, then use a
                // dynamic view only inside the successful branch.
                string condition = Cond(i.Test);
                string original = EmitName(virtualName);
                string alias = NewTmp(virtualName.Id + "_virtual");
                bool hadRename = _renames.TryGetValue(virtualName.Id, out var oldRename);
                bool hadType = _scope.Types.TryGetValue(virtualName.Id, out var oldType);
                _renames[virtualName.Id] = alias;
                _scope.Types[virtualName.Id] = "dynamic";
                _w.Line($"{(isElif ? "else if" : "if")} ({condition})");
                try { EmitBlock(i.Body, $"dynamic {alias} = (object?){Paren(original)};"); }
                finally
                {
                    if (hadRename) _renames[virtualName.Id] = oldRename; else _renames.Remove(virtualName.Id);
                    if (hadType) _scope.Types[virtualName.Id] = oldType; else _scope.Types.Remove(virtualName.Id);
                }
            }
            else
            {
                _w.Line($"{(isElif ? "else if" : "if")} ({Cond(i.Test)})");
                EmitBlock(i.Body, narrowed: NarrowedBy(i.Test, whenTrue: true));
            }
            if (i.OrElse.Count != 0 && EmitNonMatchingInstanceBranch(i)) return;
            if (i.OrElse.Count == 1 && i.OrElse[0] is IfStmt elif)
            {
                LineDirective(elif);
                EmitIf(elif, isElif: true);
            }
            else if (i.OrElse.Count > 0)
            {
                _w.Line("else");
                EmitBlock(i.OrElse, narrowed: NarrowedBy(i.Test, whenTrue: false));
            }
        }

        // The branch that rejects the receiver's current type cannot use that type for dispatch or specialization.
        bool EmitNonMatchingInstanceBranch(IfStmt statement)
        {
            if (_m.IsGdScript || statement.Test is not CallExpr { Func: NameExpr { Id: "isinstance" }, Args.Count: 2 } check ||
                IsShadowed("isinstance") || check.Args.Any(argument => argument.Star || argument.DoubleStar || argument.Name != null) ||
                check.Args[0].Value is not NameExpr receiver || !IsLocal(receiver.Id) ||
                check.Args[1].Value is not NameExpr tested || IsLocal(tested.Id) ||
                KnownType(receiver.Id) != MapType(tested, statement.Test) || AssignsName(statement.OrElse, receiver.Id)) return false;
            bool sealedBuiltin = tested.Id is "str" or "bytes" or "bytearray" && !IsShadowed(tested.Id);
            if (!sealedBuiltin && (!TryResolveType(tested.Id, 0, out _, out var declared) || declared == null)) return false;

            string original = EmitName(receiver);
            string alias = NewTmp(receiver.Id);
            bool hadRename = _renames.TryGetValue(receiver.Id, out var previousRename);
            bool hadType = _scope.Types.TryGetValue(receiver.Id, out var previousType);
            _renames[receiver.Id] = alias;
            _scope.Types[receiver.Id] = "dynamic";
            try
            {
                _w.Line("else");
                EmitBlock(statement.OrElse, $"dynamic {alias} = {original};");
            }
            finally
            {
                if (hadRename) _renames[receiver.Id] = previousRename; else _renames.Remove(receiver.Id);
                if (hadType) _scope.Types[receiver.Id] = previousType; else _scope.Types.Remove(receiver.Id);
            }
            return true;
        }

        // An ABC or class with a virtual instance hook cannot narrow the value
        // to its CLR class. The inferred concrete type is not sufficient either.
        bool IsVirtualInstanceBranch(Expr test, List<Stmt> body, out NameExpr name)
        {
            name = null;
            if (_m.IsGdScript || test is not CallExpr { Func: NameExpr { Id: "isinstance" }, Args.Count: 2 } call ||
                IsShadowed("isinstance") || call.Args.Any(arg => arg.Name != null || arg.Star || arg.DoubleStar) ||
                call.Args[0].Value is not NameExpr receiver || !IsLocal(receiver.Id) || AssignsName(body, receiver.Id) ||
                call.Args[1].Value is not NameExpr cls || BuiltinTypeNames.Contains(cls.Id) ||
                !TryResolveType(cls.Id, 0, out var clsMeta, out var pyClass) ||
                (pyClass != null ? pyClass.TypeParams.Count > 0 : clsMeta == null || clsMeta.Contains('`')) ||
                !MayHaveVirtualSubclasses(clsMeta, pyClass)) return false;
            string current = KnownType(receiver.Id);
            if (IsUnknownType(current) || current == "object?" || current == MapType(cls, test)) return false;
            name = receiver;
            return true;
        }

        /// <summary>isinstance(name, Cls) with one Typhon or .NET class, on a variable the block does not assign.</summary>
        bool IsInstanceNarrowing(Expr test, List<Stmt> body, out NameExpr name, out string type)
        {
            name = null; type = null;
            if (!(test is CallExpr c && c.Func is NameExpr f && f.Id == "isinstance" && !IsShadowed("isinstance") && c.Args.Count == 2 &&
                  c.Args[0].Value is NameExpr n && c.Args[1].Value is NameExpr cls && IsLocal(n.Id) && !AssignsName(body, n.Id))) return false;
            if (!IsShadowed(cls.Id) && cls.Id is "str" or "bytes" or "bytearray")
            {
                type = MapType(cls, test);
                if (type == KnownType(n.Id)) return false;
                name = n;
                return true;
            }
            // Open generic containers and Python's virtual built-in relationships cannot narrow via a CLR type pattern.
            if (BuiltinTypeNames.Contains(cls.Id) || NeedsPythonExceptionInstanceCheck(cls) ||
                !TryResolveType(cls.Id, 0, out var clsMeta, out var pyClass) ||
                (pyClass != null ? pyClass.TypeParams.Count > 0 : clsMeta == null || clsMeta.Contains('`'))) return false;
            if (MayHaveVirtualSubclasses(clsMeta, pyClass)) return false;
            string current = KnownType(n.Id);
            type = MapType(cls, test);
            if (type == null || type == "dynamic" || current == type ||
                !_m.IsGdScript && pyClass != null && (IsUnknownType(current) || current is "object" or "object?")) return false;
            name = n;
            return true;
        }

        /// <summary>
        /// if x: / if x is not None: / while x: (and the else of if x is None:) on an optional value (int | None → long?):
        /// in that block x holds a value. Returns the name, or null.
        /// </summary>
        string NarrowedBy(Expr test, bool whenTrue)
        {
            if (test is BoolOpExpr b && b.Op == "and" && whenTrue) test = b.Values[0];
            string name = null; bool positive = true;
            if (test is NameExpr n) name = n.Id;
            else if (test is CompareExpr c && c.Ops.Count == 1 && c.Left is NameExpr cn && IsNone(c.Comparators[0]) && (c.Ops[0] == "is not" || c.Ops[0] == "is"))
            { name = cn.Id; positive = c.Ops[0] == "is not"; }
            if (name == null || positive != whenTrue) return null;
            string t = KnownType(name);
            return t != null && t.EndsWith("?") && IsValueTypeName(t.Substring(0, t.Length - 1)) ? name : null;
        }

        static bool EndsWithJump(List<Stmt> body) =>
            body.Count > 0 && (body[body.Count - 1] is ReturnStmt || body[body.Count - 1] is RaiseStmt || body[body.Count - 1] is BreakStmt || body[body.Count - 1] is ContinueStmt);

        /// <summary>del d[key] / del xs[i] / del xs[a:b] / del name / del obj.attr.</summary>
        void EmitDel(DelStmt d)
        {
            foreach (var t in d.Targets)
            {
                if (t is SubscriptExpr s && !(s.Index is SliceExpr))
                {
                    string receiverType = InferType(s.Target);
                    string receiver = EmitExpr(s.Target);
                    string index = ModuleOrClassValue(s.Index) ?? EmitExpr(s.Index);
                    if (ClassKeyOfType(receiverType, out _) is string key && ClassDefOfKey(key) is ClassDef cls &&
                        MethodInHierarchy(cls, "__delitem__") != null)
                    {
                        receiver = $"(object){Paren(receiver)}";
                        index = $"(object?){Paren(EmitValue(s.Index))}";
                    }
                    _w.Line($"{Rt("delitem")}({receiver}, {index});");
                }
                else if (t is SubscriptExpr ss && ss.Index is SliceExpr sl)
                    _w.Line($"{Rt("delslice")}({EmitExpr(ss.Target)}, {(sl.Lower != null ? SliceBound(sl.Lower) : "null")}, {(sl.Upper != null ? SliceBound(sl.Upper) : "null")}, {(sl.Step != null ? SliceBound(sl.Step) : "1")});");
                else if (t is NameExpr name && (_m.ReboundFunctions.Contains(name.Id) || _m.ReboundClasses.Contains(name.Id)) && !IsLocal(name.Id))
                {
                    string binding = EmitName(name);
                    EmitDiscardedValue(binding);
                    _w.Line($"{binding} = global::Typhon.Runtime.PyModule.Unbound;");
                }
                else if (t is NameExpr className && LateClassSlot(className.Id) is string storage)
                {
                    string nameLiteral = CsString(className.Id);
                    if (HasUserMetaclass(_cls.Def))
                    {
                        _w.Line($"{Rt("__class_namespace_delete")}(typeof({_cls.CsSelfType}), {nameLiteral});");
                        _w.Line($"{storage} = global::Typhon.Runtime.PyClassDescriptors.Unassigned;");
                    }
                    else _w.Line($"global::Typhon.Runtime.PyClassDescriptors.DeleteBodyName(ref {storage}, {nameLiteral});");
                }
                // Other local variables have no unbound state in the CLR.
                else if (t is NameExpr) continue;
                // del obj.attr: an attribute the class declares goes back to its default value; one added at run time is removed
                else if (t is AttributeExpr da)
                {
                    if (ModuleOrClassValue(da.Target) is string namespaceValue)
                    {
                        _w.Line($"{Rt("delattr")}({namespaceValue}, {CsString(da.Name)});");
                        continue;
                    }
                    if (IsReboundReceiver(da.Target) || IsInstanceClassDefault(da))
                    {
                        _w.Line($"{Rt("delattr")}((object?){Paren(EmitExpr(da.Target))}, {CsString(da.Name)});");
                        continue;
                    }
                    string ot = da.Target is NameExpr dsn && dsn.Id == "self" && _cls != null && HasSelfInScope() ? _cls.CsSelfType : InferType(da.Target);
                    if (InstanceMethodOwner(da, out _) != null ||
                        ClassKeyOfType(ot, out _) is string descriptorClass && ClassDefOfKey(descriptorClass) is ClassDef cachedOwner &&
                        MethodInHierarchy(cachedOwner, da.Name) is FunctionDef cached && IsCachedProperty(cached))
                    {
                        _w.Line($"{Rt("delattr")}((object?){Paren(EmitExpr(da.Target))}, {CsString(da.Name)});");
                        continue;
                    }
                    // (a field of the class: declared in its body, set through self in a method, or created from outside)
                    bool declared = ot != null && ot != "dynamic" &&
                                    (_cls != null && ot == _cls.CsSelfType && _cls.FieldTypes.ContainsKey(da.Name) ||
                                     ClassKeyOfType(ot, out _) is string dck && ClassDefOfKey(dck) is ClassDef dcd &&
                                     (DeclaresMember(dcd, da.Name) || CollectImplicitFields(dcd).ContainsKey(da.Name) || ExternalType(dck + "|" + da.Name) is string et && et != TypeInference.Pending) ||
                                     MemberType(ot, da.Name, method: false) != null);
                    if (declared) _w.Line($"{EmitExpr(da)} = default!;");
                    else _w.Line($"{Rt("delattr")}((object?){Paren(EmitExpr(da.Target))}, {CsString(da.Name)});");
                }
                else if (t is TupleExpr || t is ListExpr) EmitDel(new DelStmt { Targets = (t is TupleExpr te ? te.Elts : ((ListExpr)t).Elts), Line = d.Line, Col = d.Col });
                else Unsupported(t, "this 'del' target");
            }
        }

        bool TryEmitGuardedNameProbe(TryStmt statement)
        {
            bool CatchesNameError(Expr type) => type is NameExpr { Id: "NameError" } ||
                type is TupleExpr tuple && tuple.Elts.Any(CatchesNameError);
            if (_m.IsGdScript || _m.RuntimeCodeMode != null || statement.Body.Count != 1 ||
                statement.Body[0] is not ExprStmt { Value: NameExpr name } || IsShadowed("NameError") ||
                !statement.Handlers.Any(handler => CatchesNameError(handler.Type))) return false;

            string id = name.Id;
            if (id is "__debug__" or "__file__" or "__name__" or "__package__" or "globals" ||
                IsShadowed(id) || ImportAlias(name) != null || ModuleRef(id) != null ||
                _dotnetAliases.ContainsKey(id) || _typingOnlyNames.Contains(id) || _runtimeProjectBindings.ContainsKey(id) ||
                BuiltinTypeValues.ContainsKey(id) || TryResolveType(id, 0, out _, out _) || StdlibOwner(id) != null ||
                _r.GetMembers("Typhon.Runtime.Builtins", id).Count != 0 ||
                _staticTypes.Any(type => _r.GetMembers(type, id).Count != 0)) return false;

            // A guarded bare-name read can probe names supplied at runtime, including optional wildcard imports.
            LineDirective(name);
            string value = NewTmp("name");
            string module = "global::Typhon.Runtime.PyModule";
            string scope = $"{module}.Of(typeof({ModuleClassName(_m)}), {CsString(_m.Name)}).__dict__";
            _w.Line($"{module}.ReadLateGlobal(((IDictionary<string, object?>){scope}).TryGetValue({CsString(id)}, out var {value}) ? " +
                $"{value} : {module}.Unbound, {CsString(id)});");
            return true;
        }

        readonly HashSet<string> _tupleCatchAliases = new HashSet<string>();

        void EmitTry(TryStmt t)
        {
            bool hasElse = t.OrElse.Count > 0;
            bool hasFinally = t.FinalBody.Count > 0;
            bool trackPending = hasFinally && !_m.IsGdScript;
            bool outerTry = hasFinally && (hasElse || trackPending);
            bool innerTry = t.Handlers.Count > 0 || !trackPending;
            // try: A except: B else: C finally: D  →  try { try { A } catch { B; goto after; } C; after: ; } finally { D }
            // (C runs only when A completed normally and is outside the handlers; C#'s flow analysis sees every path)
            string after = hasElse ? NewTmp("after") : null;
            string pending = trackPending ? NewTmp("pending") : null;
            bool usedAfter = false;
            if (trackPending) _w.Line($"Exception? {pending} = null;");
            if (outerTry) { _w.Line("try"); _w.Open(); }
            if (innerTry) _w.Line("try");
            _w.Open();
            if (!TryEmitGuardedNameProbe(t)) EmitBlockStatements(t.Body);
            _w.Close();
            foreach (var h in t.Handlers)
            {
                LineDirective(h);
                string name = h.Name;
                string csName = NewTmp("e");
                bool renamed = name != null;
                bool mayCatchAdditionalBase = false;
                if (h.Type == null) _w.Line($"catch (Exception {Esc(csName)})");
                else
                {
                    var specs = h.Type is TupleExpr ht ? ht.Elts : new List<Expr> { h.Type };
                    // Exception aliases may be stored in module fields, instance attributes or local values.
                    var aliases = specs.Where(x => !TryTypeExpr(x, out _) &&
                        (x is AttributeExpr || InferType(x) is "System.Type" or "global::System.Type" ||
                         x is NameExpr nameValue && (IsLocal(nameValue.Id) || IsValueName(nameValue.Id)))).ToList();
                    var types = specs.Except(aliases).SelectMany(x => CatchTypes(x, h)).Distinct().ToList();
                    var builtinBases = !_m.IsGdScript && ProjectHasMultipleBuiltinExceptionBases
                        ? specs.OfType<NameExpr>().Where(spec => ExceptionMap.ContainsKey(spec.Id) && !IsShadowed(spec.Id)).ToList()
                        : new List<NameExpr>();
                    mayCatchAdditionalBase = builtinBases.Count > 0;
                    IEnumerable<string> AliasTests(string caught) => aliases.Select(x =>
                        $"global::Typhon.Stdlib.builtins.isinstance({caught}, (object?){Paren(EmitValue(x))})")
                        .Concat(builtinBases.Select(spec =>
                            $"global::Typhon.Runtime.PyExc.HasDeclaredBase({caught}.GetType(), typeof({ExceptionMap[spec.Id]}))"));
                    // except Exception: not SystemExit, KeyboardInterrupt or GeneratorExit (they derive from BaseException only)
                    bool exceptException = specs.Any(x => x is NameExpr xn && xn.Id == "Exception" && !IsShadowed("Exception"));
                    if (exceptException)
                    {
                        string v = csName ?? NewTmp("e");
                        var others = types.Where(x => x != "Exception" && x != "global::System.Exception" && x != "System.Exception")
                            .Select(x => $"{Esc(v)} is {x}").Concat(AliasTests(Esc(v)));
                        _w.Line($"catch (Exception {Esc(v)}) when ({Esc(v)} is not global::Typhon.Runtime.IPyBaseException{string.Concat(others.Select(o => " || " + o))})");
                    }
                    else if (aliases.Count == 0 && !mayCatchAdditionalBase && types.Count == 1 && !types[0].StartsWith("("))
                        _w.Line($"catch ({types[0]} {Esc(csName)})");
                    else
                    {
                        string v = csName ?? NewTmp("e");
                        var tests = types.Select(x => $"{Esc(v)} is {x}").Concat(AliasTests(Esc(v)));
                        _w.Line($"catch (Exception {Esc(v)}) when ({string.Join(" || ", tests)})");
                    }
                }
                string saved = null;
                if (renamed) { _renames.TryGetValue(name, out saved); _renames[name] = csName; }
                bool tupleCatchAlias = !_m.IsGdScript && renamed && h.Type is TupleExpr;
                if (tupleCatchAlias) _tupleCatchAliases.Add(csName);
                // except CycleError as e: in the handler, e is a CycleError (e.args, its attributes)
                bool hadType = false; string oldType = null;
                if (name != null)
                {
                    hadType = _scope.Types.TryGetValue(name, out oldType);
                    _scope.Types[name] = !mayCatchAdditionalBase && h.Type != null && TryTypeExpr(h.Type, out var caught) && !(h.Type is TupleExpr) ? caught : "global::System.Exception";
                }
                _w.Open();
                if (!_m.IsGdScript) _w.Line($"using var {NewTmp("handling")} = {Rt("__handling_exception")}({Esc(csName)});");
                EmitBlockStatements(h.Body);
                if (hasElse && !EndsWithJump(h.Body)) { _w.Line($"goto {after};"); usedAfter = true; }
                _w.Close();
                if (name != null) { if (hadType) _scope.Types[name] = oldType; else _scope.Types.Remove(name); }
                if (tupleCatchAlias) _tupleCatchAliases.Remove(csName);
                if (renamed) { if (saved != null) _renames[name] = saved; else _renames.Remove(name); }
            }
            if (hasElse)
            {
                if (innerTry && t.Handlers.Count == 0) { _w.Line("finally"); _w.Open(); _w.Close(); }
                EmitBlock(t.OrElse);
                if (usedAfter) _w.Line($"{after}: ;");
            }
            if (hasFinally)
            {
                if (outerTry) _w.Close();
                if (trackPending)
                {
                    string failed = NewTmp("failed");
                    _w.Line($"catch (Exception {failed}) {{ {pending} = {failed}; throw; }}");
                }
                _w.Line("finally");
                EmitBlock(t.FinalBody, prologue: trackPending ?
                    $"using var {NewTmp("handling")} = {pending} == null ? null : {Rt("__handling_exception")}({pending});" : null);
            }
            if (t.Handlers.Count == 0 && !hasElse && !hasFinally) { _w.Line("finally"); _w.Open(); _w.Close(); }
        }

        void EmitWith(WithStmt w)
        {
            // context managers with Python's protocol (__enter__ / __exit__): one nested protocol block per item
            if (w.Items.Any(i => UsesEnterProtocol(i.Context, w.IsAsync)))
            {
                EmitWithProtocol(w, 0);
                return;
            }
            string kw = w.IsAsync ? "await using" : "using";
            foreach (var item in w.Items)
            {
                string ctx = EmitExpr(item.Context);
                if (item.Var == null) _w.Line($"{kw} ({ctx})");
                else if (item.Var is NameExpr n)
                {
                    if (IsInline(w, n.Id)) { _w.Line($"{kw} (var {Esc(n.Id)} = {ctx})"); SetType(n.Id, InferType(item.Context)); } // with open(p) as f: f is the file
                    else _w.Line($"{kw} ({EmitName(n)} = {ctx})");
                }
                else Unsupported(item.Var, "this 'with ... as' target");
            }
            EmitBlock(w.Body);
        }

        /// <summary>
        /// A context manager that has __enter__ / __exit__ (a Typhon class, a runtime type such as contextlib's) or whose type
        /// is not known: Python's protocol. A typed .NET IDisposable (an open() file) keeps C#'s using.
        /// </summary>
        bool UsesEnterProtocol(Expr ctx, bool isAsync = false, bool declared = false)
        {
            string enter = isAsync ? "__aenter__" : "__enter__";
            string t = InferType(ctx);
            if (t is null or "dynamic" or "object" or "object?") return !declared;
            // A Python base type may provide the protocol only on its runtime subclass.
            if (ClassKeyOfType(t, out _) is string key && ClassDefOfKey(key) is ClassDef cd) return !declared || DefinesInHierarchy(cd, enter);
            if (_cls != null && t == _cls.CsSelfType) return !declared || DefinesInHierarchy(_cls.Def, enter);
            return DotNetMeta(t) is string meta && _r.GetMembers(meta, enter).Count > 0;
        }

        // The managed I/O implementations return themselves from __enter__. Only use that
        // result type when constructing a built-in manager, since a subclass may return any value.
        string NativeIoWithType(Expr context, string inferred)
        {
            if (context is not CallExpr call || call.Args.Any(arg => arg.Star || arg.DoubleStar) ||
                DottedName(call.Func) is not string name || IsLocal(name.Split('.')[0])) return null;
            if (call.Func is NameExpr { Id: "open" } && !IsShadowed("open") &&
                inferred is "global::Typhon.Runtime.PyFile" or "global::Typhon.Runtime.PyBinaryFile") return inferred;
            if (IsConditionalModuleBinding(call.Func) || !TryTypeExpr(call.Func, out var type)) return null;
            // Raw FileIO exposes nullable read counts, which need Python's operators at the call site.
            return type is "global::Typhon.Stdlib.io.BytesIO" or "global::Typhon.Stdlib.io.StringIO" or
                "global::Typhon.Stdlib.io.TextIOWrapper" or
                "global::Typhon.Stdlib.io.BufferedReader" or "global::Typhon.Stdlib.io.BufferedWriter" or
                "global::Typhon.Stdlib.io.BufferedRandom" or "global::Typhon.Stdlib.io.BufferedRWPair" ? type : null;
        }

        /// <summary>
        /// with cm as x: body — x = cm.__enter__(); the body runs; an exception calls cm.__exit__(type, exc, None) and is
        /// raised again unless that returns a true value; otherwise cm.__exit__(None, None, None) runs (also after return,
        /// break and continue). Late-bound managers go through the runtime (which also accepts any IDisposable).
        /// </summary>
        void EmitWithProtocol(WithStmt w, int index)
        {
            if (index == w.Items.Count) { EmitBlockStatements(w.Body); return; }
            var item = w.Items[index];
            string t = InferType(item.Context);
            bool isAsync = w.IsAsync;
            string ioType = !isAsync && item.Var != null ? NativeIoWithType(item.Context, t) : null;
            if (ioType != null) t = ioType;
            bool typed = ioType != null || UsesEnterProtocol(item.Context, isAsync, declared: true);
            bool protocol = typed || UsesEnterProtocol(item.Context, isAsync);
            string cm = NewTmp("cm"), raised = NewTmp("raised"), e = NewTmp("e");
            _w.Open();
            if (!protocol)
            {
                // this item is a plain IDisposable: a using block around the rest
                string kw = isAsync ? "await using" : "using";
                if (item.Var is NameExpr un && IsInline(w, un.Id)) { _w.Line($"{kw} (var {Esc(un.Id)} = {EmitExpr(item.Context)})"); SetType(un.Id, t); }
                else if (item.Var is NameExpr un2) _w.Line($"{kw} ({EmitName(un2)} = {EmitExpr(item.Context)})");
                else _w.Line($"{kw} ({EmitExpr(item.Context)})");
                _w.Open();
                EmitWithProtocol(w, index + 1);
                _w.Close();
                _w.Close();
                return;
            }
            _w.Line($"{ioType ?? "var"} {cm} = {EmitExpr(item.Context)};");
            string enterName = isAsync ? "__aenter__" : "__enter__";
            string dotnetEnter = typed && DotNetMeta(t) is string em ? _r.GetMembers(em, enterName).FirstOrDefault(x => x.IsMethod && x.Parameters.Count == 0)?.Type : null;
            string resultType = ioType ?? (typed ? MemberType(t, enterName, method: true) ?? dotnetEnter : null);
            string enterType = "dynamic";
            if (resultType != null)
            {
                if (!isAsync && resultType != "void") enterType = resultType;
                if (isAsync && (resultType.StartsWith("global::System.Threading.Tasks.Task<") || resultType.StartsWith("Task<")))
                    enterType = GenericArg(resultType);
            }
            string enter = isAsync ? $"(await {Rt("__aenter")}((object?){cm}))" :
                           ioType != null ? $"({ioType})(object){cm}.__enter__()" :
                           typed && resultType is not (null or "void") ? $"{cm}.__enter__()" : $"{Rt("__enter")}((object?){cm})";
            if (item.Var is NameExpr vn)
            {
                string value = isAsync && enterType != "dynamic" ? $"({enterType}){enter}!" : enter;
                if (IsInline(w, vn.Id)) { _w.Line($"{(enterType == "dynamic" ? "dynamic" : "var")} {Esc(vn.Id)} = {value};"); SetType(vn.Id, enterType); }
                else _w.Line($"{EmitName(vn)} = {value};");
            }
            else if (item.Var == null) _w.Line($"{StripParens(enter)};");
            else Unsupported(item.Var, "this 'with ... as' target");

            string exitNone = isAsync ? $"await {Rt("__aexit")}((object?){cm}, null)"
                                      : typed ? $"{cm}.__exit__(null, null, null)" : $"{Rt("__exit")}((object?){cm}, null)";
            string syncExitType = !isAsync && typed ? MemberType(t, "__exit__", method: true) ??
                (DotNetMeta(t) is string exitMeta ? _r.GetMembers(exitMeta, "__exit__").FirstOrDefault(x => x.IsMethod && x.Parameters.Count == 3)?.Type : null) : null;
            // A Python __exit__ may return None, represented by a CLR void method.
            string exitExc = isAsync ? $"(await {Rt("__aexit")}((object?){cm}, {e}))"
                                     : syncExitType is not (null or "void") ? $"{cm}.__exit__((object){e}.GetType(), {e}, null)" : $"{Rt("__exit")}((object?){cm}, {e})";
            _w.Line($"bool {raised} = false;");
            _w.Line("try");
            _w.Open();
            EmitWithProtocol(w, index + 1);
            _w.Close();
            _w.Line($"catch (global::System.Exception {e})");
            _w.Open();
            _w.Line($"{raised} = true;");
            if (!_m.IsGdScript) _w.Line($"using var {NewTmp("handling")} = {Rt("__handling_exception")}({e});");
            _w.Line($"if (!{Rt("truthy")}((object?)({exitExc}))) throw;");
            _w.Close();
            _w.Line("finally");
            _w.Open();
            _w.Line($"if (!{raised}) {exitNone};");
            _w.Close();
            _w.Close();
        }
    }
}
