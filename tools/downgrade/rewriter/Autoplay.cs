using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// rubinite-autoplay (compat/Autoplay.cs): the scripted player presses the native PS Vita pad. Part of the assembly
// rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // InControl.RubVitaInputDevice.Update (made by VitaPadDevice, rewriter/Input.cs, which runs before this) reads its
    // 14 buttons with UnityEngine.Input.GetKey(KeyCode) and its sticks with RubCompat.Pad.LeftStick/RightStick; those
    // calls go to RubCompat.Autoplay.Key/LeftStick/RightStick (same signatures), which return the real pad's state
    // unless -rub-autoplay is given, and the bot's added to it when it is.
    static int AutoplayPad(ModuleDefinition module)
    {
        TypeDefinition device = module.GetType("InControl.RubVitaInputDevice");
        if (device == null) return 0;
        MethodDefinition update = device.Methods.Single(m => m.Name == "Update" && m.Parameters.Count == 2);
        int keys = 0, sticks = 0;
        foreach (Instruction i in update.Body.Instructions)
        {
            if (i.OpCode != OpCodes.Call) continue;
            if (Calls(i, "UnityEngine.Input", "GetKey"))
            {
                i.Operand = CompatMethod(module, "Autoplay", "Key");
                keys++;
            }
            else if (Calls(i, "RubCompat.Pad", "LeftStick") || Calls(i, "RubCompat.Pad", "RightStick"))
            {
                i.Operand = CompatMethod(module, "Autoplay", CalledName(i));
                sticks++;
            }
        }
        if (keys != 14 || sticks != 2)
            throw new Exception("RubVitaInputDevice.Update: expected 14 Input.GetKey and 2 Pad stick calls, found " + keys + " and " + sticks);
        return keys + sticks;
    }
}
