using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The PS Vita's controls (input agent; compat/Input.cs, RubCompat.Pad). Part of the assembly rewriter; see
// DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // InControl takes the PS Vita's pad for an unknown controller: its only PS Vita profile is PlayStation Mobile's, for
    // platform names its Windows build never reports, and in unknown mode the game reads the D-pad and the triggers from
    // axes, where the Vita has buttons. Instead, on the PS Vita InControl gets one native device of its own (a new type,
    // InControl.RubVitaInputDevice, "PlayStation Vita", style PlayStationVita): InputManager.SetupInternal's
    // AddDeviceManager<UnityInputDeviceManager>() becomes RubVitaInputDevice.Setup(), which attaches it when
    // RubCompat.Pad.NativeDevice() and adds Unity's device manager as before otherwise. No joystick polling then (no
    // GetJoystickNames each second, no empty slots); each frame the device reads its 14 buttons by KeyCode and the two
    // sticks' 4 axes (RubCompat.Pad.LeftStick/RightStick). PlayerActions, bindings, rebinding and ActiveDevice are
    // InControl's own.
    // Unity's PS Vita buttons (measured on Vita3K, -rub-input-log): Cross 0, Circle 1, Square 2, Triangle 3, L 4, R 5,
    // Select 6, Start 7, D-pad up 8, right 9, down 10, left 11. The Vita has no triggers and the game's gamepad layout
    // has aiming on RT and critical strike on LT (its bumpers only page menus), so L and R are both the bumpers and the
    // triggers. The handles are names the game's prompts know (ControlIconSetting.GetDataForJoystickController; "Cross"
    // etc. are PlayStation icons whatever the style, "L1"/"R1" too; Select's is "Share", the nearest icon it has).
    static readonly object[][] VitaButtons =
    {
        new object[] { "Action1", "Cross", 0 },
        new object[] { "Action2", "Circle", 1 },
        new object[] { "Action3", "Square", 2 },
        new object[] { "Action4", "Triangle", 3 },
        new object[] { "LeftBumper", "Left Bumper", 4 },
        new object[] { "LeftTrigger", "L1", 4 },
        new object[] { "RightBumper", "Right Bumper", 5 },
        new object[] { "RightTrigger", "R1", 5 },
        new object[] { "Select", "Share", 6 },
        new object[] { "Start", "Start", 7 },
        new object[] { "DPadUp", "DPad Up", 8 },
        new object[] { "DPadRight", "DPad Right", 9 },
        new object[] { "DPadDown", "DPad Down", 10 },
        new object[] { "DPadLeft", "DPad Left", 11 },
    };

    static readonly string[][] VitaSticks =
    {
        new[] { "LeftStickLeft", "Left Stick Left" }, new[] { "LeftStickRight", "Left Stick Right" },
        new[] { "LeftStickUp", "Left Stick Up" }, new[] { "LeftStickDown", "Left Stick Down" },
        new[] { "RightStickLeft", "Right Stick Left" }, new[] { "RightStickRight", "Right Stick Right" },
        new[] { "RightStickUp", "Right Stick Up" }, new[] { "RightStickDown", "Right Stick Down" },
    };

    static int VitaPadDevice(ModuleDefinition module)
    {
        TypeDefinition manager = module.GetType("InControl.InputManager");
        if (manager == null) return 0;
        Count("type InControl.InputManager", 1);
        TypeDefinition device = module.GetType("InControl.InputDevice");
        TypeDefinition controlType = module.GetType("InControl.InputControlType");
        TypeDefinition styleType = module.GetType("InControl.InputDeviceStyle");
        TypeDefinition classType = module.GetType("InControl.InputDeviceClass");
        Func<TypeDefinition, string, int> value = (enumType, field) => Convert.ToInt32(enumType.Fields.Single(f => f.Name == field).Constant);
        Func<string, Func<MethodDefinition, bool>, MethodReference> member = (name, match) =>
            module.ImportReference(device.Methods.Single(m => m.Name == name && match(m)));

        MethodDefinition setup = manager.Methods.Single(m => m.Name == "SetupInternal");
        Instruction[] unityManager = setup.Body.Instructions.Where(i =>
        {
            var generic = i.Operand as GenericInstanceMethod;
            return i.OpCode == OpCodes.Call && generic != null && generic.Name == "AddDeviceManager" &&
                   generic.GenericArguments.Single().FullName == "InControl.UnityInputDeviceManager";
        }).ToArray();
        if (unityManager.Length != 1)
            throw new Exception("InputManager.SetupInternal: expected one AddDeviceManager<UnityInputDeviceManager>(), found " + unityManager.Length);
        var original = (MethodReference)unityManager[0].Operand;
        if (original.ReturnType.FullName != "System.Void") throw new Exception("AddDeviceManager<T> no longer returns void");

        var type = new TypeDefinition("InControl", "RubVitaInputDevice",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit | TypeAttributes.Class, device);
        module.Types.Add(type);

        // .ctor: base("PlayStation Vita"), the style and class, and the controls with their handles and dead zones.
        var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName |
            MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        type.Methods.Add(ctor);
        ILProcessor il = ctor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "PlayStation Vita");
        il.Emit(OpCodes.Call, member(".ctor", m => m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, value(styleType, "PlayStationVita"));
        il.Emit(OpCodes.Call, member("set_DeviceStyle", m => true));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, value(classType, "Controller"));
        il.Emit(OpCodes.Call, member("set_DeviceClass", m => true));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "RubCompat native PS Vita pad");
        il.Emit(OpCodes.Call, member("set_Meta", m => true));
        MethodReference addControl = member("AddControl", m => m.Parameters.Count == 2);
        MethodReference addAnalog = member("AddControl", m => m.Parameters.Count == 4);
        foreach (object[] button in VitaButtons)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, value(controlType, (string)button[0]));
            il.Emit(OpCodes.Ldstr, (string)button[1]);
            il.Emit(OpCodes.Call, addControl);
            il.Emit(OpCodes.Pop);
        }
        foreach (string[] stick in VitaSticks)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, value(controlType, stick[0]));
            il.Emit(OpCodes.Ldstr, stick[1]);
            il.Emit(OpCodes.Ldc_R4, 0.2f);  // InputDeviceProfile's default LowerDeadZone and UpperDeadZone
            il.Emit(OpCodes.Ldc_R4, 0.9f);
            il.Emit(OpCodes.Call, addAnalog);
            il.Emit(OpCodes.Pop);
        }
        il.Emit(OpCodes.Ret);

        // Update(updateTick, deltaTime), an override of InputDevice.Update: the first time, RequestActivation() (so the
        // pad is InputManager.ActiveDevice before its first press: the game's prompts read its name); then the buttons
        // (UpdateWithState(target, Input.GetKey(JoystickButton0 + n), ...)) and the sticks.
        MethodDefinition baseUpdate = device.Methods.Single(m => m.Name == "Update" && m.IsVirtual && m.Parameters.Count == 2);
        var update = new MethodDefinition("Update", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        foreach (ParameterDefinition p in baseUpdate.Parameters)
            update.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, module.ImportReference(p.ParameterType)));
        type.Methods.Add(update);
        il = update.Body.GetILProcessor();
        Instruction buttons = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, member("get_LastInputTick", m => true));
        il.Emit(OpCodes.Brtrue, buttons);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, member("RequestActivation", m => true));
        il.Append(buttons);
        MethodReference updateWithState = member("UpdateWithState", m => m.Parameters.Count == 4);
        MethodReference getKey = InputGetKeyCode(module);
        const int joystickButton0 = 330;  // UnityEngine.KeyCode.JoystickButton0: any joystick's (the Vita has one)
        foreach (object[] button in VitaButtons)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, value(controlType, (string)button[0]));
            il.Emit(OpCodes.Ldc_I4, joystickButton0 + (int)button[2]);
            il.Emit(OpCodes.Call, getKey);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, updateWithState);
        }
        foreach (string side in new[] { "Left", "Right" })
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, CompatMethod(module, "Pad", side + "Stick"));
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, member("Update" + side + "StickWithValue", m => true));
        }
        il.Emit(OpCodes.Ret);

        // static Setup(): on the PS Vita, AttachDevice(new RubVitaInputDevice()); else AddDeviceManager<UnityInputDeviceManager>().
        var attach = new MethodDefinition("Setup", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        type.Methods.Add(attach);
        il = attach.Body.GetILProcessor();
        Instruction unity = il.Create(OpCodes.Call, original);
        il.Emit(OpCodes.Call, CompatMethod(module, "Pad", "NativeDevice"));
        il.Emit(OpCodes.Brfalse, unity);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Call, manager.Methods.Single(m => m.Name == "AttachDevice"));
        il.Emit(OpCodes.Ret);
        il.Append(unity);
        il.Emit(OpCodes.Ret);
        unityManager[0].Operand = attach;
        return 3 + KeepEarlyActionSets(setup);
    }

    // InputManager.SetupInternal (InControlManager.OnEnable) starts with playerActionSets.Clear(), which drops the action
    // sets made before it: the game's (ApplicationCore.Awake -> Setup -> new Joystick/Keyboard/UnknownController) when
    // ApplicationCore wakes first. The game orders InControlManager at -100 and ApplicationCore at 0, but the port's
    // build has no script execution orders (2026-11-21), and then no PlayerAction ever updated: neither pad nor keys.
    // The Clear goes (all platforms): a set attaches once (AttachPlayerActionSet checks), and ResetInternal still clears.
    static int KeepEarlyActionSets(MethodDefinition setup)
    {
        Instruction[] clears = setup.Body.Instructions.Where(i =>
            i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == "playerActionSets" &&
            i.Next != null && CalledName(i.Next) == "Clear").ToArray();
        if (clears.Length != 1) throw new Exception("InputManager.SetupInternal: expected one playerActionSets.Clear(), found " + clears.Length);
        foreach (Instruction i in new[] { clears[0], clears[0].Next })
        {
            i.OpCode = OpCodes.Nop;
            i.Operand = null;
        }
        return 1;
    }

    // UnityEngine.Input.GetKey(KeyCode) as the module references it, else a new reference made from Input's.
    static MethodReference InputGetKeyCode(ModuleDefinition module)
    {
        MethodReference found = module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(m =>
            m.DeclaringType.FullName == "UnityEngine.Input" && m.Name == "GetKey" && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.FullName == "UnityEngine.KeyCode");
        if (found != null) return found;
        MethodReference any = module.GetMemberReferences().OfType<MethodReference>().First(m => m.DeclaringType.FullName == "UnityEngine.Input");
        TypeReference keyCode = module.GetTypeReferences().Single(t => t.FullName == "UnityEngine.KeyCode");
        var made = new MethodReference("GetKey", module.TypeSystem.Boolean, any.DeclaringType);
        made.Parameters.Add(new ParameterDefinition(keyCode));
        return made;
    }

    // ApplicationCore.HandleCheckControl takes the keyboard and mouse controls whenever a key in its list is held or
    // Input.mousePosition moved since the last frame; on the PS Vita the front touch screen moves the mouse, so a touch
    // (and on Vita3K the start, before any) put the game in keyboard mode, which ignores the pad. On the PS Vita
    // (RubCompat.Pad.NoKeyboard) CheckAnyKeyBoardOrMouseInput and CheckMouseMove return false at once, and the first
    // CheckAnyJoystickInput() of HandleCheckControl counts as pad input (RubCompat.Pad.JoystickInput), so the game starts
    // with its gamepad controls and prompts. Touches still reach the UI as clicks (MyStandaloneInputModule).
    static int NoKeyboardMode(ModuleDefinition module)
    {
        TypeDefinition core = GameType(module, "ApplicationCore");
        if (core == null) return 0;
        int count = 0;
        foreach (string name in new[] { "CheckAnyKeyBoardOrMouseInput", "CheckMouseMove" })
        {
            MethodDefinition method = core.Methods.Single(m => m.Name == name && !m.HasParameters);
            if (method.ReturnType.FullName != "System.Boolean") throw new Exception("ApplicationCore." + name + " no longer returns bool");
            Instruction first = method.Body.Instructions[0];
            Prepend(method, Instruction.Create(OpCodes.Call, CompatMethod(module, "Pad", "NoKeyboard")),
                    Instruction.Create(OpCodes.Brfalse, first), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Ret));
            count++;
        }
        MethodDefinition check = core.Methods.Single(m => m.Name == "HandleCheckControl");
        Instruction[] joystick = check.Body.Instructions.Where(i => Calls(i, "ApplicationCore", "CheckAnyJoystickInput")).ToArray();
        if (joystick.Length != 1) throw new Exception("ApplicationCore.HandleCheckControl: expected one CheckAnyJoystickInput(), found " + joystick.Length);
        check.Body.GetILProcessor().InsertAfter(joystick[0], Instruction.Create(OpCodes.Call, CompatMethod(module, "Pad", "JoystickInput")));
        return count + 1;
    }
}
