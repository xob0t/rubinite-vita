using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Locks and other per-frame calls the PS Vita can't afford (cpu agent; compat/Locks.cs, docs/performance.md "Locks and
// GetComponent"): the singletons' locks, InControl's nameless joysticks and buttons read by name.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // The singletons' lock statements whose bodies only call Unity (main thread only): their
    // "Monitor.Enter(obj, ref lockTaken)" becomes "RubCompat.Locks.Enter(obj, ref lockTaken)", which on the main thread
    // doesn't take the lock and leaves lockTaken false (so the finally doesn't Exit). Checked per method: each listed
    // method must have exactly the lock statements given, in the C# 4+ form, or the pass stops.
    //   PugTool's SingletonPrefab<T>/Singleton<T>.Instance: lock { if (_instance == null) find/instantiate; return _instance; }
    //   PugTool's and InControl's SingletonMonoBehavior<T>: Instance (FindObjectsOfType), IsTheSingleton/IsNotTheSingleton
    //     (GetInstanceID against an int), OnDestroy (a Unity message);
    //   PugTool's SingletonResource<T>/SingletonBehaviour<T>.Instance: only on the first access (Resources.Load,
    //     FindObjectOfType), elided for the same reason.
    static readonly string[][] MainThreadLocks =
    {
        new[] { "PugTool.Unity.Singleton.SingletonPrefab`1", "get_Instance" },
        new[] { "PugTool.Unity.Singleton.Singleton`1", "get_Instance" },
        new[] { "PugTool.Unity.Singleton.SingletonMonoBehavior`1", "get_Instance" },
        new[] { "PugTool.Unity.Singleton.SingletonMonoBehavior`1", "get_IsTheSingleton" },
        new[] { "PugTool.Unity.Singleton.SingletonMonoBehavior`1", "get_IsNotTheSingleton" },
        new[] { "PugTool.Unity.Singleton.SingletonMonoBehavior`1", "OnDestroy" },
        new[] { "PugTool.Unity.Singleton.SingletonResource`1", "get_Instance" },
        new[] { "PugTool.Unity.Singleton.SingletonBehaviour`1", "get_Instance" },
        new[] { "InControl.SingletonMonoBehavior`1", "get_Instance" },
        new[] { "InControl.SingletonMonoBehavior`1", "get_IsTheSingleton" },
        new[] { "InControl.SingletonMonoBehavior`1", "get_IsNotTheSingleton" },
        new[] { "InControl.SingletonMonoBehavior`1", "OnDestroy" },
    };

    static int ElideMainThreadLocks(ModuleDefinition module)
    {
        int count = 0;
        foreach (string[] entry in MainThreadLocks)
        {
            TypeDefinition type = module.GetType(entry[0]);
            if (type == null) continue;
            MethodDefinition method = type.Methods.SingleOrDefault(m => m.Name == entry[1] && !m.HasParameters && m.HasBody);
            if (method == null) continue;  // InControl's OnDestroy has no lock in some versions: nothing to do
            int enters = 0;
            foreach (Instruction ins in method.Body.Instructions)
            {
                var callee = ins.Operand as MethodReference;
                if (ins.OpCode.Code != Code.Call || callee == null || callee.DeclaringType.FullName != "System.Threading.Monitor") continue;
                if (callee.Name == "Enter" && callee.Parameters.Count == 2)
                {
                    ins.Operand = CompatMethod(module, "Locks", "Enter");
                    enters++;
                }
                else if (callee.Name == "Enter" || callee.Name == "TryEnter")
                    throw new InvalidOperationException("ElideMainThreadLocks: " + entry[0] + "::" + entry[1] + " has a lock of another form (" + callee + ")");
            }
            if (enters != 1 && !(entry[1] == "OnDestroy" && enters == 0))
                throw new InvalidOperationException("ElideMainThreadLocks: " + entry[0] + "::" + entry[1] + " has " + enters + " lock statements, expected 1");
            Count("type " + entry[0], 1);
            count += enters;
        }
        return count;
    }

    // InControl: UnityInputDeviceManager.DetectJoystickDevice(id, name) starts with
    // "if (RubCompat.InputCosts.SkipJoystick(name)) return;" (no device for the PS Vita's nameless joystick slots), and
    // UnityInputDevice.ReadRawButtonState(index) with
    // "int k = RubCompat.InputCosts.JoystickButtonKey(JoystickId, index); if (k >= 0) return Input.GetKey((KeyCode)k);".
    static int CheaperJoysticks(ModuleDefinition module)
    {
        TypeDefinition manager = module.GetType("InControl.UnityInputDeviceManager");
        TypeDefinition device = module.GetType("InControl.UnityInputDevice");
        if (manager == null || device == null) return 0;
        Count("type InControl.UnityInputDeviceManager", 1);
        MethodDefinition detect = manager.Methods.Single(m => m.Name == "DetectJoystickDevice" && m.Parameters.Count == 2 &&
            m.Parameters[1].ParameterType.FullName == "System.String");
        Instruction first = detect.Body.Instructions[0];
        Prepend(detect,
            Instruction.Create(OpCodes.Ldarg_2),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "InputCosts", "SkipJoystick")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));

        MethodDefinition read = device.Methods.Single(m => m.Name == "ReadRawButtonState" && m.Parameters.Count == 1);
        MethodDefinition joystickId = device.Methods.Single(m => m.Name == "get_JoystickId" && !m.HasParameters);
        MethodReference getKey = read.Body.Instructions.Select(i => i.Operand as MethodReference)
            .Single(m => m != null && m.DeclaringType.FullName == "UnityEngine.Input" && m.Name == "GetKey");
        // Input.GetKey(KeyCode) as InControl's own code references it (UnityKeyCodeSource), else made from its KeyCode
        MethodReference getKeyCode = module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(m =>
            m.DeclaringType.FullName == "UnityEngine.Input" && m.Name == "GetKey" && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.FullName == "UnityEngine.KeyCode");
        if (getKeyCode == null)
        {
            TypeReference keyCode = module.GetTypeReferences().Single(t => t.FullName == "UnityEngine.KeyCode");
            getKeyCode = new MethodReference("GetKey", module.TypeSystem.Boolean, getKey.DeclaringType);
            getKeyCode.Parameters.Add(new ParameterDefinition(keyCode));
        }
        var key = new VariableDefinition(module.TypeSystem.Int32);
        read.Body.Variables.Add(key);
        read.Body.InitLocals = true;
        first = read.Body.Instructions[0];
        Prepend(read,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, joystickId),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "InputCosts", "JoystickButtonKey")),
            Instruction.Create(OpCodes.Stloc, key),
            Instruction.Create(OpCodes.Ldloc, key),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Blt, first),
            Instruction.Create(OpCodes.Ldloc, key),
            Instruction.Create(OpCodes.Call, getKeyCode),
            Instruction.Create(OpCodes.Ret));
        return 2;
    }
}
