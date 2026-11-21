using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

// FMOD Studio's native API (fmodstudio) for FMOD for Unity 2.03's managed wrapper, on FmodRuntime.cs. The wrapper
// (FMODUnity.dll: FMOD.Studio.System, EventDescription, EventInstance, Bus, VCA, Bank, and RuntimeManager,
// StudioEventEmitter and the rest above them) stays as it is; StubAssembly --redirect replaces the body of each of
// its P/Invokes that has a method here of the same name with a call to it, and the others with "return OK" after
// logging the call once (RUB_FMOD unsupported). The game's code and assets, the emitters and the Timeline tracks
// then run as on the PC.
//
// The signatures are the P/Invokes' with FMOD's own types taken out (StubAssembly converts at the call):
//   - an enum is its underlying int or uint, RESULT returned as int;
//   - a ref or out int, uint, float, bool or IntPtr stays one; any other ref or out (GUID, ATTRIBUTES_3D,
//     PARAMETER_DESCRIPTION, PLAYBACK_STATE, LOADING_STATE) is the address of the caller's variable, an IntPtr;
//   - a struct passed by value (PARAMETER_ID) is the address of a copy, an IntPtr;
//   - byte[] (FMOD's UTF-8 strings, zero-terminated in a reused buffer) and IntPtr[] stay.
// The structs below mirror FMOD's layouts for those addresses (sequential, natural alignment).
//
// Handles are ids, never pointers: the kind in the top bits, an index, and for instances a generation, so a
// released instance's handle stops being valid as FMOD's does.

// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    [StructLayout(LayoutKind.Sequential)] struct FmodGuidData { public int Data1, Data2, Data3, Data4; }

    [StructLayout(LayoutKind.Sequential)] struct FmodVector { public float x, y, z; }

    [StructLayout(LayoutKind.Sequential)] struct FmodAttributes { public FmodVector position, velocity, forward, up; }

    [StructLayout(LayoutKind.Sequential)] struct FmodParameterId { public uint data1, data2; }

    [StructLayout(LayoutKind.Sequential)] struct FmodParameterDescription
    {
        public IntPtr name;
        public FmodParameterId id;
        public float minimum, maximum, defaultvalue;
        public int type;
        public uint flags;
        public FmodGuidData guid;
    }

    public static unsafe class FmodNative
    {
        const int OK = 0, ERR_INVALID_HANDLE = 30, ERR_INVALID_PARAM = 31, ERR_TRUNCATED = 65, ERR_EVENT_ALREADY_LOADED = 70,
            ERR_EVENT_NOTFOUND = 74;
        const int KindSystem = 1, KindDescription = 2, KindInstance = 3, KindBus = 4, KindVca = 5, KindBank = 6, KindCore = 7;
        const uint ParameterTag = 0x52554249;  // 'RUBI': PARAMETER_ID.data2; data1 is the parameter's index + 1
        static readonly IntPtr SystemHandle = Handle(KindSystem, 0, 1), CoreHandle = Handle(KindCore, 0, 1);

        static bool initialized;
        static readonly Dictionary<string, int> eventByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> busByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> vcaByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> parameterByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<GuidKey, IntPtr> byGuid = new Dictionary<GuidKey, IntPtr>();
        static readonly Dictionary<string, GuidKey> guidByPath = new Dictionary<string, GuidKey>(StringComparer.OrdinalIgnoreCase);
        static bool[] bankLoaded = new bool[0];
        static IntPtr[] parameterNames = new IntPtr[0];
        static readonly List<FmodInstance> slots = new List<FmodInstance>();
        static readonly List<int> generations = new List<int>();
        static readonly Stack<int> freeSlots = new Stack<int>();
        static readonly Stack<FmodInstance> spare = new Stack<FmodInstance>();
        static readonly HashSet<string> reported = new HashSet<string>();
        static readonly List<FmodInstance> liveList = new List<FmodInstance>();

        struct GuidKey : IEquatable<GuidKey>
        {
            public int A, B, C, D;
            public bool Equals(GuidKey o) { return A == o.A && B == o.B && C == o.C && D == o.D; }
            public override bool Equals(object o) { return o is GuidKey && Equals((GuidKey)o); }
            public override int GetHashCode() { return A ^ (B * 31) ^ (C * 131) ^ (D * 1031); }
            public static GuidKey Of(int[] g) { return g != null && g.Length == 4 ? new GuidKey { A = g[0], B = g[1], C = g[2], D = g[3] } : new GuidKey(); }
        }

        // ------------------------------------------------------------ handles

        static IntPtr Handle(int kind, int generation, int index)
        {
            return new IntPtr((kind << 28) | ((generation & 0xFFF) << 16) | (index & 0xFFFF));
        }

        static int KindOf(IntPtr handle) { return (int)((handle.ToInt64() >> 28) & 0xF); }

        static int IndexOf(IntPtr handle) { return (int)(handle.ToInt64() & 0xFFFF); }

        static FmodEvent EventOf(IntPtr handle)
        {
            if (!initialized || KindOf(handle) != KindDescription) return null;
            int index = IndexOf(handle);
            return index < FmodRuntime.Events.Length ? FmodRuntime.Events[index] : null;
        }

        static FmodInstance InstanceOf(IntPtr handle)
        {
            if (!initialized || KindOf(handle) != KindInstance) return null;
            int index = IndexOf(handle);
            if (index >= slots.Count || slots[index] == null) return null;
            return ((generations[index] & 0xFFF) == (int)((handle.ToInt64() >> 16) & 0xFFF)) ? slots[index] : null;
        }

        static FmodBus BusOf(IntPtr handle)
        {
            if (!initialized || KindOf(handle) != KindBus) return null;
            int index = IndexOf(handle);
            return index < FmodRuntime.Buses.Length ? FmodRuntime.Buses[index] : null;
        }

        static int VcaOf(IntPtr handle)
        {
            if (!initialized || KindOf(handle) != KindVca) return -1;
            int index = IndexOf(handle);
            return index < FmodRuntime.VcaVolumes.Length ? index : -1;
        }

        static int BankOf(IntPtr handle)
        {
            if (!initialized || KindOf(handle) != KindBank) return -1;
            int index = IndexOf(handle);
            return index < bankLoaded.Length && bankLoaded[index] ? index : -1;
        }

        static IntPtr DescriptionHandle(FmodEvent ev) { return Handle(KindDescription, 0, ev.Index); }

        static IntPtr InstanceHandle(FmodInstance instance) { return Handle(KindInstance, generations[instance.Slot], instance.Slot); }

        static FmodInstance Allocate(FmodEvent ev)
        {
            FmodInstance instance = spare.Count > 0 ? spare.Pop() : new FmodInstance();
            int slot;
            if (freeSlots.Count > 0) slot = freeSlots.Pop();
            else
            {
                slot = slots.Count;
                slots.Add(null);
                generations.Add(1);
            }
            if (slot > 0xFFFF)
            {
                Report("more than 65535 event instances alive");
                return null;
            }
            slots[slot] = instance;
            instance.Slot = slot;
            instance.Generation = generations[slot];
            instance.Reset(ev);
            return instance;
        }

        internal static FmodInstance CreateChild(FmodEvent ev, FmodInstance parent)
        {
            FmodInstance child = Allocate(ev);
            if (child == null) return null;
            child.Parent = parent;
            child.MarkInternal();
            return child;
        }

        internal static void Recycle(FmodInstance instance)
        {
            if (instance.Slot < 0 || instance.Slot >= slots.Count || slots[instance.Slot] != instance) return;
            FmodRuntime.Untrack(instance);
            if (instance.Event != null) instance.Event.Playing.Remove(instance);
            generations[instance.Slot]++;
            slots[instance.Slot] = null;
            freeSlots.Push(instance.Slot);
            instance.Slot = -1;
            instance.Generation++;
            instance.Parent = null;
            spare.Push(instance);
        }

        internal static List<FmodInstance> LiveInstances()
        {
            liveList.Clear();
            for (int i = 0; i < slots.Count; i++)
                if (slots[i] != null) liveList.Add(slots[i]);
            return liveList;
        }

        // ------------------------------------------------------------ strings and structs

        static readonly Dictionary<int, KeyValuePair<byte[], string>> textCache = new Dictionary<int, KeyValuePair<byte[], string>>();

        // FMOD's zero-terminated UTF-8, read without allocating when the same string came before.
        static string Text(byte[] bytes)
        {
            if (bytes == null) return "";
            int length = 0, hash = 17;
            while (length < bytes.Length && bytes[length] != 0)
            {
                hash = hash * 31 + bytes[length];
                length++;
            }
            hash ^= length;
            KeyValuePair<byte[], string> cached;
            if (textCache.TryGetValue(hash, out cached) && cached.Key.Length == length)
            {
                bool same = true;
                for (int i = 0; i < length && same; i++) same = cached.Key[i] == bytes[i];
                if (same) return cached.Value;
            }
            string text = Encoding.UTF8.GetString(bytes, 0, length);
            var copy = new byte[length];
            Array.Copy(bytes, copy, length);
            if (textCache.Count > 4096) textCache.Clear();
            textCache[hash] = new KeyValuePair<byte[], string>(copy, text);
            return text;
        }

        static int WriteText(string text, IntPtr buffer, int size, out int retrieved)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            retrieved = bytes.Length + 1;
            if (buffer == IntPtr.Zero || size <= 0) return OK;
            int count = Math.Min(bytes.Length, size - 1);
            Marshal.Copy(bytes, 0, buffer, count);
            Marshal.WriteByte(buffer, count, 0);
            return count < bytes.Length ? ERR_TRUNCATED : OK;
        }

        static void WriteGuid(IntPtr address, int[] guid)
        {
            if (address == IntPtr.Zero) return;
            var g = new FmodGuidData();
            if (guid != null && guid.Length == 4)
            {
                g.Data1 = guid[0];
                g.Data2 = guid[1];
                g.Data3 = guid[2];
                g.Data4 = guid[3];
            }
            *(FmodGuidData*)address = g;
        }

        static GuidKey ReadGuid(IntPtr address)
        {
            if (address == IntPtr.Zero) return new GuidKey();
            FmodGuidData g = *(FmodGuidData*)address;
            return new GuidKey { A = g.Data1, B = g.Data2, C = g.Data3, D = g.Data4 };
        }

        static void WriteInt(IntPtr address, int value)
        {
            if (address != IntPtr.Zero) *(int*)address = value;
        }

        static int ParameterIndex(IntPtr idAddress)
        {
            if (idAddress == IntPtr.Zero || FmodRuntime.Data == null) return -1;
            FmodParameterId id = *(FmodParameterId*)idAddress;
            int index = (int)id.data1 - 1;
            return id.data2 == ParameterTag && index >= 0 && index < FmodRuntime.Data.parameters.Length ? index : -1;
        }

        static int WriteParameter(int index, IntPtr address)
        {
            if (address == IntPtr.Zero) return ERR_INVALID_PARAM;
            if (index < 0) return ERR_EVENT_NOTFOUND;
            FmodParameterData data = FmodRuntime.Data.parameters[index];
            if (parameterNames[index] == IntPtr.Zero)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(data.name + "\0");
                parameterNames[index] = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, parameterNames[index], bytes.Length);
            }
            var description = new FmodParameterDescription
            {
                name = parameterNames[index],
                id = new FmodParameterId { data1 = (uint)(index + 1), data2 = ParameterTag },
                minimum = data.minimum, maximum = data.maximum, defaultvalue = data.defaultValue,
                type = data.distance ? 1 : 0,
                flags = (data.global ? 4u : 0u) | (data.discrete ? 8u : 0u) | (data.labeled ? 0x10u : 0u) | (data.distance ? 3u : 0u),
            };
            int[] g = data.guid;
            if (g != null && g.Length == 4) description.guid = new FmodGuidData { Data1 = g[0], Data2 = g[1], Data3 = g[2], Data4 = g[3] };
            *(FmodParameterDescription*)address = description;
            return OK;
        }

        static void Report(string what)
        {
            if (reported.Add(what)) Debug.Log("RUB_FMOD " + what);
        }

        // StubAssembly --redirect calls this from the P/Invokes it has no method for (they return OK).
        public static void Unsupported(string entryPoint)
        {
            if (reported.Add(entryPoint)) Debug.Log("RUB_FMOD unsupported " + entryPoint + ": returns OK and does nothing");
        }

        static void Initialize()
        {
            if (initialized) return;
            initialized = true;
            FmodRuntime.Initialize();
            FmodData data = FmodRuntime.Data;
            for (int i = 0; i < data.events.Length; i++)
            {
                FmodEventData ev = data.events[i];
                byGuid[GuidKey.Of(ev.guid)] = Handle(KindDescription, 0, i);
                if (ev.path.Length == 0) continue;
                eventByPath[ev.path] = i;
                guidByPath[ev.path] = GuidKey.Of(ev.guid);
            }
            for (int i = 0; i < data.buses.Length; i++)
            {
                byGuid[GuidKey.Of(data.buses[i].guid)] = Handle(KindBus, 0, i);
                if (data.buses[i].path.Length == 0) continue;
                busByPath[data.buses[i].path] = i;
                guidByPath[data.buses[i].path] = GuidKey.Of(data.buses[i].guid);
            }
            for (int i = 0; i < data.vcas.Length; i++)
            {
                byGuid[GuidKey.Of(data.vcas[i].guid)] = Handle(KindVca, 0, i);
                vcaByPath[data.vcas[i].path] = i;
                guidByPath[data.vcas[i].path] = GuidKey.Of(data.vcas[i].guid);
            }
            for (int i = 0; i < data.parameters.Length; i++)
            {
                string name = data.parameters[i].name;
                int known;
                // The global parameter wins a name two parameters share (the game sets globals by name).
                if (!parameterByName.TryGetValue(name, out known) || (!data.parameters[known].global && data.parameters[i].global))
                    parameterByName[name] = i;
                guidByPath["parameter:/" + name] = GuidKey.Of(data.parameters[i].guid);
            }
            parameterNames = new IntPtr[data.parameters.Length];
            bankLoaded = new bool[data.banks.Length + 1];  // the last: the strings bank
        }

        static int BankIndex(string file)
        {
            string name = file.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);
            if (name.EndsWith(".bank", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 5);
            if (name.StartsWith("bank:/", StringComparison.OrdinalIgnoreCase)) name = name.Substring(6);
            if (name.EndsWith(".strings", StringComparison.OrdinalIgnoreCase)) return FmodRuntime.Data.banks.Length;
            for (int i = 0; i < FmodRuntime.Data.banks.Length; i++)
                if (string.Equals(FmodRuntime.Data.banks[i], name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        static string BankName(int index)
        {
            return index < FmodRuntime.Data.banks.Length ? FmodRuntime.Data.banks[index] : "Master.strings";
        }

        // ------------------------------------------------------------ Studio::System

        // FMOD.Studio.Util.parseID: "{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}" to FMOD.GUID (System.Guid's bytes).
        public static int FMOD_Studio_ParseID(byte[] idstring, IntPtr id)
        {
            Guid guid;
            try { guid = new Guid(Text(idstring)); }
            catch (FormatException) { return ERR_INVALID_PARAM; }
            byte[] b = guid.ToByteArray();
            WriteGuid(id, new[] { BitConverter.ToInt32(b, 0), BitConverter.ToInt32(b, 4), BitConverter.ToInt32(b, 8), BitConverter.ToInt32(b, 12) });
            return OK;
        }

        public static int FMOD_Studio_System_Create(out IntPtr system, uint headerversion)
        {
            system = SystemHandle;
            return OK;
        }

        public static bool FMOD_Studio_System_IsValid(IntPtr system) { return system == SystemHandle; }

        public static int FMOD_Studio_System_Initialize(IntPtr system, int maxchannels, uint studioflags, uint flags, IntPtr extradriverdata)
        {
            Initialize();
            return OK;
        }

        public static int FMOD_Studio_System_Release(IntPtr system) { return OK; }

        public static int FMOD_Studio_System_Update(IntPtr system)
        {
            if (initialized) FmodRuntime.Update();
            return OK;
        }

        public static int FMOD_Studio_System_FlushCommands(IntPtr system) { return OK; }

        public static int FMOD_Studio_System_FlushSampleLoading(IntPtr system) { return OK; }

        public static int FMOD_Studio_System_GetCoreSystem(IntPtr system, out IntPtr coresystem)
        {
            coresystem = CoreHandle;
            return OK;
        }

        public static int FMOD_Studio_System_GetEvent(IntPtr system, byte[] path, out IntPtr _event)
        {
            Initialize();
            int index;
            _event = eventByPath.TryGetValue(Text(path), out index) ? Handle(KindDescription, 0, index) : IntPtr.Zero;
            return _event != IntPtr.Zero ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetBus(IntPtr system, byte[] path, out IntPtr bus)
        {
            Initialize();
            int index;
            string text = Text(path);
            bus = busByPath.TryGetValue(text, out index) ? Handle(KindBus, 0, index) : IntPtr.Zero;
            if (bus == IntPtr.Zero) Report("no bus " + text);
            return bus != IntPtr.Zero ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetVCA(IntPtr system, byte[] path, out IntPtr vca)
        {
            Initialize();
            int index;
            string text = Text(path);
            vca = vcaByPath.TryGetValue(text, out index) ? Handle(KindVca, 0, index) : IntPtr.Zero;
            if (vca == IntPtr.Zero) Report("no VCA " + text);
            return vca != IntPtr.Zero ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetBank(IntPtr system, byte[] path, out IntPtr bank)
        {
            Initialize();
            int index = BankIndex(Text(path));
            bank = index >= 0 && bankLoaded[index] ? Handle(KindBank, 0, index) : IntPtr.Zero;
            return bank != IntPtr.Zero ? OK : ERR_EVENT_NOTFOUND;
        }

        static int ById(IntPtr id, int kind, out IntPtr handle)
        {
            Initialize();
            IntPtr found;
            handle = byGuid.TryGetValue(ReadGuid(id), out found) && KindOf(found) == kind ? found : IntPtr.Zero;
            return handle != IntPtr.Zero ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetEventByID(IntPtr system, IntPtr id, out IntPtr _event) { return ById(id, KindDescription, out _event); }

        public static int FMOD_Studio_System_GetBusByID(IntPtr system, IntPtr id, out IntPtr bus) { return ById(id, KindBus, out bus); }

        public static int FMOD_Studio_System_GetVCAByID(IntPtr system, IntPtr id, out IntPtr vca) { return ById(id, KindVca, out vca); }

        public static int FMOD_Studio_System_LookupID(IntPtr system, byte[] path, IntPtr id)
        {
            Initialize();
            GuidKey key;
            if (!guidByPath.TryGetValue(Text(path), out key))
            {
                Report("no path " + Text(path));
                return ERR_EVENT_NOTFOUND;
            }
            WriteGuid(id, new[] { key.A, key.B, key.C, key.D });
            return OK;
        }

        public static int FMOD_Studio_System_LookupPath(IntPtr system, IntPtr id, IntPtr path, int size, out int retrieved)
        {
            Initialize();
            GuidKey key = ReadGuid(id);
            foreach (KeyValuePair<string, GuidKey> entry in guidByPath)
                if (entry.Value.Equals(key)) return WriteText(entry.Key, path, size, out retrieved);
            retrieved = 0;
            return ERR_EVENT_NOTFOUND;
        }

        static int GlobalByName(byte[] name)
        {
            int index;
            return parameterByName.TryGetValue(Text(name), out index) ? index : -1;
        }

        public static int FMOD_Studio_System_GetParameterDescriptionByName(IntPtr system, byte[] name, IntPtr parameter)
        {
            Initialize();
            int index = GlobalByName(name);
            return WriteParameter(index >= 0 && FmodRuntime.Data.parameters[index].global ? index : -1, parameter);
        }

        public static int FMOD_Studio_System_GetParameterDescriptionByID(IntPtr system, IntPtr id, IntPtr parameter)
        {
            Initialize();
            return WriteParameter(ParameterIndex(id), parameter);
        }

        public static int FMOD_Studio_System_GetParameterDescriptionCount(IntPtr system, out int count)
        {
            Initialize();
            count = 0;
            foreach (FmodParameterData p in FmodRuntime.Data.parameters) if (p.global) count++;
            return OK;
        }

        static int SetGlobal(int index, float value)
        {
            if (index < 0) return ERR_EVENT_NOTFOUND;
            FmodParameterData data = FmodRuntime.Data.parameters[index];
            FmodRuntime.Globals[index] = Mathf.Clamp(value, data.minimum, data.maximum);
            return OK;
        }

        public static int FMOD_Studio_System_SetParameterByName(IntPtr system, byte[] name, float value, bool ignoreseekspeed)
        {
            Initialize();
            int index = GlobalByName(name);
            if (index < 0) Report("no global parameter " + Text(name));
            return SetGlobal(index, value);
        }

        public static int FMOD_Studio_System_SetParameterByID(IntPtr system, IntPtr id, float value, bool ignoreseekspeed)
        {
            Initialize();
            return SetGlobal(ParameterIndex(id), value);
        }

        public static int FMOD_Studio_System_SetParameterByNameWithLabel(IntPtr system, byte[] name, byte[] label, bool ignoreseekspeed)
        {
            Initialize();
            int index = GlobalByName(name);
            return SetGlobal(index, LabelValue(index, Text(label)));
        }

        public static int FMOD_Studio_System_SetParameterByIDWithLabel(IntPtr system, IntPtr id, byte[] label, bool ignoreseekspeed)
        {
            Initialize();
            int index = ParameterIndex(id);
            return SetGlobal(index, LabelValue(index, Text(label)));
        }

        static float LabelValue(int index, string label)
        {
            if (index < 0) return 0f;
            FmodParameterData data = FmodRuntime.Data.parameters[index];
            if (data.labels != null)
                for (int i = 0; i < data.labels.Length; i++)
                    if (string.Equals(data.labels[i], label, StringComparison.OrdinalIgnoreCase)) return data.minimum + i;
            return data.defaultValue;
        }

        public static int FMOD_Studio_System_GetParameterByName(IntPtr system, byte[] name, out float value, out float finalvalue)
        {
            Initialize();
            int index = GlobalByName(name);
            value = finalvalue = index >= 0 ? FmodRuntime.Globals[index] : 0f;
            return index >= 0 ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetParameterByID(IntPtr system, IntPtr id, out float value, out float finalvalue)
        {
            Initialize();
            int index = ParameterIndex(id);
            value = finalvalue = index >= 0 ? FmodRuntime.Globals[index] : 0f;
            return index >= 0 ? OK : ERR_EVENT_NOTFOUND;
        }

        public static int FMOD_Studio_System_GetNumListeners(IntPtr system, out int numlisteners)
        {
            numlisteners = 1;
            return OK;
        }

        public static int FMOD_Studio_System_SetNumListeners(IntPtr system, int numlisteners) { return OK; }

        // Both overloads (the attenuation position as IntPtr.Zero or by ref): only listener 0's position counts.
        public static int FMOD_Studio_System_SetListenerAttributes(IntPtr system, int listener, IntPtr attributes, IntPtr attenuation)
        {
            if (listener != 0 || attributes == IntPtr.Zero) return OK;
            FmodVector p = attenuation != IntPtr.Zero ? *(FmodVector*)attenuation : ((FmodAttributes*)attributes)->position;
            FmodRuntime.ListenerPosition = new Vector3(p.x, p.y, p.z);
            FmodRuntime.ListenerSet = true;
            return OK;
        }

        public static int FMOD_Studio_System_GetListenerAttributes(IntPtr system, int listener, IntPtr attributes, IntPtr attenuation)
        {
            if (attributes == IntPtr.Zero) return ERR_INVALID_PARAM;
            Vector3 v = FmodRuntime.ListenerPosition;
            var a = new FmodAttributes();
            a.position = new FmodVector { x = v.x, y = v.y, z = v.z };
            a.forward = new FmodVector { z = 1f };
            a.up = new FmodVector { y = 1f };
            *(FmodAttributes*)attributes = a;
            if (attenuation != IntPtr.Zero) *(FmodVector*)attenuation = a.position;
            return OK;
        }

        public static int FMOD_Studio_System_LoadBankFile(IntPtr system, byte[] filename, uint flags, out IntPtr bank)
        {
            Initialize();
            string file = Text(filename);
            int index = BankIndex(file);
            bank = IntPtr.Zero;
            if (index < 0)
            {
                Report("no bank " + file);
                return 18;  // ERR_FILE_NOTFOUND
            }
            bank = Handle(KindBank, 0, index);
            if (bankLoaded[index]) return ERR_EVENT_ALREADY_LOADED;
            bankLoaded[index] = true;
            return OK;
        }

        public static int FMOD_Studio_System_LoadBankMemory(IntPtr system, IntPtr buffer, int length, int mode, uint flags, out IntPtr bank)
        {
            bank = IntPtr.Zero;
            Report("loadBankMemory: the banks load by name only");
            return 18;
        }

        public static int FMOD_Studio_System_UnloadAll(IntPtr system)
        {
            for (int i = 0; i < bankLoaded.Length; i++) bankLoaded[i] = false;
            return OK;
        }

        public static int FMOD_Studio_System_GetBankCount(IntPtr system, out int count)
        {
            count = 0;
            for (int i = 0; i < bankLoaded.Length; i++) if (bankLoaded[i]) count++;
            return OK;
        }

        public static int FMOD_Studio_System_GetBankList(IntPtr system, IntPtr[] array, int capacity, out int count)
        {
            count = 0;
            for (int i = 0; i < bankLoaded.Length && array != null && count < capacity && count < array.Length; i++)
                if (bankLoaded[i]) array[count++] = Handle(KindBank, 0, i);
            return OK;
        }

        // ------------------------------------------------------------ Studio::EventDescription

        public static bool FMOD_Studio_EventDescription_IsValid(IntPtr eventdescription) { return EventOf(eventdescription) != null; }

        public static int FMOD_Studio_EventDescription_GetID(IntPtr eventdescription, IntPtr id)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            WriteGuid(id, ev.Data.guid);
            return OK;
        }

        public static int FMOD_Studio_EventDescription_GetPath(IntPtr eventdescription, IntPtr path, int size, out int retrieved)
        {
            FmodEvent ev = EventOf(eventdescription);
            retrieved = 0;
            return ev == null ? ERR_INVALID_HANDLE : WriteText(ev.Data.path, path, size, out retrieved);
        }

        public static int FMOD_Studio_EventDescription_GetParameterDescriptionCount(IntPtr eventdescription, out int count)
        {
            FmodEvent ev = EventOf(eventdescription);
            count = ev != null ? ev.Data.parameters.Length : 0;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(IntPtr eventdescription, int index, IntPtr parameter)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            if (index < 0 || index >= ev.Data.parameters.Length) return ERR_INVALID_PARAM;
            return WriteParameter(ev.Data.parameters[index], parameter);
        }

        static int EventParameter(FmodEvent ev, string name)
        {
            int[] slots = ev.Data.parameters;
            for (int i = 0; i < slots.Length; i++)
                if (string.Equals(FmodRuntime.Data.parameters[slots[i]].name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public static int FMOD_Studio_EventDescription_GetParameterDescriptionByName(IntPtr eventdescription, byte[] name, IntPtr parameter)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            int slot = EventParameter(ev, Text(name));
            return WriteParameter(slot >= 0 ? ev.Data.parameters[slot] : -1, parameter);
        }

        public static int FMOD_Studio_EventDescription_GetParameterDescriptionByID(IntPtr eventdescription, IntPtr id, IntPtr parameter)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            int index = ParameterIndex(id);
            return WriteParameter(index >= 0 && Array.IndexOf(ev.Data.parameters, index) >= 0 ? index : -1, parameter);
        }

        static int Label(int index, int labelindex, IntPtr label, int size, out int retrieved)
        {
            retrieved = 0;
            if (index < 0) return ERR_EVENT_NOTFOUND;
            string[] labels = FmodRuntime.Data.parameters[index].labels;
            if (labels == null || labelindex < 0 || labelindex >= labels.Length) return ERR_INVALID_PARAM;
            return WriteText(labels[labelindex], label, size, out retrieved);
        }

        public static int FMOD_Studio_EventDescription_GetParameterLabelByIndex(IntPtr eventdescription, int index, int labelindex, IntPtr label, int size, out int retrieved)
        {
            FmodEvent ev = EventOf(eventdescription);
            retrieved = 0;
            if (ev == null) return ERR_INVALID_HANDLE;
            return Label(index >= 0 && index < ev.Data.parameters.Length ? ev.Data.parameters[index] : -1, labelindex, label, size, out retrieved);
        }

        public static int FMOD_Studio_EventDescription_GetParameterLabelByName(IntPtr eventdescription, byte[] name, int labelindex, IntPtr label, int size, out int retrieved)
        {
            FmodEvent ev = EventOf(eventdescription);
            retrieved = 0;
            if (ev == null) return ERR_INVALID_HANDLE;
            int slot = EventParameter(ev, Text(name));
            return Label(slot >= 0 ? ev.Data.parameters[slot] : -1, labelindex, label, size, out retrieved);
        }

        public static int FMOD_Studio_EventDescription_GetParameterLabelByID(IntPtr eventdescription, IntPtr id, int labelindex, IntPtr label, int size, out int retrieved)
        {
            return Label(ParameterIndex(id), labelindex, label, size, out retrieved);
        }

        public static int FMOD_Studio_EventDescription_GetLength(IntPtr eventdescription, out int length)
        {
            FmodEvent ev = EventOf(eventdescription);
            length = ev != null ? ev.Data.length / 48 : 0;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_GetMinMaxDistance(IntPtr eventdescription, out float min, out float max)
        {
            FmodEvent ev = EventOf(eventdescription);
            min = ev != null ? ev.Data.minDistance : 0f;
            max = ev != null ? ev.Data.maxDistance : 0f;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_GetSoundSize(IntPtr eventdescription, out float size)
        {
            size = 0f;
            return EventOf(eventdescription) != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_IsSnapshot(IntPtr eventdescription, out bool snapshot)
        {
            FmodEvent ev = EventOf(eventdescription);
            snapshot = ev != null && ev.Data.snapshot >= 0;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_IsOneshot(IntPtr eventdescription, out bool oneshot)
        {
            FmodEvent ev = EventOf(eventdescription);
            oneshot = ev != null && ev.Data.oneshot && ev.Data.snapshot < 0;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_IsStream(IntPtr eventdescription, out bool isStream)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev != null) FmodRuntime.EventClips(ev);
            isStream = ev != null && ev.Streams;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_Is3D(IntPtr eventdescription, out bool is3D)
        {
            FmodEvent ev = EventOf(eventdescription);
            is3D = ev != null && ev.Data.is3D;
            return ev != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_IsDopplerEnabled(IntPtr eventdescription, out bool doppler)
        {
            doppler = false;
            return EventOf(eventdescription) != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_HasSustainPoint(IntPtr eventdescription, out bool sustainPoint)
        {
            sustainPoint = false;
            return EventOf(eventdescription) != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_CreateInstance(IntPtr eventdescription, out IntPtr instance)
        {
            FmodEvent ev = EventOf(eventdescription);
            instance = IntPtr.Zero;
            if (ev == null) return ERR_INVALID_HANDLE;
            FmodInstance created = Allocate(ev);
            if (created == null) return 38;  // ERR_MEMORY
            // FMOD loads an event's samples when the first instance is created.
            if (ev.Data.snapshot < 0) FmodRuntime.LoadClips(ev);
            instance = InstanceHandle(created);
            return OK;
        }

        public static int FMOD_Studio_EventDescription_GetInstanceCount(IntPtr eventdescription, out int count)
        {
            FmodEvent ev = EventOf(eventdescription);
            count = 0;
            if (ev == null) return ERR_INVALID_HANDLE;
            for (int i = 0; i < slots.Count; i++)
                if (slots[i] != null && slots[i].Event == ev && slots[i].Parent == null && !slots[i].Released) count++;
            return OK;
        }

        public static int FMOD_Studio_EventDescription_GetInstanceList(IntPtr eventdescription, IntPtr[] array, int capacity, out int count)
        {
            FmodEvent ev = EventOf(eventdescription);
            count = 0;
            if (ev == null) return ERR_INVALID_HANDLE;
            for (int i = 0; i < slots.Count && array != null && count < capacity && count < array.Length; i++)
                if (slots[i] != null && slots[i].Event == ev && slots[i].Parent == null && !slots[i].Released) array[count++] = InstanceHandle(slots[i]);
            return OK;
        }

        public static int FMOD_Studio_EventDescription_LoadSampleData(IntPtr eventdescription)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            ev.SampleRefs++;
            FmodRuntime.LoadClips(ev);
            return OK;
        }

        public static int FMOD_Studio_EventDescription_UnloadSampleData(IntPtr eventdescription)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            if (ev.SampleRefs > 0) ev.SampleRefs--;
            return OK;
        }

        public static int FMOD_Studio_EventDescription_GetSampleLoadingState(IntPtr eventdescription, IntPtr state)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            WriteInt(state, FmodRuntime.ClipsLoaded(ev) ? 3 : (ev.SampleRefs > 0 || ev.Playing.Count > 0 ? 2 : 1));
            return OK;
        }

        public static int FMOD_Studio_EventDescription_ReleaseAllInstances(IntPtr eventdescription)
        {
            FmodEvent ev = EventOf(eventdescription);
            if (ev == null) return ERR_INVALID_HANDLE;
            for (int i = 0; i < slots.Count; i++)
            {
                FmodInstance instance = slots[i];
                if (instance == null || instance.Event != ev || instance.Parent != null) continue;
                instance.Stop(true);
                instance.Release();
            }
            return OK;
        }

        public static int FMOD_Studio_EventDescription_GetUserData(IntPtr eventdescription, out IntPtr userdata)
        {
            userdata = IntPtr.Zero;
            return EventOf(eventdescription) != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventDescription_SetUserData(IntPtr eventdescription, IntPtr userdata)
        {
            return EventOf(eventdescription) != null ? OK : ERR_INVALID_HANDLE;
        }

        // ------------------------------------------------------------ Studio::EventInstance

        public static bool FMOD_Studio_EventInstance_IsValid(IntPtr _event) { return InstanceOf(_event) != null; }

        public static int FMOD_Studio_EventInstance_GetDescription(IntPtr _event, out IntPtr description)
        {
            FmodInstance instance = InstanceOf(_event);
            description = instance != null ? DescriptionHandle(instance.Event) : IntPtr.Zero;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_GetSystem(IntPtr _event, out IntPtr system)
        {
            system = SystemHandle;
            return InstanceOf(_event) != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_GetVolume(IntPtr _event, out float volume, IntPtr zero)
        {
            float final;
            return FMOD_Studio_EventInstance_GetVolume(_event, out volume, out final);
        }

        public static int FMOD_Studio_EventInstance_GetVolume(IntPtr _event, out float volume, out float finalvolume)
        {
            FmodInstance instance = InstanceOf(_event);
            volume = instance != null ? instance.Volume : 0f;
            finalvolume = instance != null ? instance.FinalVolume : 0f;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_SetVolume(IntPtr _event, float volume)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Volume = Mathf.Max(0f, volume);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetPitch(IntPtr _event, out float pitch, IntPtr zero)
        {
            float final;
            return FMOD_Studio_EventInstance_GetPitch(_event, out pitch, out final);
        }

        public static int FMOD_Studio_EventInstance_GetPitch(IntPtr _event, out float pitch, out float finalpitch)
        {
            FmodInstance instance = InstanceOf(_event);
            pitch = finalpitch = instance != null ? instance.Pitch : 1f;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_SetPitch(IntPtr _event, float pitch)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Pitch = Mathf.Clamp(pitch, 0.01f, 8f);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_Get3DAttributes(IntPtr _event, IntPtr attributes)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            if (attributes == IntPtr.Zero) return ERR_INVALID_PARAM;
            var a = new FmodAttributes();
            a.position = new FmodVector { x = instance.Position.x, y = instance.Position.y, z = instance.Position.z };
            a.forward = new FmodVector { z = 1f };
            a.up = new FmodVector { y = 1f };
            *(FmodAttributes*)attributes = a;
            return OK;
        }

        public static int FMOD_Studio_EventInstance_Set3DAttributes(IntPtr _event, IntPtr attributes)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            if (attributes == IntPtr.Zero) return ERR_INVALID_PARAM;
            FmodVector p = ((FmodAttributes*)attributes)->position;
            instance.Position = new Vector3(p.x, p.y, p.z);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetProperty(IntPtr _event, int index, out float value)
        {
            FmodInstance instance = InstanceOf(_event);
            value = -1f;
            if (instance == null) return ERR_INVALID_HANDLE;
            if (index == 3) value = instance.MinDistance >= 0 ? instance.MinDistance : instance.Event.Data.minDistance;
            else if (index == 4) value = instance.MaxDistance >= 0 ? instance.MaxDistance : instance.Event.Data.maxDistance;
            else if (index == 5) value = instance.Event.Data.cooldown;
            return OK;
        }

        public static int FMOD_Studio_EventInstance_SetProperty(IntPtr _event, int index, float value)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            if (index == 3) instance.MinDistance = value;  // EVENT_PROPERTY.MINIMUM_DISTANCE; -1 restores the event's
            else if (index == 4) instance.MaxDistance = value;
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetPaused(IntPtr _event, out bool paused)
        {
            FmodInstance instance = InstanceOf(_event);
            paused = instance != null && instance.Paused;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_SetPaused(IntPtr _event, bool paused)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.SetPaused(paused);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_Start(IntPtr _event)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Start();
            return OK;
        }

        public static int FMOD_Studio_EventInstance_Stop(IntPtr _event, int mode)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Stop(mode == 1);  // STOP_MODE.IMMEDIATE
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetTimelinePosition(IntPtr _event, out int position)
        {
            FmodInstance instance = InstanceOf(_event);
            position = instance != null ? instance.TimelineMilliseconds : 0;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_SetTimelinePosition(IntPtr _event, int position)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Seek(position);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetPlaybackState(IntPtr _event, IntPtr state)
        {
            FmodInstance instance = InstanceOf(_event);
            WriteInt(state, instance != null ? instance.State : FmodInstance.STOPPED);
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_GetMinMaxDistance(IntPtr _event, out float min, out float max)
        {
            FmodInstance instance = InstanceOf(_event);
            min = instance == null ? 0f : instance.MinDistance >= 0 ? instance.MinDistance : instance.Event.Data.minDistance;
            max = instance == null ? 0f : instance.MaxDistance >= 0 ? instance.MaxDistance : instance.Event.Data.maxDistance;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_Release(IntPtr _event)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.Release();
            return OK;
        }

        public static int FMOD_Studio_EventInstance_IsVirtual(IntPtr _event, out bool virtualstate)
        {
            FmodInstance instance = InstanceOf(_event);
            virtualstate = instance != null && instance.FinalVolume <= 0.0005f;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_GetParameterByName(IntPtr _event, byte[] name, out float value, out float finalvalue)
        {
            FmodInstance instance = InstanceOf(_event);
            value = finalvalue = 0f;
            if (instance == null) return ERR_INVALID_HANDLE;
            int slot = EventParameter(instance.Event, Text(name));
            if (slot < 0) return ERR_EVENT_NOTFOUND;
            value = finalvalue = instance.Parameter(slot);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_SetParameterByName(IntPtr _event, byte[] name, float value, bool ignoreseekspeed)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            int slot = EventParameter(instance.Event, Text(name));
            if (slot < 0) return ERR_EVENT_NOTFOUND;
            instance.SetParameter(slot, value);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_SetParameterByNameWithLabel(IntPtr _event, byte[] name, byte[] label, bool ignoreseekspeed)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            int slot = EventParameter(instance.Event, Text(name));
            if (slot < 0) return ERR_EVENT_NOTFOUND;
            instance.SetParameter(slot, LabelValue(instance.Event.Data.parameters[slot], Text(label)));
            return OK;
        }

        public static int FMOD_Studio_EventInstance_GetParameterByID(IntPtr _event, IntPtr id, out float value, out float finalvalue)
        {
            FmodInstance instance = InstanceOf(_event);
            value = finalvalue = 0f;
            if (instance == null) return ERR_INVALID_HANDLE;
            int slot = instance.SlotOf(ParameterIndex(id));
            if (slot < 0) return ERR_EVENT_NOTFOUND;
            value = finalvalue = instance.Parameter(slot);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_SetParameterByID(IntPtr _event, IntPtr id, float value, bool ignoreseekspeed)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            int index = ParameterIndex(id);
            int slot = instance.SlotOf(index);
            if (slot < 0) return index >= 0 && FmodRuntime.Data.parameters[index].global ? SetGlobal(index, value) : ERR_EVENT_NOTFOUND;
            instance.SetParameter(slot, value);
            return OK;
        }

        public static int FMOD_Studio_EventInstance_SetParameterByIDWithLabel(IntPtr _event, IntPtr id, byte[] label, bool ignoreseekspeed)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            int index = ParameterIndex(id);
            int slot = instance.SlotOf(index);
            if (slot < 0) return ERR_EVENT_NOTFOUND;
            instance.SetParameter(slot, LabelValue(index, Text(label)));
            return OK;
        }

        public static int FMOD_Studio_EventInstance_KeyOff(IntPtr _event) { return InstanceOf(_event) != null ? OK : ERR_INVALID_HANDLE; }

        public static int FMOD_Studio_EventInstance_GetUserData(IntPtr _event, out IntPtr userdata)
        {
            FmodInstance instance = InstanceOf(_event);
            userdata = instance != null ? instance.UserData : IntPtr.Zero;
            return instance != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_EventInstance_SetUserData(IntPtr _event, IntPtr userdata)
        {
            FmodInstance instance = InstanceOf(_event);
            if (instance == null) return ERR_INVALID_HANDLE;
            instance.UserData = userdata;
            return OK;
        }

        // ------------------------------------------------------------ Studio::Bus

        public static bool FMOD_Studio_Bus_IsValid(IntPtr bus) { return BusOf(bus) != null; }

        public static int FMOD_Studio_Bus_GetID(IntPtr bus, IntPtr id)
        {
            FmodBus b = BusOf(bus);
            if (b == null) return ERR_INVALID_HANDLE;
            WriteGuid(id, b.Data.guid);
            return OK;
        }

        public static int FMOD_Studio_Bus_GetPath(IntPtr bus, IntPtr path, int size, out int retrieved)
        {
            FmodBus b = BusOf(bus);
            retrieved = 0;
            return b == null ? ERR_INVALID_HANDLE : WriteText(b.Data.path, path, size, out retrieved);
        }

        public static int FMOD_Studio_Bus_GetVolume(IntPtr bus, out float volume, out float finalvolume)
        {
            FmodBus b = BusOf(bus);
            volume = b != null ? b.Fader : 0f;
            finalvolume = b != null ? b.Gain : 0f;
            return b != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_Bus_SetVolume(IntPtr bus, float volume)
        {
            FmodBus b = BusOf(bus);
            if (b == null) return ERR_INVALID_HANDLE;
            b.Fader = Mathf.Max(0f, volume);
            FmodRuntime.UpdateBuses();
            return OK;
        }

        public static int FMOD_Studio_Bus_GetPaused(IntPtr bus, out bool paused)
        {
            FmodBus b = BusOf(bus);
            paused = b != null && b.Paused;
            return b != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_Bus_SetPaused(IntPtr bus, bool paused)
        {
            FmodBus b = BusOf(bus);
            if (b == null) return ERR_INVALID_HANDLE;
            if (b.Paused == paused) return OK;  // memperf: TimeScaleManager unpauses a bus every frame
            b.Paused = paused;
            FmodRuntime.UpdateBuses();
            return OK;
        }

        public static int FMOD_Studio_Bus_GetMute(IntPtr bus, out bool mute)
        {
            FmodBus b = BusOf(bus);
            mute = b != null && b.Muted;
            return b != null ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_Bus_SetMute(IntPtr bus, bool mute)
        {
            FmodBus b = BusOf(bus);
            if (b == null) return ERR_INVALID_HANDLE;
            b.Muted = mute;
            FmodRuntime.UpdateBuses();
            return OK;
        }

        public static int FMOD_Studio_Bus_StopAllEvents(IntPtr bus, int mode)
        {
            FmodBus b = BusOf(bus);
            if (b == null) return ERR_INVALID_HANDLE;
            for (int i = 0; i < slots.Count; i++)
            {
                FmodInstance instance = slots[i];
                if (instance != null && instance.Parent == null && instance.Event.Bus != null && FmodRuntime.BusContains(b, instance.Event.Bus))
                    instance.Stop(mode == 1);
            }
            return OK;
        }

        // ------------------------------------------------------------ Studio::VCA

        public static bool FMOD_Studio_VCA_IsValid(IntPtr vca) { return VcaOf(vca) >= 0; }

        public static int FMOD_Studio_VCA_GetID(IntPtr vca, IntPtr id)
        {
            int v = VcaOf(vca);
            if (v < 0) return ERR_INVALID_HANDLE;
            WriteGuid(id, FmodRuntime.Data.vcas[v].guid);
            return OK;
        }

        public static int FMOD_Studio_VCA_GetPath(IntPtr vca, IntPtr path, int size, out int retrieved)
        {
            int v = VcaOf(vca);
            retrieved = 0;
            return v < 0 ? ERR_INVALID_HANDLE : WriteText(FmodRuntime.Data.vcas[v].path, path, size, out retrieved);
        }

        public static int FMOD_Studio_VCA_GetVolume(IntPtr vca, out float volume, out float finalvolume)
        {
            int v = VcaOf(vca);
            volume = finalvolume = v >= 0 ? FmodRuntime.VcaVolumes[v] : 0f;
            return v >= 0 ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_VCA_SetVolume(IntPtr vca, float volume)
        {
            int v = VcaOf(vca);
            if (v < 0) return ERR_INVALID_HANDLE;
            FmodRuntime.VcaVolumes[v] = Mathf.Max(0f, volume);
            FmodRuntime.UpdateBuses();
            return OK;
        }

        // ------------------------------------------------------------ Studio::Bank

        public static bool FMOD_Studio_Bank_IsValid(IntPtr bank) { return BankOf(bank) >= 0; }

        public static int FMOD_Studio_Bank_GetID(IntPtr bank, IntPtr id)
        {
            if (BankOf(bank) < 0) return ERR_INVALID_HANDLE;
            WriteGuid(id, null);
            return OK;
        }

        public static int FMOD_Studio_Bank_GetPath(IntPtr bank, IntPtr path, int size, out int retrieved)
        {
            int b = BankOf(bank);
            retrieved = 0;
            return b < 0 ? ERR_INVALID_HANDLE : WriteText("bank:/" + BankName(b), path, size, out retrieved);
        }

        public static int FMOD_Studio_Bank_Unload(IntPtr bank)
        {
            int b = BankOf(bank);
            if (b < 0) return ERR_INVALID_HANDLE;
            bankLoaded[b] = false;
            return OK;
        }

        // The clips load per event (createInstance, EventDescription.loadSampleData): a whole bank's would not fit.
        public static int FMOD_Studio_Bank_LoadSampleData(IntPtr bank) { return BankOf(bank) >= 0 ? OK : ERR_INVALID_HANDLE; }

        public static int FMOD_Studio_Bank_UnloadSampleData(IntPtr bank) { return BankOf(bank) >= 0 ? OK : ERR_INVALID_HANDLE; }

        public static int FMOD_Studio_Bank_GetLoadingState(IntPtr bank, IntPtr state)
        {
            int b = BankOf(bank);
            WriteInt(state, b >= 0 ? 3 : 1);
            return b >= 0 ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_Bank_GetSampleLoadingState(IntPtr bank, IntPtr state)
        {
            int b = BankOf(bank);
            WriteInt(state, b >= 0 ? 3 : 1);
            return b >= 0 ? OK : ERR_INVALID_HANDLE;
        }

        public static int FMOD_Studio_Bank_GetEventCount(IntPtr bank, out int count)
        {
            int b = BankOf(bank);
            count = 0;
            if (b < 0) return ERR_INVALID_HANDLE;
            foreach (FmodEvent ev in FmodRuntime.Events)
                if (ev.Data.path.Length > 0 && Array.IndexOf(ev.Data.banks, b) >= 0) count++;
            return OK;
        }

        public static int FMOD_Studio_Bank_GetEventList(IntPtr bank, IntPtr[] array, int capacity, out int count)
        {
            int b = BankOf(bank);
            count = 0;
            if (b < 0) return ERR_INVALID_HANDLE;
            foreach (FmodEvent ev in FmodRuntime.Events)
            {
                if (array == null || count >= capacity || count >= array.Length) break;
                if (ev.Data.path.Length > 0 && Array.IndexOf(ev.Data.banks, b) >= 0) array[count++] = DescriptionHandle(ev);
            }
            return OK;
        }

        public static int FMOD_Studio_Bank_GetStringCount(IntPtr bank, out int count)
        {
            count = 0;
            return BankOf(bank) >= 0 ? OK : ERR_INVALID_HANDLE;
        }
    }
}
