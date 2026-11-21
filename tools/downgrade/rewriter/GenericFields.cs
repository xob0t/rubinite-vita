using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Serialized fields of a generic type: Unity 2020.1 and later write them, Unity 2018.2 writes none but List<T> and
// ExposedReference<T> (the builder's typemodel follows 2018.2). Each such field came back null or zeroed at run time:
// the 12 PugTool data types' ids and names (SODataBase<DO>.uniqueId, a UniqueId<DO>: no level, character or item
// could be found by id, so GameStartup never loaded the title and every level's LevelManager failed), the game
// flags' values and defaults (GameFlagBase<T>.data/defaultValue), the behaviour tree nodes' OnExit
// (UnityEvent<Node, Node>: an NRE at each node's start), other UnityEvent<T> fields with their persistent calls,
// ParticleWallMap's SerializableDictionary. This pass gives each a type 2018.2 serializes, with the same name and
// layout, so the data the export has for it is written and read back:
//   - a field of a closed generic class in a non-generic type: a non-generic [Serializable] subclass of that class
//     (RubSerialized.<name>), the field retyped to it and its "new T()" stores to the subclass;
//   - a field of a generic struct in a generic class (GameFlagBase<T>.Data): in each non-generic subclass of it in
//     the module, a field of the same name of a non-generic struct of the same fields (RubSerialized.<class>_<field>),
//     copied to the inherited one (renamed rub_<field>) after deserialization and back before serialization
//     (ISerializationCallbackReceiver, which the subclass gains);
//   - a field of a generic class in a generic class whose type parameters its layout doesn't use
//     (DegenericizedTypes: PugTool's UniqueId<DO>): the class loses its type parameters, in every assembly.
// Any other serialized generic field is reported (UNRESOLVED), so a new release of the game is noticed.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // Generic classes made non-generic: (full name, new name). Their type parameters may appear in constraints only.
    static readonly string[][] DegenericizedTypes =
    {
        new[] { "PugTool.Unity.StringList.UniqueId`1", "UniqueId" },
    };

    const string SerializedNamespace = "RubSerialized";

    static int SerializeGenericFields(ModuleDefinition module)
    {
        int count = DegenericizeTypes(module);
        var subclasses = new Dictionary<string, TypeDefinition>();
        foreach (TypeDefinition type in AllTypes(module.Types).ToArray())
        {
            if (type.Namespace == SerializedNamespace || !IsSerializedHost(type)) continue;
            foreach (FieldDefinition field in type.Fields.ToArray())
            {
                if (!IsSerializedField(field)) continue;
                TypeReference element = field.FieldType;
                if (element is ArrayType) element = ((ArrayType)element).ElementType;
                var list = element as GenericInstanceType;
                if (list != null && list.ElementType.FullName == "System.Collections.Generic.List`1") element = list.GenericArguments[0];
                var generic = element as GenericInstanceType;
                if (generic == null || generic.ElementType.FullName == "UnityEngine.ExposedReference`1") continue;
                TypeDefinition definition = Resolved(generic);
                if (definition != null && IsObjectType(definition))
                {
                    if (type.HasGenericParameters || ContainsGenericParameter(generic))
                        problems.Add(module.Name + ": SerializeGenericFields: no rule for a reference to a generic object type in a generic class: " +
                                     type.FullName + "::" + field.Name);
                    else
                    {
                        count += ObjectStandIn(module, type, field, generic);
                        Count("generic field " + type.FullName + "::" + field.Name, 1);
                    }
                    continue;
                }
                if (definition == null || definition.IsInterface || definition.IsAbstract) continue;
                if (definition.Namespace == "System" || definition.Namespace.StartsWith("System.")) continue;
                if (!definition.IsSerializable) continue;
                string site = type.FullName + "::" + field.Name + " (" + field.FieldType.FullName + ")";
                if (element != field.FieldType)
                {
                    problems.Add(module.Name + ": SerializeGenericFields: a generic element type in an array or list: " + site);
                    continue;
                }
                bool open = ContainsGenericParameter(generic);
                if (!open && !definition.IsValueType)
                {
                    count += SerializedSubclass(module, type, field, generic, definition, subclasses);
                    Count("generic field " + type.FullName + "::" + field.Name, 1);
                }
                else if (open && definition.IsValueType && type.HasGenericParameters)
                {
                    int made = ShadowFields(module, type, field, generic, definition);
                    Count("generic field " + type.FullName + "::" + field.Name, made);
                    count += made;
                }
                else problems.Add(module.Name + ": SerializeGenericFields: no rule for " + site);
            }
        }
        return count + CloseSerializationCallbacks(module);
    }

    // A type whose fields Unity serializes: a MonoBehaviour or ScriptableObject, or a [Serializable] class or struct.
    static bool IsSerializedHost(TypeDefinition type)
    {
        if (type.IsInterface || type.IsEnum) return false;
        if (type.IsSerializable) return true;
        TypeDefinition current = type;
        for (int guard = 0; current != null && current.BaseType != null && guard < 64; guard++)
        {
            string name = current.BaseType.FullName;
            if (name == "UnityEngine.MonoBehaviour" || name == "UnityEngine.ScriptableObject") return true;
            current = Resolved(current.BaseType);
        }
        return false;
    }

    static bool IsSerializedField(FieldDefinition field)
    {
        if (field.IsStatic || field.IsLiteral || field.IsInitOnly || field.IsNotSerialized) return false;
        return field.IsPublic || field.CustomAttributes.Any(a => a.AttributeType.Name == "SerializeField");
    }

    static bool IsObjectType(TypeDefinition type)
    {
        for (int guard = 0; type != null && guard < 64; guard++)
        {
            if (type.FullName == "UnityEngine.Object") return true;
            type = type.BaseType == null ? null : Resolved(type.BaseType);
        }
        return false;
    }

    static TypeDefinition Resolved(TypeReference type)
    {
        try { return type.Resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }

    static bool ContainsGenericParameter(TypeReference type)
    {
        if (type is GenericParameter) return true;
        var generic = type as GenericInstanceType;
        if (generic != null) return generic.GenericArguments.Any(ContainsGenericParameter);
        var specification = type as TypeSpecification;
        return specification != null && ContainsGenericParameter(specification.ElementType);
    }

    // RubSerialized.<name>: [Serializable] class <name> : <generic> { public <name>() : base() {} }, one per closed type
    // in the module; the field becomes one, and each "newobj <generic>::.ctor()" stored into it makes one.
    static int SerializedSubclass(ModuleDefinition module, TypeDefinition host, FieldDefinition field, GenericInstanceType generic,
        TypeDefinition definition, Dictionary<string, TypeDefinition> subclasses)
    {
        TypeDefinition subclass;
        if (!subclasses.TryGetValue(generic.FullName, out subclass))
        {
            string name = SerializedName(generic);
            subclass = new TypeDefinition(SerializedNamespace, name,
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Serializable | TypeAttributes.BeforeFieldInit, generic);
            MethodDefinition baseCtor = definition.Methods.SingleOrDefault(m => m.IsConstructor && !m.IsStatic && !m.HasParameters &&
                (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly));
            if (baseCtor == null)
            {
                problems.Add(module.Name + ": SerializeGenericFields: " + generic.FullName + " has no constructor without parameters");
                return 0;
            }
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            var il = ctor.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, OnGenericInstance(module, baseCtor, generic)));
            il.Append(il.Create(OpCodes.Ret));
            subclass.Methods.Add(ctor);
            module.Types.Add(subclass);
            subclasses[generic.FullName] = subclass;
        }
        MethodDefinition subclassCtor = subclass.Methods.Single(m => m.IsConstructor);
        field.FieldType = subclass;
        // The stores: each must store a new instance of the generic class made without arguments.
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode != OpCodes.Stfld || !(instruction.Operand is FieldReference)) continue;
                    var stored = (FieldReference)instruction.Operand;
                    if (stored.Name != field.Name || stored.DeclaringType.FullName != host.FullName) continue;
                    Instruction value = instruction.Previous;
                    var made = value == null ? null : value.Operand as MethodReference;
                    if (value != null && value.OpCode == OpCodes.Newobj && made.Name == ".ctor" && !made.HasParameters &&
                        made.DeclaringType.FullName == generic.FullName)
                        value.Operand = subclassCtor;
                    else if (value != null && value.OpCode == OpCodes.Ldnull) { }
                    else problems.Add(module.Name + ": SerializeGenericFields: a store into " + host.FullName + "::" + field.Name +
                                      " of something other than a new " + generic.FullName + " in " + method.FullName);
                }
        return 1;
    }

    // UnityEvent`2<BehaviourTreeNode.Node,BehaviourTreeNode.Node> -> UnityEvent_Node_Node.
    static string SerializedName(TypeReference type)
    {
        var generic = type as GenericInstanceType;
        string name = type.Name;
        int tick = name.IndexOf('`');
        if (tick >= 0) name = name.Substring(0, tick);
        if (generic != null) name += "_" + string.Join("_", generic.GenericArguments.Select(SerializedName).ToArray());
        if (type.DeclaringType != null && generic == null) name = SerializedName(type.DeclaringType) + "_" + name;
        return name.Replace("[]", "Array");
    }

    // A method of a generic type's definition, as a reference on one of its instances.
    static MethodReference OnGenericInstance(ModuleDefinition module, MethodDefinition method, GenericInstanceType owner)
    {
        // A new reference: for a method of this module, ImportReference gives back the definition itself.
        MethodReference imported = module.ImportReference(method);
        var reference = new MethodReference(imported.Name, imported.ReturnType, module.ImportReference(owner))
        {
            HasThis = imported.HasThis,
            ExplicitThis = imported.ExplicitThis,
            CallingConvention = imported.CallingConvention,
        };
        foreach (ParameterDefinition parameter in imported.Parameters) reference.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        return reference;
    }

    // A field of a definition, as a reference on an instance of its declaring type (its type stays the declared one,
    // in the declaring type's parameters, as a field signature has it).
    static FieldReference FieldOnInstance(ModuleDefinition module, FieldDefinition field, TypeReference owner)
    {
        FieldReference reference = module.ImportReference(field);
        return new FieldReference(field.Name, reference.FieldType, module.ImportReference(owner));
    }

    // GameFlagBase<T>.data (a GameFlagBase<T>.Data, a struct of T): each subclass GameFlagBool : GameFlagBase<bool> in the
    // module gets "public RubSerialized.GameFlagBool_data data", a struct of the same serialized fields with T bound,
    // and copies it to and from the inherited field (renamed rub_data: one name serialized once) as Unity deserializes
    // and serializes it.
    static int ShadowFields(ModuleDefinition module, TypeDefinition host, FieldDefinition field, GenericInstanceType generic,
        TypeDefinition definition)
    {
        string name = field.Name;
        if (host.Interfaces.Any(i => i.InterfaceType.Name == "ISerializationCallbackReceiver") && !callbacks.Any(c => c.DeclaringType == host))
        {
            problems.Add(module.Name + ": SerializeGenericFields: " + host.FullName + " has its own serialization callbacks");
            return 0;
        }
        var subclasses = AllTypes(module.Types).Where(t => !t.HasGenericParameters && t.BaseType is GenericInstanceType &&
            ((GenericInstanceType)t.BaseType).ElementType.Resolve() == host).ToArray();
        field.Name = "rub_" + name;
        field.IsNotSerialized = true;
        // The references on the class's instances (GameFlagBase<bool>::data, GameFlagBase<T>::data in its own code)
        // name the field themselves.
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    var reference = instruction.Operand as FieldReference;
                    if (reference == null || reference is FieldDefinition || reference.Name != name) continue;
                    var owner = reference.DeclaringType as GenericInstanceType;
                    if (owner != null && owner.ElementType.Resolve() == host) reference.Name = field.Name;
                }
        TypeDefinition receiver = target["UnityEngine.ISerializationCallbackReceiver"];
        int made = 0;
        foreach (TypeDefinition subclass in subclasses)
        {
            var baseType = (GenericInstanceType)subclass.BaseType;
            var map = new Dictionary<string, TypeReference>();
            for (int i = 0; i < host.GenericParameters.Count; i++) map[host.GenericParameters[i].Name] = baseType.GenericArguments[i];
            // The struct's own instance, with the host's arguments for its parameters (a nested type of a generic class
            // repeats them).
            var bound = new GenericInstanceType(generic.ElementType);
            foreach (TypeReference argument in generic.GenericArguments) bound.GenericArguments.Add(Bind(argument, map));
            var structMap = new Dictionary<string, TypeReference>();
            for (int i = 0; i < definition.GenericParameters.Count; i++) structMap[definition.GenericParameters[i].Name] = bound.GenericArguments[i];

            var shadowType = new TypeDefinition(SerializedNamespace, subclass.Name + "_" + name,
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.Serializable |
                TypeAttributes.BeforeFieldInit, module.ImportReference(target["System.ValueType"]));
            var copied = new List<KeyValuePair<FieldDefinition, FieldDefinition>>();
            foreach (FieldDefinition inner in definition.Fields.Where(IsSerializedField))
            {
                TypeReference innerType = Bind(inner.FieldType, structMap);
                if (ContainsGenericParameter(innerType) || innerType is GenericInstanceType)
                {
                    problems.Add(module.Name + ": SerializeGenericFields: " + definition.FullName + "::" + inner.Name + " is generic in " + subclass.FullName);
                    return made;
                }
                var shadowField = new FieldDefinition(inner.Name, FieldAttributes.Public, module.ImportReference(innerType));
                shadowType.Fields.Add(shadowField);
                copied.Add(new KeyValuePair<FieldDefinition, FieldDefinition>(inner, shadowField));
            }
            module.Types.Add(shadowType);
            var shadow = new FieldDefinition(name, FieldAttributes.Public, shadowType);
            subclass.Fields.Add(shadow);

            FieldReference inherited = FieldOnInstance(module, field, baseType);
            MethodDefinition after = CallbackMethod(module, subclass, "OnAfterDeserialize");
            MethodDefinition before = CallbackMethod(module, subclass, "OnBeforeSerialize");
            var afterIl = after.Body.GetILProcessor();
            var beforeIl = before.Body.GetILProcessor();
            foreach (var pair in copied)
            {
                FieldReference innerOnBound = FieldOnInstance(module, pair.Key, bound);
                // inherited.x = shadow.x
                afterIl.Append(afterIl.Create(OpCodes.Ldarg_0));
                afterIl.Append(afterIl.Create(OpCodes.Ldflda, inherited));
                afterIl.Append(afterIl.Create(OpCodes.Ldarg_0));
                afterIl.Append(afterIl.Create(OpCodes.Ldflda, shadow));
                afterIl.Append(afterIl.Create(OpCodes.Ldfld, pair.Value));
                afterIl.Append(afterIl.Create(OpCodes.Stfld, innerOnBound));
                // shadow.x = inherited.x
                beforeIl.Append(beforeIl.Create(OpCodes.Ldarg_0));
                beforeIl.Append(beforeIl.Create(OpCodes.Ldflda, shadow));
                beforeIl.Append(beforeIl.Create(OpCodes.Ldarg_0));
                beforeIl.Append(beforeIl.Create(OpCodes.Ldflda, inherited));
                beforeIl.Append(beforeIl.Create(OpCodes.Ldfld, innerOnBound));
                beforeIl.Append(beforeIl.Create(OpCodes.Stfld, pair.Value));
            }
            if (!subclass.Interfaces.Any(i => i.InterfaceType.FullName == receiver.FullName))
                subclass.Interfaces.Add(new InterfaceImplementation(module.ImportReference(receiver)));
            made++;
        }
        if (made == 0) problems.Add(module.Name + ": SerializeGenericFields: no subclass of " + host.FullName + " in the module for " + name);
        return made;
    }

    // A reference to objects of a generic class (FlagSetting's List<GameFlagBase<bool>> allBoolFlag): the field is
    // renamed rub_<field> and not serialized; a field of the old name, of UnityEngine.Object in the same shape (one,
    // an array, a List), holds the references, and the class's serialization callbacks convert between the two
    // (RubCompat.SerializedFields: Cast/ToArray/ToList after deserialization, FromObject/FromArray/FromList before
    // serialization).
    static int ObjectStandIn(ModuleDefinition module, TypeDefinition host, FieldDefinition field, GenericInstanceType generic)
    {
        if (host.Interfaces.Any(i => i.InterfaceType.Name == "ISerializationCallbackReceiver") && !callbacks.Any(c => c.DeclaringType == host))
        {
            problems.Add(module.Name + ": SerializeGenericFields: " + host.FullName + " has its own serialization callbacks");
            return 0;
        }
        TypeReference objectType = module.ImportReference(target["UnityEngine.Object"]);
        TypeReference standInType;
        string to, from;
        if (field.FieldType is ArrayType)
        {
            standInType = new ArrayType(objectType);
            to = "ToArray";
            from = "FromArray";
        }
        else if (field.FieldType != generic)
        {
            var list = new GenericInstanceType(((GenericInstanceType)field.FieldType).ElementType);
            list.GenericArguments.Add(objectType);
            standInType = list;
            to = "ToList";
            from = "FromList";
        }
        else
        {
            standInType = objectType;
            to = "Cast";
            from = "FromObject";
        }
        string name = field.Name;
        field.Name = "rub_" + name;
        field.IsNotSerialized = true;
        field.CustomAttributes.Clear();
        var standIn = new FieldDefinition(name, FieldAttributes.Public, standInType);
        host.Fields.Add(standIn);
        TypeReference argument = module.ImportReference(generic);
        MethodDefinition after = CallbackMethod(module, host, "OnAfterDeserialize");
        MethodDefinition before = CallbackMethod(module, host, "OnBeforeSerialize");
        var afterIl = after.Body.GetILProcessor();
        afterIl.Append(afterIl.Create(OpCodes.Ldarg_0));
        afterIl.Append(afterIl.Create(OpCodes.Ldarg_0));
        afterIl.Append(afterIl.Create(OpCodes.Ldfld, standIn));
        afterIl.Append(afterIl.Create(OpCodes.Call, CompatMethod(module, "SerializedFields", to, argument)));
        afterIl.Append(afterIl.Create(OpCodes.Stfld, field));
        var beforeIl = before.Body.GetILProcessor();
        beforeIl.Append(beforeIl.Create(OpCodes.Ldarg_0));
        beforeIl.Append(beforeIl.Create(OpCodes.Ldarg_0));
        beforeIl.Append(beforeIl.Create(OpCodes.Ldfld, field));
        beforeIl.Append(beforeIl.Create(OpCodes.Call, CompatMethod(module, "SerializedFields", from, argument)));
        beforeIl.Append(beforeIl.Create(OpCodes.Stfld, standIn));
        TypeDefinition receiver = target["UnityEngine.ISerializationCallbackReceiver"];
        if (!host.Interfaces.Any(i => i.InterfaceType.FullName == receiver.FullName))
            host.Interfaces.Add(new InterfaceImplementation(module.ImportReference(receiver)));
        return 1;
    }

    // The subclass's ISerializationCallbackReceiver method, made on first use and closed with its ret at the end of
    // the pass (CloseSerializationCallbacks), so each shadowed field appends its copies.
    static MethodDefinition CallbackMethod(ModuleDefinition module, TypeDefinition type, string name)
    {
        MethodDefinition method = type.Methods.SingleOrDefault(m => m.Name == name && !m.HasParameters);
        if (method != null) return method;
        method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Final | MethodAttributes.HideBySig |
            MethodAttributes.NewSlot | MethodAttributes.Virtual, module.TypeSystem.Void);
        type.Methods.Add(method);
        callbacks.Add(method);
        return method;
    }

    static readonly List<MethodDefinition> callbacks = new List<MethodDefinition>();

    // The callbacks' rets (each shadowed field appended its copies).
    static int CloseSerializationCallbacks(ModuleDefinition module)
    {
        foreach (MethodDefinition method in callbacks) method.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
        callbacks.Clear();
        return 0;
    }

    static TypeReference Bind(TypeReference type, Dictionary<string, TypeReference> map)
    {
        var parameter = type as GenericParameter;
        if (parameter != null)
        {
            TypeReference bound;
            return map.TryGetValue(parameter.Name, out bound) ? bound : type;
        }
        var generic = type as GenericInstanceType;
        if (generic != null)
        {
            var result = new GenericInstanceType(generic.ElementType);
            foreach (TypeReference argument in generic.GenericArguments) result.GenericArguments.Add(Bind(argument, map));
            return result;
        }
        var array = type as ArrayType;
        if (array != null) return new ArrayType(Bind(array.ElementType, map), array.Rank);
        return type;
    }

    // ---------------------------------------------------------------- generic classes made non-generic

    static int DegenericizeTypes(ModuleDefinition module)
    {
        int count = 0;
        foreach (string[] rule in DegenericizedTypes)
        {
            TypeDefinition type = module.GetType(rule[0]);
            if (type != null)
            {
                foreach (GenericParameter parameter in type.GenericParameters)
                    if (UsesParameter(type, parameter))
                    {
                        problems.Add(module.Name + ": SerializeGenericFields: " + rule[0] + " uses its type parameter " + parameter.Name);
                        return count;
                    }
                type.GenericParameters.Clear();
                type.Name = rule[1];
                Count("degenericized " + rule[0], 1);
                count++;
            }
        }
        // Every reference to the old type's instances, in this module, becomes the plain type.
        // By the old name, and by the new one (the definition, renamed above, still has its instances in this module).
        var names = DegenericizedTypes.ToDictionary(r => r[0], r => r[1]);
        foreach (string[] rule in DegenericizedTypes) names[rule[0].Substring(0, rule[0].LastIndexOf('.') + 1) + rule[1]] = rule[1];
        int replaced = 0;
        Func<TypeReference, TypeReference> map = null;
        map = t => MapDegenericized(module, t, names, ref replaced);
        foreach (TypeDefinition type in AllTypes(module.Types))
        {
            if (type.BaseType != null) type.BaseType = map(type.BaseType);
            foreach (InterfaceImplementation implementation in type.Interfaces) implementation.InterfaceType = map(implementation.InterfaceType);
            foreach (FieldDefinition field in type.Fields) field.FieldType = map(field.FieldType);
            foreach (PropertyDefinition property in type.Properties) property.PropertyType = map(property.PropertyType);
            foreach (MethodDefinition method in type.Methods)
            {
                method.ReturnType = map(method.ReturnType);
                foreach (ParameterDefinition parameter in method.Parameters) parameter.ParameterType = map(parameter.ParameterType);
                if (!method.HasBody) continue;
                foreach (VariableDefinition variable in method.Body.Variables) variable.VariableType = map(variable.VariableType);
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is TypeReference) instruction.Operand = map((TypeReference)instruction.Operand);
                    else if (instruction.Operand is MethodReference) instruction.Operand = MapMember(module, (MethodReference)instruction.Operand, map);
                    else if (instruction.Operand is FieldReference && !(instruction.Operand is FieldDefinition))
                    {
                        var field = (FieldReference)instruction.Operand;
                        TypeReference owner = map(field.DeclaringType), fieldType = map(field.FieldType);
                        if (owner != field.DeclaringType || fieldType != field.FieldType)
                        {
                            var local = owner as TypeDefinition;
                            instruction.Operand = local != null && local.Module == module ? (FieldReference)local.Fields.Single(f => f.Name == field.Name)
                                : new FieldReference(field.Name, fieldType, owner);
                        }
                    }
                }
            }
        }
        if (replaced > 0) Count("degenericized references", replaced);
        return count + replaced;
    }

    static MethodReference MapMember(ModuleDefinition module, MethodReference method, Func<TypeReference, TypeReference> map)
    {
        if (method is MethodDefinition) return method;
        var instance = method as GenericInstanceMethod;
        if (instance != null)
        {
            MethodReference element = MapMember(module, instance.ElementMethod, map);
            var arguments = instance.GenericArguments.Select(map).ToArray();
            if (element == instance.ElementMethod && arguments.SequenceEqual(instance.GenericArguments)) return method;
            var result = new GenericInstanceMethod(element);
            foreach (TypeReference argument in arguments) result.GenericArguments.Add(argument);
            return result;
        }
        TypeReference owner = map(method.DeclaringType);
        TypeReference returnType = map(method.ReturnType);
        var parameters = method.Parameters.Select(p => map(p.ParameterType)).ToArray();
        if (owner == method.DeclaringType && returnType == method.ReturnType &&
            parameters.SequenceEqual(method.Parameters.Select(p => p.ParameterType))) return method;
        var local = owner as TypeDefinition;
        if (local != null && local.Module == module)
            return local.Methods.Single(m => m.Name == method.Name && m.Parameters.Count == parameters.Length &&
                m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters.Select(p => p.FullName)));
        var mapped = new MethodReference(method.Name, returnType, owner)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };
        foreach (GenericParameter parameter in method.GenericParameters) mapped.GenericParameters.Add(new GenericParameter(parameter.Name, mapped));
        foreach (TypeReference parameter in parameters) mapped.Parameters.Add(new ParameterDefinition(parameter));
        return mapped;
    }

    static TypeReference MapDegenericized(ModuleDefinition module, TypeReference type, Dictionary<string, string> names, ref int replaced)
    {
        var generic = type as GenericInstanceType;
        if (generic != null)
        {
            string name;
            if (names.TryGetValue(generic.ElementType.FullName, out name))
            {
                replaced++;
                return Plain(module, generic.ElementType, name);
            }
            bool changed = false;
            var arguments = new List<TypeReference>();
            foreach (TypeReference argument in generic.GenericArguments)
            {
                TypeReference mapped = MapDegenericized(module, argument, names, ref replaced);
                changed |= mapped != argument;
                arguments.Add(mapped);
            }
            if (!changed) return type;
            var result = new GenericInstanceType(generic.ElementType);
            foreach (TypeReference argument in arguments) result.GenericArguments.Add(argument);
            return result;
        }
        var array = type as ArrayType;
        if (array != null)
        {
            TypeReference element = MapDegenericized(module, array.ElementType, names, ref replaced);
            return element == array.ElementType ? type : new ArrayType(element, array.Rank);
        }
        var byReference = type as ByReferenceType;
        if (byReference != null)
        {
            TypeReference element = MapDegenericized(module, byReference.ElementType, names, ref replaced);
            return element == byReference.ElementType ? type : new ByReferenceType(element);
        }
        return type;
    }

    // The degenericized type: its definition in this module, or a reference to it in the module that defines it.
    static TypeReference Plain(ModuleDefinition module, TypeReference element, string name)
    {
        var definition = element as TypeDefinition;
        if (definition != null) return definition;
        TypeDefinition local = module.GetType(element.Namespace + "." + name);
        if (local != null) return local;
        var reference = new TypeReference(element.Namespace, name, module, element.Scope, element.IsValueType);
        return reference;
    }

    // Whether a type's members name one of its type parameters other than in constraints.
    static bool UsesParameter(TypeDefinition type, GenericParameter parameter)
    {
        Func<TypeReference, bool> uses = null;
        uses = t =>
        {
            if (t == null) return false;
            var p = t as GenericParameter;
            if (p != null) return p.Owner == type && p.Position == parameter.Position;
            var g = t as GenericInstanceType;
            // The type over its own parameters (a member of it, in its own code) becomes the plain type.
            if (g != null && g.ElementType == type &&
                g.GenericArguments.Select((a, i) => a is GenericParameter && ((GenericParameter)a).Owner == type && ((GenericParameter)a).Position == i).All(x => x))
                return false;
            if (g != null && g.GenericArguments.Any(uses)) return true;
            var s = t as TypeSpecification;
            return s != null && uses(s.ElementType);
        };
        if (type.BaseType != null && uses(type.BaseType)) return true;
        foreach (FieldDefinition field in type.Fields) if (uses(field.FieldType)) return true;
        foreach (MethodDefinition method in type.Methods)
        {
            if (uses(method.ReturnType) || method.Parameters.Any(p => uses(p.ParameterType))) return true;
            if (!method.HasBody) continue;
            if (method.Body.Variables.Any(v => uses(v.VariableType))) return true;
            foreach (Instruction instruction in method.Body.Instructions)
            {
                var t = instruction.Operand as TypeReference;
                var m = instruction.Operand as MemberReference;
                if (t != null && uses(t)) return true;
                if (t == null && m != null && uses(m.DeclaringType)) return true;
            }
        }
        return type.NestedTypes.Count > 0;
    }
}
