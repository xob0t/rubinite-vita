using System;
using System.Linq;
using Mono.Cecil;

// Main memory on the PS Vita (docs/performance.md, Main memory): code the game never runs but IL2CPP compiles anyway.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // mainmem (RUB_TRIM_UNITASK, PS Vita default 1): UniTask<T>.SuppressCancellationThrow returns UniTask<(bool, T)>, and
    // IL2CPP writes every method of every generic instance it meets, so each UniTask<T> brings UniTask<(bool, T)>, which
    // brings UniTask<(bool, (bool, T))>, and so on to IL2CPP's depth limit of 7, each level with its awaiters, its
    // IsCanceledSource, the Task<T>, ValueTask<T> and TaskFactory<T> it converts to, their comparers and enumerators: a
    // quarter of the generic C++ (56 of 213 MB in the 04:26 build's Bulk_Generics/GenericMethods: work/mainmem/gencode.py).
    // Nothing calls it but UniTask's own generic Timeout<T> and TimeoutWithoutException<T> (no game or plugin assembly
    // names any of them: the 04:26 build's Managed folder), so those three go, with IsCanceledSource and the two async
    // methods' state machines. The non-generic SuppressCancellationThrow, Timeout and TimeoutWithoutException stay.
    static int TrimUniTaskRecursion(ModuleDefinition module)
    {
        TypeDefinition task = module.GetType("Cysharp.Threading.Tasks.UniTask`1");
        TypeDefinition extensions = module.GetType("Cysharp.Threading.Tasks.UniTaskExtensions");
        if (task == null || extensions == null) return 0;
        Count("type Cysharp.Threading.Tasks.UniTask`1", 1);
        int count = 0;
        MethodDefinition suppress = task.Methods.Single(m => m.Name == "SuppressCancellationThrow" && !m.HasParameters);
        task.Methods.Remove(suppress);
        count++;
        TypeDefinition source = task.NestedTypes.Single(t => t.Name == "IsCanceledSource");
        task.NestedTypes.Remove(source);
        count++;
        foreach (MethodDefinition method in extensions.Methods
                     .Where(m => (m.Name == "Timeout" || m.Name == "TimeoutWithoutException") && m.HasGenericParameters).ToList())
        {
            CustomAttribute machine = method.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "AsyncStateMachineAttribute");
            var machineType = machine == null ? null : machine.ConstructorArguments[0].Value as TypeReference;
            TypeDefinition nested = machineType == null ? null : extensions.NestedTypes.FirstOrDefault(t => t.Name == machineType.Name);
            if (nested != null)
            {
                extensions.NestedTypes.Remove(nested);
                count++;
            }
            extensions.Methods.Remove(method);
            count++;
        }
        if (count != 6) throw new InvalidOperationException("TrimUniTaskRecursion: UniTask is not the version it was written for (" + count + " of 6)");
        return count;
    }

    // mainmem 2 (RUB_TRIM_UNITASK too): UniTask.WhenAll and WhenAny for 2 to 15 tasks return tuples of 2 to 16 values
    // (WhenAny's start with the winner's index), each with a promise class of its own, and UniTaskExtensions lets
    // `await (a, b, ...)` a tuple of 2 to 15 tasks. IL2CPP writes all of them over object, with every ValueTuple`8
    // nesting and those tuples' own Equals, GetHashCode, CompareTo and ToString: 20 of the 129 MB of generic function
    // bodies hold a tuple of 3 or more (work/mainmem/tuplesize.py). No game or plugin assembly names any of them (the
    // rewritten ones and the game's own Managed folder, UniTask.Linq/TextMeshPro/DOTween included:
    // work/mainmem/jsontrim/Ext2.cs), so 27 of the methods, their 27 promise classes and the 28 tuple GetAwaiters go.
    // WhenAll/WhenAny over arrays and enumerables, WhenAny(UniTask<T>, UniTask) and WhenAny over two tasks (below) stay.
    static int TrimUniTaskWhenAll(ModuleDefinition module)
    {
        TypeDefinition task = module.GetType("Cysharp.Threading.Tasks.UniTask");
        TypeDefinition extensions = module.GetType("Cysharp.Threading.Tasks.UniTaskExtensions");
        if (task == null || extensions == null) return 0;
        // WhenAny over two tasks stays: the non-generic Timeout and TimeoutWithoutException await
        // WhenAny<bool, bool>(task.SuppressCancellationThrow(), delay), one instance over bool.
        Func<string, int> arity = name => int.Parse(name.Substring(name.IndexOf('`') + 1));
        var methods = task.Methods.Where(m => (m.Name == "WhenAll" && m.GenericParameters.Count >= 2) ||
                                              (m.Name == "WhenAny" && m.GenericParameters.Count >= 3)).ToList();
        var promises = task.NestedTypes.Where(t => (t.Name.StartsWith("WhenAllPromise`") && arity(t.Name) >= 2) ||
                                                   (t.Name.StartsWith("WhenAnyPromise`") && arity(t.Name) >= 3)).ToList();
        var awaiters = extensions.Methods.Where(m => m.Name == "GetAwaiter" && m.Parameters.Any(p => p.ParameterType.Name.StartsWith("ValueTuple`"))).ToList();
        if (methods.Count != 27 || promises.Count != 27 || awaiters.Count != 28)
            throw new InvalidOperationException("TrimUniTaskWhenAll: UniTask is not the version it was written for (" + methods.Count + " WhenAll/WhenAny, " +
                                                promises.Count + " promises, " + awaiters.Count + " tuple GetAwaiters)");
        var gone = new System.Collections.Generic.HashSet<string>(methods.Concat(awaiters).Select(m => m.FullName));
        var goneTypes = new System.Collections.Generic.HashSet<string>();  // full names, taken before the types leave UniTask
        foreach (TypeDefinition promise in promises)
        {
            goneTypes.Add(promise.FullName);
            foreach (TypeDefinition nested in promise.NestedTypes) goneTypes.Add(nested.FullName);
        }
        foreach (MethodDefinition m in methods) task.Methods.Remove(m);
        foreach (TypeDefinition t in promises) task.NestedTypes.Remove(t);
        foreach (MethodDefinition m in awaiters) extensions.Methods.Remove(m);
        // Nothing left in the module may name what went.
        foreach (TypeDefinition type in module.GetTypes())
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Mono.Cecil.Cil.Instruction i in method.Body.Instructions)
                {
                    var member = i.Operand as MemberReference;
                    if (member == null) continue;
                    var declaring = member.DeclaringType != null ? member.DeclaringType.GetElementType() : member as TypeReference;
                    var mref = member as MethodReference;
                    MethodReference element = mref != null ? mref.GetElementMethod() : null;
                    bool named = (element != null && (element.DeclaringType == null || gone.Contains(element.FullName))) ||
                                 (declaring != null && !(declaring is GenericParameter) &&
                                  (goneTypes.Contains(declaring.FullName) || goneTypes.Any(t => t.EndsWith("/" + declaring.FullName))));
                    if (named)
                        throw new InvalidOperationException("TrimUniTaskWhenAll: " + type.FullName + "::" + method.Name + " still names " + member.FullName);
                }
        int count = methods.Count + promises.Count + awaiters.Count;
        Count("UniTask WhenAll/WhenAny over 2-15 tasks and tuple GetAwaiters", count);
        return count;
    }

    // mainmem 2 (RUB_TRIM_JSON, PS Vita default 1): Json.NET's DefaultContractResolver tries ten built-in converters on
    // every type it meets (its static BuiltInConverters), and seven of them are for types the game never saves: XmlNode
    // and XObject (XmlNodeConverter), DataSet, DataTable and SQL Binary (DataSetConverter, DataTableConverter,
    // BinaryConverter), Entity Framework's EntityKeyMember, ExpandoObject and F# unions. Each converter's CanConvert is
    // false for anything else, so for the game's saves (GameData, SettingData, FlagsBundle and the flags' Data: classes,
    // lists, dictionaries, enums and strings) the result is the same without them; but through them the linker keeps
    // much of System.Xml, System.Xml.Linq and System.Data, which IL2CPP converts and the PS Vita loads as code. The array
    // keeps KeyValuePairConverter, BsonObjectIdConverter and RegexConverter, in their order.
    static readonly string[] JsonConvertersGone = {
        "EntityKeyMemberConverter", "ExpandoObjectConverter", "XmlNodeConverter", "BinaryConverter", "DataSetConverter",
        "DataTableConverter", "DiscriminatedUnionConverter",
    };

    static int TrimJsonConverters(ModuleDefinition module)
    {
        TypeDefinition resolver = module.GetType("Newtonsoft.Json.Serialization.DefaultContractResolver");
        if (resolver == null) return 0;
        MethodDefinition cctor = resolver.Methods.Single(m => m.IsConstructor && m.IsStatic);
        var il = cctor.Body.Instructions;
        int store = -1;
        for (int i = 0; i < il.Count; i++)
        {
            var field = il[i].Operand as FieldReference;
            if (il[i].OpCode == Mono.Cecil.Cil.OpCodes.Stsfld && field != null && field.Name == "BuiltInConverters") store = i;
        }
        int array = store;
        while (array > 0 && !(il[array].OpCode == Mono.Cecil.Cil.OpCodes.Newarr && ((TypeReference)il[array].Operand).Name == "JsonConverter")) array--;
        if (store < 0 || array <= 0) throw new InvalidOperationException("TrimJsonConverters: no BuiltInConverters array in DefaultContractResolver..cctor");
        // newarr, then per element: dup, ldc.i4 index, newobj Converter::.ctor(), stelem.ref
        var kept = new System.Collections.Generic.List<MethodReference>();
        int removed = 0;
        for (int i = array + 1; i < store; i += 4)
        {
            var ctor = il[i + 2].Operand as MethodReference;
            if (il[i].OpCode != Mono.Cecil.Cil.OpCodes.Dup || il[i + 2].OpCode != Mono.Cecil.Cil.OpCodes.Newobj || ctor == null ||
                il[i + 3].OpCode != Mono.Cecil.Cil.OpCodes.Stelem_Ref)
                throw new InvalidOperationException("TrimJsonConverters: BuiltInConverters is not built as expected at " + il[i]);
            if (JsonConvertersGone.Contains(ctor.DeclaringType.Name)) removed++;
            else kept.Add(ctor);
        }
        if (removed != JsonConvertersGone.Length || kept.Count != 3)
            throw new InvalidOperationException("TrimJsonConverters: Json.NET is not the version it was written for (" + removed + " of " + JsonConvertersGone.Length + " removed, " + kept.Count + " kept)");
        Mono.Cecil.Cil.ILProcessor p = cctor.Body.GetILProcessor();
        for (int i = store - 1; i > array; i--) p.Remove(il[i]);
        p.Replace(il[array - 1], p.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4, kept.Count));
        Mono.Cecil.Cil.Instruction at = il[array];
        for (int k = 0; k < kept.Count; k++)
        {
            Mono.Cecil.Cil.Instruction[] group = {
                p.Create(Mono.Cecil.Cil.OpCodes.Dup), p.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4, k),
                p.Create(Mono.Cecil.Cil.OpCodes.Newobj, kept[k]), p.Create(Mono.Cecil.Cil.OpCodes.Stelem_Ref),
            };
            foreach (Mono.Cecil.Cil.Instruction x in group)
            {
                p.InsertAfter(at, x);
                at = x;
            }
        }
        // The assembly's own linker descriptor (the embedded Newtonsoft.Json.xml of jilleJr's Json.NET for Unity) keeps
        // every Newtonsoft.Json.Converters.*Converter whole; it names the others one by one instead.
        var descriptor = module.Resources.OfType<EmbeddedResource>().SingleOrDefault(r => r.Name == "Newtonsoft.Json.xml");
        const string wildcard = "<type fullname=\"Newtonsoft.Json.Converters.*Converter\" preserve=\"all\" />";
        string xml = descriptor == null ? null : new System.IO.StreamReader(descriptor.GetResourceStream()).ReadToEnd();
        if (xml == null || !xml.Contains(wildcard))
            throw new InvalidOperationException("TrimJsonConverters: Newtonsoft.Json.xml has no converter wildcard");
        string named = string.Join("\n\t\t", module.Types
            .Where(t => t.Namespace == "Newtonsoft.Json.Converters" && t.Name.EndsWith("Converter") && !JsonConvertersGone.Contains(t.Name))
            .Select(t => "<type fullname=\"" + t.FullName + "\" preserve=\"all\" />").ToArray());
        var trimmed = new EmbeddedResource(descriptor.Name, descriptor.Attributes, System.Text.Encoding.UTF8.GetBytes(xml.Replace(wildcard, named)));
        module.Resources[module.Resources.IndexOf(descriptor)] = trimmed;
        Count("Newtonsoft.Json BuiltInConverters without " + string.Join(", ", JsonConvertersGone), removed);
        return removed;
    }
}
