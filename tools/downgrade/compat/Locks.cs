using System;
using System.Threading;
using UnityEngine;

// Locks and other per-frame calls the PS Vita can't afford (cpu agent; docs/performance.md, "Locks and GetComponent").
//
// An uncontended C# lock costs about 50 us on the console (RUB_BENCH; Windows 30 ns): IL2CPP 2018.2's Monitor reads the
// thread id through the PS Vita's pthread_self, two kernel calls, on Enter and on Exit, and resets an event (a pthread
// mutex) on every Exit. The game's singletons take one on every access: PugTool's SingletonPrefab<T>.Instance is
// called about 150 times a frame in GhostLevel (SortOrderSetter, ApplicationCore's users...), 7.5 ms of the console's
// 12.8 ms Update. Their critical sections only call Unity (FindObjectOfType, Instantiate, GetInstanceID), which works
// on the main thread alone, so on the main thread the lock guards nothing. The rewriter (rewriter/Locks.cs,
// ElideMainThreadLocks) has those methods call Locks.Enter instead of Monitor.Enter(object, ref bool): on the main
// thread it returns without taking the lock and leaves lockTaken false, so the lock statement's finally doesn't call
// Monitor.Exit either; on any other thread it takes the lock as before.
//   -rub-locks elide|game          elide: the listed locks skipped on the main thread (PS Vita default); game: taken
// The main thread is the one Diag.Install runs on (Install below); until then every lock is taken.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Locks
    {
        [ThreadStatic] static bool onMain;
        static bool elide;
        static bool installed;

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            elide = RubFlags.Value(args, "-rub-locks", "elide", "game") == "elide";
            onMain = true;
            InputCosts.Install(args);
            Debug.Log("RUB_LOCKS main-thread singleton locks " + (elide ? "elided" : "taken") + "; empty joystick slots " +
                      (InputCosts.skipEmpty ? "skipped" : "polled") + ", joystick buttons by " + (InputCosts.keyCodes ? "KeyCode" : "name"));
        }

        // Monitor.Enter(obj, ref lockTaken) of a lock statement whose body only calls Unity.
        public static void Enter(object obj, ref bool lockTaken)
        {
            if (elide && onMain) return;
            Monitor.Enter(obj, ref lockTaken);
        }
    }

    // InControl on the PS Vita (cpu agent): Unity lists 4 joysticks there, "PS Vita" and three with no name, and InControl
    // (which skips nameless ones only on Windows) makes each an unknown-controller UnityInputDevice that reads 20
    // buttons with Input.GetKey("joystick N button M") and 20 axes with Input.GetAxisRaw("joystick N analog M") every
    // frame: 160 calls by name, 2.6 ms of the console's 2.9 ms InControlManager.Update (RUB_PROF 06:06). The rewriter
    // (rewriter/Locks.cs) has UnityInputDeviceManager.DetectJoystickDevice ask SkipJoystick first (nameless slots
    // attach no device), and UnityInputDevice.ReadRawButtonState read the button by its KeyCode (JoystickNButtonM, joysticks
    // 1-8) instead of its name.
    //   -rub-empty-pads skip|poll      skip: no device for a nameless joystick slot (PS Vita default)
    //   -rub-pad-keycodes on|off       on: buttons by KeyCode (PS Vita default)
    public static class InputCosts
    {
        internal static bool skipEmpty, keyCodes, installed;

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            skipEmpty = RubFlags.Value(args, "-rub-empty-pads", "skip", "poll") == "skip";
            keyCodes = RubFlags.Value(args, "-rub-pad-keycodes", "on", "off") == "on";
        }

        // UnityInputDeviceManager.DetectJoystickDevice(id, name): true = attach nothing for it.
        public static bool SkipJoystick(string name)
        {
            if (!installed) Install(ProbeFiles.Args);
            return skipEmpty && string.IsNullOrEmpty(name);
        }

        // UnityInputDevice.ReadRawButtonState: the KeyCode of "joystick id button index", or -1 (read it by name).
        public static int JoystickButtonKey(int joystickId, int index)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!keyCodes || joystickId < 1 || joystickId > 8 || index < 0 || index >= 20) return -1;
            return (int)KeyCode.Joystick1Button0 + (joystickId - 1) * 20 + index;
        }
    }
}
