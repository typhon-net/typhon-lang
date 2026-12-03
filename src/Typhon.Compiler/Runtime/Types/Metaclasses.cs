// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

namespace Typhon.Runtime
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Reflection.Emit;
    using System.Runtime.CompilerServices;
    using Typhon.Stdlib;

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, Inherited = false)]
    internal sealed class PyDeclaredBasesAttribute(params Type[] bases) : Attribute
    {
        internal readonly Type[] Bases = bases;
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class PyRuntimeMixinMethodAttribute(string name) : Attribute
    {
        internal string Name { get; } = name;
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class PyMetaclassDefinitionAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class PyMetaclassMethodAttribute : Attribute { }

    /// <summary>Python class-creation metadata for classes that keep their declared CLR type.</summary>
    internal static class PyMetaclasses
    {
        sealed record Definition(Type Meta, Type Storage, Type[] Bases, Type[] MethodOrder, OrderedDictionary<string, object?> Namespace, string QualName);
        sealed record Creation(Type Target, Type Storage, Type Meta, string Name, Type[] Bases, IDictionary Namespace);
        static readonly ConditionalWeakTable<Type, Definition> Definitions = new();
        static readonly ConditionalWeakTable<Type, List<WeakReference<Type>>> Subclasses = new();
        [ThreadStatic] static Creation? _creating;

        internal static bool IsMetaclass(Type type) =>
            type.IsDefined(typeof(PyMetaclassDefinitionAttribute), false);

        internal static Type Of(Type type) =>
            Definitions.TryGetValue(type, out var definition) ? definition.Meta : typeof(Type);

        internal static Type Storage(Type type) => Definitions.TryGetValue(type, out var definition) ? definition.Storage : type;

        internal static IDictionary? Namespace(Type type) =>
            Definitions.TryGetValue(type, out var definition) ? definition.Namespace : null;

        internal static string QualifiedName(Type type) =>
            Definitions.TryGetValue(type, out var definition) ? definition.QualName :
                type is PyLocalDataClass local ? local.QualName :
                type is PyPlainEnumType enumeration ? enumeration.PythonQualification : Builtins.PyTypeName(type);

        internal static Type[] Bases(Type type) => Definitions.TryGetValue(type, out var definition)
            ? definition.Bases.Length == 0 ? [typeof(object)] : definition.Bases
            : DeclaredBases(type) ?? ((PyExc.BuiltinParent(type) ?? type.BaseType) is Type parent ? [parent] : []);

        internal static Type[]? DeclaredBases(Type type) =>
            typeof(IPyPlainEnum).IsAssignableFrom(type) && !typeof(PyPlainEnum).IsAssignableFrom(type) && type.BaseType is Type storage
                ? [storage, typeof(Typhon.Stdlib.@enum.Enum)] : type.GetCustomAttribute<PyDeclaredBasesAttribute>(inherit: false)?.Bases;

        internal static IEnumerable<Type> MethodOrder(Type type)
        {
            for (Type? owner = type; owner != null; owner = PyExc.BuiltinParent(owner) ?? owner.BaseType)
            {
                if (Definitions.TryGetValue(owner, out var definition))
                {
                    foreach (Type member in definition.MethodOrder) yield return member;
                    yield break;
                }
                if (DeclaredBases(owner) is Type[] bases)
                {
                    foreach (var member in ComputeMethodOrder(owner, bases)) yield return member;
                    yield break;
                }
                yield return owner;
            }
        }

        internal static bool HasDeclaredAncestor(Type target, Type ancestor) =>
            Definitions.TryGetValue(target, out var definition) && definition.MethodOrder.Contains(ancestor) ||
            ancestor == typeof(Typhon.Stdlib.@enum.Enum) && typeof(IPyPlainEnum).IsAssignableFrom(target) ||
            PyExc.HasDeclaredBase(target, ancestor);

        static Type[] ComputeMethodOrder(Type type, Type[] bases)
        {
            Type[] parents = bases.Length == 0 ? [typeof(object)] : bases;
            var pending = parents.Select(parent => new Queue<Type>(MethodOrder(parent)))
                .Append(new Queue<Type>(parents)).ToArray();
            var order = new List<Type> { type };
            while (pending.Any(sequence => sequence.Count > 0))
            {
                Type? next = pending.Where(sequence => sequence.Count > 0).Select(sequence => sequence.Peek())
                    .FirstOrDefault(candidate => !pending.Any(sequence => sequence.Skip(1).Contains(candidate)));
                if (next == null) throw new InvalidCastException("Cannot create a consistent method resolution order (MRO)");
                order.Add(next);
                foreach (var sequence in pending)
                    if (sequence.TryPeek(out Type? head) && head == next) sequence.Dequeue();
            }
            return order.ToArray();
        }

        static void Remember(Type type, Type storage, Type metaclass, Type[] bases, OrderedDictionary<string, object?> members, string qualifiedName) =>
            Definitions.Add(type, new Definition(metaclass, storage, bases, ComputeMethodOrder(type, bases), members, qualifiedName));

        internal static bool TryBindMember(Type target, string name, out object? value)
        {
            value = null;
            if (!Definitions.TryGetValue(target, out var definition)) return false;
            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            for (Type? owner = definition.Meta; owner != null && IsMetaclass(owner); owner = owner.BaseType)
            {
                var methods = owner.GetMethods(flags).Where(m => m.Name == name).ToArray();
                if (methods.Length == 0) continue;
                if (!methods.Any(m => m.IsDefined(typeof(PyMetaclassMethodAttribute), false))) return false;
                value = new types.MethodType(new PyBoundMethod(owner, name, includeNonPublic: true), target);
                return true;
            }
            return false;
        }

        internal static bool TryOwnValue(Type type, string name, out object? value)
        {
            value = null;
            return Definitions.TryGetValue(type, out var definition) && definition.Namespace.TryGetValue(name, out value);
        }

        internal static bool Set(Type type, string name, object? value)
        {
            if (!Definitions.TryGetValue(type, out var definition)) return false;
            definition.Namespace[name] = value;
            return true;
        }

        internal static bool DeleteMember(Type type, string name) =>
            Definitions.TryGetValue(type, out var definition) && definition.Namespace.Remove(name);

        internal static object? Bind(object? value, object? instance, Type owner) => value switch
        {
            builtins.classmethod cm => cm.__get__(instance, owner),
            builtins.staticmethod sm => sm.__get__(instance, owner),
            builtins.property p => p.__get__(instance, owner),
            PyFunction function when instance != null => function.__get__(instance, owner),
            types.DynamicClassAttribute descriptor when instance == null => descriptor.__get__(null, owner),
            object descriptor => BindCustomDescriptor(descriptor, instance, owner),
            _ => value,
        };

        static object? BindCustomDescriptor(object descriptor, object? instance, Type owner)
        {
            Type type = Builtins.__type_of(descriptor);
            if (type is not PyLocalDataClass && !type.IsDefined(typeof(PySourceAttribute), false))
                return descriptor;

            foreach (Type declaration in MethodOrder(type))
            {
                // A special method is resolved in the class namespace, bypassing instance attributes.
                IDictionary members = declaration is PyLocalDataClass local
                    ? local.Members : Namespace(declaration) ?? PyClassDescriptors.DeclaredNamespace(declaration);
                if (!members.Contains("__get__")) continue;
                return Builtins.__invoke(members["__get__"], [descriptor, instance, owner]);
            }
            return descriptor;
        }

        internal static Type Select(Type? proposed, Type[] bases)
        {
            Type winner = proposed ?? typeof(Type);
            foreach (Type basis in bases)
            {
                Type candidate = Of(basis);
                if (Builtins.IsSubclass(winner, candidate)) continue;
                if (Builtins.IsSubclass(candidate, winner)) winner = candidate;
                else throw new InvalidCastException("metaclass conflict: the metaclass of a derived class must be a (non-strict) subclass of the metaclasses of all its bases");
            }
            return winner;
        }

        static readonly PyClosure InstanceCheck = new("__instancecheck__", (args, kwargs) =>
        {
            if (args.Length != 2 || args[0] is not Type target || kwargs?.Count > 0)
                throw new InvalidCastException("type.__instancecheck__ requires a type and an instance");
            object? instance = args[1];
            return Builtins.DirectSubclass(Builtins.__type_of(instance), target) ||
                instance != null && Builtins.DirectSubclass(instance.GetType(), target);
        });

        static readonly PyClosure SubclassCheck = new("__subclasscheck__", (args, kwargs) =>
        {
            if (args.Length != 2 || args[0] is not Type target || args[1] is not Type candidate || kwargs?.Count > 0)
                throw new InvalidCastException("type.__subclasscheck__ requires two types");
            return Builtins.DirectSubclass(candidate, target);
        });

        internal static void RegisterSubclass(Type type)
        {
            foreach (Type parent in Bases(type))
            {
                var children = Subclasses.GetOrCreateValue(parent);
                lock (children)
                {
                    children.RemoveAll(reference => !reference.TryGetTarget(out _));
                    if (!children.Any(reference => reference.TryGetTarget(out Type? child) && ReferenceEquals(child, type)))
                        children.Add(new WeakReference<Type>(type));
                }
            }
        }

        static readonly PyClosure SubclassList = new("__subclasses__", (args, kwargs) =>
        {
            if (args.Length != 1 || args[0] is not Type target || kwargs?.Count > 0)
                throw new InvalidCastException("type.__subclasses__ requires a type");
            var result = new List<Type>();
            if (Subclasses.TryGetValue(target, out var children))
            {
                lock (children)
                    foreach (var reference in children)
                        if (reference.TryGetTarget(out Type? child))
                            result.Add(child);
            }
            return result;
        });

        internal static PyClosure? TypeSlot(string name) => name switch
        {
            "__instancecheck__" => InstanceCheck,
            "__subclasscheck__" => SubclassCheck,
            "__subclasses__" => SubclassList,
            _ => null,
        };

        internal static readonly PyClosure New = new("__new__", (args, kwargs) =>
        {
            if (args.Length != 4 || args[0] is not Type metaclass || args[1] is not string name ||
                args[2] is not ITuple bases || args[3] is not IDictionary members)
                throw new InvalidCastException("type.__new__ expects a metaclass, name, bases, and a namespace");
            Type[] parents = ClassBases(bases);
            var owned = new OrderedDictionary<string, object?>();
            var entries = members.GetEnumerator();
            while (entries.MoveNext())
            {
                if (entries.Key is not string key) throw new InvalidCastException("type.__new__ namespace keys must be strings");
                owned[key] = entries.Value;
            }
            // type.__new__ consumes the class's qualified name into type metadata.
            string qualifiedName = owned.Remove("__qualname__", out object? declaredName)
                ? declaredName as string ?? throw new InvalidCastException("type __qualname__ must be a str")
                : name;
            if (_creating is { } creation)
            {
                if (metaclass != creation.Meta || name != creation.Name || !parents.SequenceEqual(creation.Bases))
                    throw new NotSupportedException("type.__new__ cannot change a compiled class's metaclass, name, or bases");
                Remember(creation.Target, creation.Storage, metaclass, creation.Bases, owned, qualifiedName);
                Builtins.NotifyClassDescriptors(creation.Target, owned);
                Builtins.__initialize_subclass(creation.Target, kwargs);
                return creation.Target;
            }
            string module = owned.TryGetValue("__module__", out object? declaredModule) && declaredModule is string moduleName
                ? moduleName : sys_._getframemodulename() ?? "__main__";
            owned["__module__"] = module;
            Type parent = RuntimeLayoutBase(parents);
            Type? target = CompiledSubclass(parent, name, module, owned.ContainsKey("__new__") ||
                parents.Any(basis => basis.IsDefined(typeof(PyCustomAllocationAttribute), false)));
            if (target == null)
            {
                if (parents.Length > 1)
                    throw new NotSupportedException("multiple runtime bases require a compatible compiled storage layout");
                target = new PyLocalDataClass(name, module, qualifiedName, parent, owned);
            }
            Remember(target, target, metaclass, parents, owned, qualifiedName);
            Builtins.NotifyClassDescriptors(target, owned);
            Builtins.__initialize_subclass(target, kwargs);
            return target;
        });

        internal static bool TryBindMixinInstanceMethod(object receiver, Type owner, string name, out object? member)
        {
            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.NonPublic;
            member = null;
            if (owner is PyLocalDataClass local)
            {
                if (!local.Members.TryGetValue(name, out var value)) return false;
                member = Bind(value, receiver, Builtins.__type_of(receiver));
                return true;
            }
            if (owner.IsInstanceOfType(receiver)) return false;
            var method = owner.GetMethods(flags).FirstOrDefault(candidate =>
                candidate.GetCustomAttribute<PyRuntimeMixinMethodAttribute>()?.Name == name);
            if (method == null) return false;
            var callable = new PyBoundMethod(owner, method.Name, includeNonPublic: true, displayName: name);
            member = new types.MethodType(callable, receiver);
            return true;
        }

        internal static bool TryGetMixinInstanceMethod(object receiver, Type type, string name, out object? member)
        {
            member = null;
            if (!HasRuntimeSubclassStorage(type)) return false;
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type owner in MethodOrder(type))
            {
                if (TryBindMixinInstanceMethod(receiver, owner, name, out member)) return true;
                if (owner.IsInstanceOfType(receiver) && owner.GetMember(name, instance).Length > 0) return false;
            }
            return false;
        }

        internal static bool HasRuntimeSubclassStorage(Type type) => type.Assembly.IsDynamic && Definitions.TryGetValue(type, out _);

        static Type RuntimeLayoutBase(Type[] bases)
        {
            Type? primary = null;
            Type? native = null;
            foreach (Type parent in bases)
            {
                if (parent is PyLocalDataClass) continue;
                Type basis = Storage(parent);
                Type? layout = basis;
                while (layout != null && layout.IsDefined(typeof(PySourceAttribute), false)) layout = layout.BaseType;
                if (layout == null || layout == typeof(object)) continue;
                if (native != null && !native.IsAssignableFrom(layout) && !layout.IsAssignableFrom(native))
                    throw new InvalidCastException("multiple bases have incompatible instance layouts");
                if (native == null || native != layout && native.IsAssignableFrom(layout))
                {
                    primary = basis;
                    native = layout;
                }
            }
            return primary ?? bases.FirstOrDefault(basis => basis is not PyLocalDataClass) ?? bases.FirstOrDefault() ?? typeof(object);
        }

        static Type? CompiledSubclass(Type parent, string name, string module, bool hasAllocator)
        {
            if (!RuntimeFeature.IsDynamicCodeSupported || !parent.IsClass || parent.IsSealed ||
                parent.IsAbstract || parent.ContainsGenericParameters || !parent.IsDefined(typeof(PySourceAttribute), false))
                return null;
            hasAllocator |= parent.IsDefined(typeof(PyCustomAllocationAttribute), false);
            const BindingFlags constructors = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var accessible = parent.GetConstructors(constructors).Where(constructor => constructor.IsPublic ||
                constructor.IsFamily || constructor.IsFamilyOrAssembly || constructor.IsAssembly).ToArray();
            if (accessible.Length == 0 && !hasAllocator) return null;

            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Typhon.RuntimeClass"), AssemblyBuilderAccess.RunAndCollect);
            var accessOverride = typeof(IgnoresAccessChecksToAttribute).GetConstructor([typeof(string)])!;
            assembly.SetCustomAttribute(new CustomAttributeBuilder(accessOverride, [parent.Assembly.GetName().Name!]));
            if (parent.Assembly != typeof(PySourceAttribute).Assembly)
                assembly.SetCustomAttribute(new CustomAttributeBuilder(accessOverride, [typeof(PySourceAttribute).Assembly.GetName().Name!]));
            var type = assembly.DefineDynamicModule("RuntimeClass").DefineType("RuntimeClass", TypeAttributes.Public, parent);
            var source = typeof(PySourceAttribute).GetConstructor([typeof(string), typeof(string), typeof(PyCallableKind),
                typeof(string), typeof(int), typeof(string)])!;
            type.SetCustomAttribute(new CustomAttributeBuilder(source, ["<type>", module, PyCallableKind.Ordinary, null, 0, name]));
            if (hasAllocator)
                type.SetCustomAttribute(new CustomAttributeBuilder(typeof(PyCustomAllocationAttribute).GetConstructor(Type.EmptyTypes)!, []));
            foreach (var constructor in accessible)
            {
                var parameters = constructor.GetParameters();
                var forwarder = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
                    parameters.Select(parameter => parameter.ParameterType).ToArray());
                var body = forwarder.GetILGenerator();
                body.Emit(OpCodes.Ldarg_0);
                for (int index = 0; index < parameters.Length; index++)
                {
                    var parameter = parameters[index];
                    var forwarded = forwarder.DefineParameter(index + 1, parameter.Attributes, parameter.Name);
                    if (parameter.HasDefaultValue && parameter.DefaultValue is not (Missing or DBNull))
                        forwarded.SetConstant(parameter.DefaultValue);
                    foreach (var attribute in parameter.GetCustomAttributesData())
                        if (attribute.AttributeType == typeof(PyKeywordOnlyAttribute) || attribute.AttributeType == typeof(PyPackedArgumentsAttribute) ||
                            attribute.AttributeType == typeof(ParamArrayAttribute))
                            forwarded.SetCustomAttribute(new CustomAttributeBuilder(attribute.Constructor,
                                attribute.ConstructorArguments.Select(argument => argument.Value).ToArray()));
                    body.Emit(OpCodes.Ldarg, (short)(index + 1));
                }
                body.Emit(OpCodes.Call, constructor);
                body.Emit(OpCodes.Ret);
            }
            if (accessible.Length == 0)
            {
                var body = type.DefineConstructor(MethodAttributes.Private, CallingConventions.Standard, Type.EmptyTypes).GetILGenerator();
                body.Emit(OpCodes.Newobj, typeof(InvalidOperationException).GetConstructor(Type.EmptyTypes)!);
                body.Emit(OpCodes.Throw);
            }
            return type.CreateType();
        }

        internal static Type[] ClassBases(ITuple values) => Enumerable.Range(0, values.Length)
            .Select(index => values[index] as Type ?? throw new InvalidCastException("type() bases must be types")).ToArray();

        internal static object? Create(Type metaclass, object?[] args, IDictionary<string, object?>? keywords)
        {
            if (args.Length >= 2 && args[1] is ITuple bases) metaclass = Select(metaclass, ClassBases(bases));
            object? construct = Builtins.getattr(metaclass, "__new__", New);
            var previous = _creating;
            _creating = null;
            try
            {
                object? result = Builtins.__invoke_kw(construct, [metaclass, .. args], keywords);
                if (result is Type cls && Builtins.IsSubclass(Of(cls), metaclass) &&
                    (object?)Builtins.getattr(metaclass, "__init__", null) is object initialize)
                    Builtins.__invoke_kw(initialize, [cls, .. args], keywords);
                return result;
            }
            finally { _creating = previous; }
        }

        internal static T Write<T>(Type type, string name, T value)
        {
            if (_creating is { } frame && frame.Storage == type) Builtins.__setitem(frame.Namespace, name, value);
            return value;
        }

        internal static void Delete(Type type, string name)
        {
            if (_creating is not { } frame || frame.Storage != type || !frame.Namespace.Contains(name))
                throw new NameError($"name '{name}' is not defined", name: name);
            frame.Namespace.Remove(name);
        }

        internal static object? Publish(Type type, string name)
        {
            var original = PyClassDescriptors.DeclaredNamespace(type);
            if (original.Contains(name)) Write(type, name, original[name]);
            return null;
        }

        internal static dynamic? Read(Type type, string name, Type module, string moduleName)
        {
            if (_creating is { } frame && frame.Storage == type && frame.Namespace.Contains(name))
                return frame.Namespace[name];
            return PyClassDescriptors.ReadBodyName(PyClassDescriptors.Unassigned, name, module, moduleName);
        }

        internal static IDictionary PrepareNamespace(object? metaclass, string name, ITuple bases,
            IDictionary<string, object?>? keywords)
        {
            object? prepare = Builtins.getattr(metaclass, "__prepare__", null);
            return prepare == null ? new OrderedDictionary<string, object?>() :
                (object?)Builtins.__invoke_kw(prepare, [name, bases], keywords) as IDictionary ??
                throw new InvalidCastException("__prepare__ must return a mapping");
        }

        internal static void Define(Type target, Type? declared, string name, string module, Type[] bases, string[] names,
            IDictionary<string, object?>? keywords)
        {
            Type storage = target;
            PyTuple<object?>? typeParameters = null;
            PyTuple<object?>? originalBases = null;
            if (target.IsGenericTypeDefinition)
            {
                Type[] definitions = target.GetGenericArguments();
                Type[] representatives = definitions.Select(parameter => parameter.GetGenericParameterConstraints().FirstOrDefault() ?? typeof(object)).ToArray();
                storage = target.MakeGenericType(representatives);
                typeParameters = new PyTuple<object?>(definitions.Select(parameter => new _typing.TypeVar(parameter.Name, [],
                    parameter.GetGenericParameterConstraints().FirstOrDefault(), false, false, true, Type.Missing, null)
                { __module__ = module }));
                Type generic = typeof(_typing.Generic);
                originalBases = new PyTuple<object?>([.. bases, new types.GenericAlias(generic, typeParameters)]);
                if (!bases.Any(parent => Builtins.DirectSubclass(parent, generic))) bases = [.. bases, generic];
            }
            Type chosen = Select(declared, bases);
            var basis = new PyTuple<Type>(bases);
            IDictionary ns = PrepareNamespace(chosen, name, basis, keywords);
            Builtins.__setitem(ns, "__module__", module);
            Builtins.__setitem(ns, "__qualname__", name);
            if (typeParameters != null)
            {
                Builtins.__setitem(ns, "__type_params__", typeParameters);
                Builtins.__setitem(ns, "__orig_bases__", originalBases);
            }
            object?[] create = [chosen, name, basis, ns];

            var previous = _creating;
            _creating = new Creation(target, storage, chosen, name, bases, ns);
            try
            {
                RuntimeHelpers.RunClassConstructor(storage.TypeHandle);
                IDictionary original = PyClassDescriptors.DeclaredNamespace(storage);
                foreach (string member in names)
                    if (!ns.Contains(member) && original.Contains(member)) Builtins.__setitem(ns, member, original[member]);
                object? construct = Builtins.getattr(chosen, "__new__", New);
                var result = (object?)Builtins.__invoke_kw(construct, create, keywords);
                if (!ReferenceEquals(result, target) || !Definitions.TryGetValue(target, out _))
                    throw new NotSupportedException("a metaclass must initialize and return its compiled class");
                object? initialize = Builtins.getattr(chosen, "__init__", null);
                if (initialize != null) Builtins.__invoke_kw(initialize, [target, name, basis, ns], keywords);
            }
            catch
            {
                Definitions.Remove(target);
                throw;
            }
            finally { _creating = previous; }
        }
    }

    internal static partial class Builtins
    {
        public static void __define_metaclass_type(Type target, Type? declared, string name, string module, Type[] bases,
            string[] names, IDictionary<string, object?>? keywords) =>
            PyMetaclasses.Define(target, declared, name, module, bases, names, keywords);

        public static T __class_namespace_set<T>(Type type, string name, T value) => PyMetaclasses.Write(type, name, value);
        public static object? __class_namespace_publish(Type type, string name) => PyMetaclasses.Publish(type, name);
        public static void __class_namespace_delete(Type type, string name) => PyMetaclasses.Delete(type, name);
        public static dynamic? __class_namespace_read(Type type, string name, Type module, string moduleName) =>
            PyMetaclasses.Read(type, name, module, moduleName);
    }
}

namespace System.Runtime.CompilerServices
{
    // Runtime subclasses can inherit the internal storage of a Typhon-generated base class.
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}
