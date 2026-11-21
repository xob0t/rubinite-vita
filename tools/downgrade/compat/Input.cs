using System;
using System.Reflection;
using UnityEngine;

// The PS Vita's controls as the game sees them (input agent; rewriter/Input.cs). On the PS Vita:
// - InControl gets one native device, InControl.RubVitaInputDevice ("PlayStation Vita", style PlayStationVita; the
//   rewriter makes it), instead of Unity's joystick manager, which took the pad for an unknown controller: the game
//   then uses its Joystick controller with PlayStation prompts. The device reads its buttons by KeyCode and its sticks
//   here (LeftStick, RightStick);
// - the game never switches to its keyboard and mouse controls (ApplicationCore.CheckAnyKeyBoardOrMouseInput and
//   CheckMouseMove are false: the front touch screen moves Unity's mouse), and starts with the pad's.
// Flag -rub-pad native|game (PS Vita default native; game: Unity's joystick manager and the game's own control
// switching, as before). RUB_PAD line at start. -rub-input-log (Diag) also logs the axes and the mouse here (RUB_INPUT).
// Part of RubCompat; see Compat2018.cs. The class is Pad, not Input: inside namespace RubCompat a class named Input would
// hide UnityEngine.Input from the other modules.
namespace RubCompat
{
    public static class Pad
    {
        static bool installed, native, started;

        static bool Native
        {
            get
            {
                if (!installed)
                {
                    installed = true;
                    // rubinite-autoplay: with -rub-autoplay the native device on every player (the bot presses it)
                    native = (RubFlags.Vita || Autoplay.Requested) && RubFlags.Value(ProbeFiles.Args, "-rub-pad", "native", "native") == "native";
                    if (Autoplay.Requested && !RubFlags.Vita) Debug.Log("RUB_PAD " + (native ? "native" : "game") + " (-rub-autoplay)");
                    if (RubFlags.Vita)
                        Debug.Log("RUB_PAD " + (native ? "native (RubVitaInputDevice, no keyboard/mouse mode)" : "game (Unity joysticks, keyboard mode on mouse moves)"));
                    // -rub-autosim2d: a test stand-in until the project's Physics2DSettings has m_AutoSimulation 1 (input 07:58).
                    if (RubFlags.Has(ProbeFiles.Args, "-rub-autosim2d"))
                    {
                        Physics2D.autoSimulation = true;
                        Debug.Log("RUB_PAD Physics2D.autoSimulation on (-rub-autosim2d)");
                    }
                }
                return native;
            }
        }

        // InputManager.SetupInternal (RubVitaInputDevice.Setup): true = attach the native device, no Unity joystick manager.
        public static bool NativeDevice()
        {
            return Native;
        }

        // Unity's PS Vita sticks: axes 0 and 1 (left), 3 and 4 (right), down positive (InControl's PlayStation Mobile
        // profile's layout; checked with -rub-input-log). InControl wants up positive.
        static readonly string[] axisNames = { "joystick 1 analog 0", "joystick 1 analog 1", "joystick 1 analog 3", "joystick 1 analog 4" };

        public static Vector2 LeftStick()
        {
            return new Vector2(UnityEngine.Input.GetAxisRaw(axisNames[0]), -UnityEngine.Input.GetAxisRaw(axisNames[1]));
        }

        public static Vector2 RightStick()
        {
            return new Vector2(UnityEngine.Input.GetAxisRaw(axisNames[2]), -UnityEngine.Input.GetAxisRaw(axisNames[3]));
        }

        // At the start of ApplicationCore.CheckAnyKeyBoardOrMouseInput and CheckMouseMove: true = return false at once.
        public static bool NoKeyboard()
        {
            return Native;
        }

        // After ApplicationCore.HandleCheckControl's CheckAnyJoystickInput(): with the native pad the first check
        // (ApplicationCore.Setup's) counts as pad input, so the game starts with the pad's controls and prompts.
        public static bool JoystickInput(bool pressed)
        {
            if (pressed || started || !Native) return pressed;
            started = true;
            return true;
        }

        // -rub-input-log, each frame from Diag.LogInput: joystick 1's first 8 axes when one crosses a quarter step, and
        // the mouse position when it changes (the first 40 changes, then every 100th).
        static readonly float[] axes = new float[8];
        static readonly string[] logNames = new string[8];
        static Vector3 mouse = new Vector3(float.NaN, 0f, 0f);
        static int mouseChanges;

        internal static void LogAxes()
        {
            for (int i = 0; i < axes.Length; i++)
            {
                if (logNames[i] == null) logNames[i] = "joystick 1 analog " + i;
                float value;
                try { value = UnityEngine.Input.GetAxisRaw(logNames[i]); }
                catch (ArgumentException) { continue; }
                float step = Mathf.Round(value * 4f) / 4f;
                if (step != axes[i])
                {
                    axes[i] = step;
                    Debug.Log("RUB_INPUT axis " + i + " " + value.ToString("0.00"));
                }
            }
            Vector3 position = UnityEngine.Input.mousePosition;
            if (position != mouse)
            {
                mouseChanges++;
                if (mouseChanges <= 40 || mouseChanges % 100 == 0)
                    Debug.Log("RUB_INPUT mouse " + position.x.ToString("0.0") + "," + position.y.ToString("0.0") + " frame " + Time.frameCount +
                              " touches " + UnityEngine.Input.touchCount + " changes " + mouseChanges);
                mouse = position;
            }
            bool pressed = false;
            for (int i = 0; i < 12; i++) pressed |= UnityEngine.Input.GetKeyDown((KeyCode)((int)KeyCode.JoystickButton0 + i));
            bool stick = Mathf.Abs(axes[0]) + Mathf.Abs(axes[1]) > 0f;
            if (afterPress > 0f && Time.unscaledTime >= afterPress)
            {
                afterPress = 0f;
                LogState("after");
            }
            if (pressed) afterPress = Time.unscaledTime + 0.3f;
            if (pressed || Time.unscaledTime >= nextState || (stick && Time.unscaledTime >= nextStick))
            {
                nextState = Time.unscaledTime + 5f;
                nextStick = Time.unscaledTime + 0.5f;
                LogState(pressed ? "press" : stick ? "stick" : "tick");
            }
        }

        // RUB_INPUT state (with -rub-input-log, every 5 s and at each pad press): InControl's active device and devices,
        // the game's controller type and its menu selection, read by reflection (RubCompat doesn't reference them).
        static float nextState, nextStick, afterPress;
        static Type inputManager, applicationCore, menuCore;

        static object Get(Type type, object target, string name)
        {
            if (type == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null) return property.GetValue(target, null);
            FieldInfo field = type.GetField(name, flags);
            return field != null ? field.GetValue(target) : "?" + name;
        }

        static object Get(object target, string name)
        {
            return target == null ? null : Get(target.GetType(), target, name);
        }

        static void LogState(string why)
        {
            try
            {
                if (inputManager == null)
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        inputManager = inputManager ?? assembly.GetType("InControl.InputManager", false);
                        applicationCore = applicationCore ?? assembly.GetType("ApplicationCore", false);
                        menuCore = menuCore ?? assembly.GetType("MenuCore", false);
                    }
                object device = Get(inputManager, null, "ActiveDevice");
                object devices = Get(inputManager, null, "Devices");
                UnityEngine.Object core = applicationCore == null ? null : UnityEngine.Object.FindObjectOfType(applicationCore);
                object controller = Get(core, "controller");
                object ui = Get(controller, "controlActions_InUI");
                object menu = Get(menuCore, null, "Instance");
                object selectable = Get(menu, "currentSelectable");
                Debug.Log("RUB_INPUT state " + why + " frame " + Time.frameCount + ": activeDevice=" + Get(device, "Name") + " lastInputTick=" +
                          Get(device, "LastInputTick") + " devices=" + Get(devices, "Count") + " tick=" + Get(inputManager, null, "CurrentTick") +
                          " controllerType=" + Get(core, "controllerType") + " controller=" + (controller == null ? "null" : controller.GetType().Name) +
                          " enterPressed=" + Get(Get(ui, "Enter"), "IsPressed") + " selectDown=" + Get(Get(ui, "SelectDown"), "IsPressed") +
                          " menu=" + Get(menu, "currentMenu") + " selectable=" + selectable + " selectControl=" + Get(menu, "enableSelectControl") +
                          " crossFade=" + Get(menu, "isInCrossFade") + " cross=" + Get(Get(device, "Action1"), "IsPressed") +
                          " dpadDown=" + Get(Get(device, "DPadDown"), "IsPressed") + PlayerState(core, controller));
            }
            catch (Exception e)
            {
                Debug.Log("RUB_INPUT state failed: " + e.GetType().Name + " " + e.Message);
            }
        }

        // The level's switches that gate the player's actions (LevelManager enable* GameObjects, active or not).
        static string LevelEnables(object play)
        {
            object level = Get(play, "levelManager");
            if (level == null) return "none";
            string text = "";
            foreach (string name in new[] { "enableControlMove", "enableDash", "enableAttack", "enableAiming", "enableShoot", "enableSpecialAttack" })
            {
                var go = Get(level, name) as GameObject;
                text += go == null ? "" : name.Substring(6, 2) + (go.activeSelf ? "1" : "0");
            }
            return text;
        }

        // In play: the player's position, state, control flags and velocities, the controller's MoveLength(), and time.
        static Type gamePlayCore;

        static string PlayerState(object core, object controller)
        {
            if (gamePlayCore == null)
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    gamePlayCore = gamePlayCore ?? assembly.GetType("GamePlayCore", false);
            object play = Get(gamePlayCore, null, "Instance");
            var player = Get(play, "player") as Component;
            if (player == null) return " player=none timeScale=" + Time.timeScale + " fixedDt=" + Time.fixedDeltaTime;
            object body = Get(player, "rigidbody");
            object moveLength = null;
            MethodInfo length = controller == null ? null : controller.GetType().GetMethod("MoveLength", Type.EmptyTypes);
            if (length != null) moveLength = length.Invoke(controller, null);
            object game = Get(controller, "controlActions_InGame");
            string held = "";
            foreach (string name in new[] { "Attack", "Shoot", "Dash", "FocusAiming", "CriticalStrike", "UseHPBottle", "Interact" })
                if (Equals(Get(Get(game, name), "IsPressed"), true)) held += name + ",";
            return " held=[" + held + "] player=" + player.transform.position.ToString("F2") + " state=" + Get(player, "state") + " controlMove=" + Get(player, "enableControlMove") +
                   " moveLength=" + moveLength + " moveVel=" + Get(body, "MoveVelocity") + " vel=" + Get(body, "velocity") +
                   " enableVel=" + Get(body, "enableVelocity") + " playerMovement=" + Get(play, "enablePlayerMovement") +
                   " hp=" + Get(player, "HP") + " bottles=" + Get(player, "HPBottleCount") + "/" + Get(player, "enableUseHPBottle") + " enables=" + LevelEnables(play) +
                   " timeScale=" + Time.timeScale + " fixedDt=" + Time.fixedDeltaTime + " autoSim2D=" + Physics2D.autoSimulation;
        }
    }
}
