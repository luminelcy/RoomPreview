using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace RoomPreview
{
    /// <summary>P1.3: RoomSaveDataV2LocalFileRepository.GetSlots() postfix.
    /// The repo only enumerates slots known at Init (0-26), so runtime slots 27+ never reach the
    /// loader. Keep the base enumeration and append on-disk slots >=27, returned as an Il2Cpp
    /// List&lt;LocalFileSlot&gt; (never a managed iterator). Every call is logged so an Init-only
    /// call pattern is visible.</summary>
    internal static class GetSlotsPatch
    {
        private static bool _installed;
        private static bool _tried;
        private static int _calls;

        public static bool Installed => _installed;

        public static void Ensure()
        {
            if (_installed || _tried) return;
            _tried = true;
            try
            {
                Type t = GameBridge.T("RoomSaveDataV2LocalFileRepository");
                if (t == null)
                {
                    GameBridge.Log("getslots_patch install=fail stage=type_missing");
                    return;
                }
                MethodInfo target = t.GetMethod("GetSlots",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (target == null)
                {
                    GameBridge.Log("getslots_patch install=fail stage=method_missing type=" + t.FullName);
                    return;
                }
                if (PatchGate.Skip(target)) { GameBridge.Log("getslots_patch install=skip reason=async"); return; }
                Type ret = target.ReturnType;
                MethodInfo generic = typeof(GetSlotsPatch).GetMethod(nameof(PostfixGeneric),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (generic == null)
                {
                    GameBridge.Log("getslots_patch install=fail stage=postfix_missing");
                    return;
                }
                MethodInfo post = generic.MakeGenericMethod(ret);
                var harmony = new HarmonyLib.Harmony("RoomPreview.getslots");
                harmony.Patch(target, postfix: new HarmonyMethod(post));
                _installed = true;
                GameBridge.Log("getslots_patch install=ok target=" + t.FullName + "." + target.Name +
                    " ret=" + (ret == null ? "-" : ret.FullName));
            }
            catch (Exception e)
            {
                GameBridge.Log("getslots_patch install=fail err=" + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void PostfixGeneric<T>(ref T __result)
        {
            try
            {
                _calls++;
                object patched = BuildPatched(__result, _calls);
                if (patched == null) return;
                object casted = GameBridge.TryCastTo(patched, typeof(T));
                if (casted is T typed) __result = typed;
                else GameBridge.Log("getslots_patch ret_cast=0 call=" + _calls +
                    " want=" + typeof(T).FullName + " got=" + patched.GetType().FullName +
                    " ret_type=" + patched.GetType().Name + " keep=base");
            }
            catch (Exception e)
            {
                GameBridge.Log("getslots_patch fail call=" + _calls + " err=" +
                    e.GetType().Name + ": " + e.Message);
            }
        }

        private static object BuildPatched(object baseResult, int call)
        {
            Type slotType = GameBridge.T("LocalFileSlot");
            if (slotType == null)
            {
                GameBridge.Log("getslots_patch skip call=" + call + " reason=slot_type");
                return null;
            }
            Type listOpen = typeof(Il2CppSystem.Collections.Generic.List<>);
            Type listType = listOpen.MakeGenericType(slotType);
            object list = Activator.CreateInstance(listType);
            MethodInfo add = null;
            foreach (MethodInfo m in listType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "Add" && m.GetParameters().Length == 1) { add = m; break; }
            }
            if (list == null || add == null)
            {
                GameBridge.Log("getslots_patch skip call=" + call + " reason=list_ctor");
                return null;
            }

            var seen = new List<int>();
            int baseN = 0;
            string baseVia = "none";
            if (baseResult != null)
            {
                // Preferred: the interop IEnumerable + boxed Current (unbox to LocalFileSlot).
                try
                {
                    object ien = GameBridge.TryCastTo(baseResult,
                        typeof(Il2CppSystem.Collections.IEnumerable));
                    if (ien != null)
                    {
                        var e = ((Il2CppSystem.Collections.IEnumerable)ien).GetEnumerator();
                        baseVia = "ien";
                        while (e != null && e.MoveNext())
                        {
                            object item = null;
                            try { item = e.Current; } catch { }
                            if (item == null) continue;
                            object val = null;
                            try
                            {
                                var iob = item as Il2CppObjectBase;
                                if (iob != null && iob.Pointer != IntPtr.Zero)
                                {
                                    IntPtr data = IL2CPP.il2cpp_object_unbox(iob.Pointer);
                                    if (data != IntPtr.Zero) val = Marshal.PtrToStructure(data, slotType);
                                }
                            }
                            catch { }
                            if (val == null) val = item;
                            try { add.Invoke(list, new[] { val }); baseN++; } catch { }
                            int sid = SlotIdOf(val);
                            if (sid >= 0) seen.Add(sid);
                            if (baseN >= 512) break;
                        }
                    }
                }
                catch (Exception e)
                {
                    GameBridge.Log("getslots_patch base_enum=ien_fail call=" + call + " err=" +
                        (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message);
                }

                if (baseN == 0)
                {
                    // Generic interop interface: IEnumerable<LocalFileSlot>.
                    try
                    {
                        Type genIen = typeof(Il2CppSystem.Collections.Generic.IEnumerable<>)
                            .MakeGenericType(slotType);
                        object ien2 = GameBridge.TryCastTo(baseResult, genIen);
                        if (ien2 != null)
                        {
                            MethodInfo ge2 = ien2.GetType().GetMethod("GetEnumerator",
                                BindingFlags.Public | BindingFlags.Instance);
                            object en2 = ge2 == null ? null : ge2.Invoke(ien2, null);
                            MethodInfo mn2 = en2 == null ? null : en2.GetType().GetMethod("MoveNext",
                                BindingFlags.Public | BindingFlags.Instance);
                            PropertyInfo cur2 = en2 == null ? null : en2.GetType().GetProperty("Current",
                                BindingFlags.Public | BindingFlags.Instance);
                            while (mn2 != null && cur2 != null)
                            {
                                bool more = false;
                                try { more = (bool)mn2.Invoke(en2, null); } catch { break; }
                                if (!more) break;
                                object item = null;
                                try { item = cur2.GetValue(en2); } catch { }
                                if (item == null) continue;
                                try { add.Invoke(list, new[] { item }); baseN++; baseVia = "ien_generic"; } catch { }
                                int sid = SlotIdOf(item);
                                if (sid >= 0) seen.Add(sid);
                                if (baseN >= 512) break;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        GameBridge.Log("getslots_patch base_enum=ien_generic_fail call=" + call + " err=" +
                            (e.InnerException ?? e).GetType().Name);
                    }
                }

                if (baseN == 0)
                {
                    // Fallback: plain reflection over the managed proxy enumerator.
                    try
                    {
                        MethodInfo ge = baseResult.GetType().GetMethod("GetEnumerator",
                            BindingFlags.Public | BindingFlags.Instance);
                        object en = ge == null ? null : ge.Invoke(baseResult, null);
                        if (en != null)
                        {
                            MethodInfo mn = en.GetType().GetMethod("MoveNext",
                                BindingFlags.Public | BindingFlags.Instance);
                            PropertyInfo cur = en.GetType().GetProperty("Current",
                                BindingFlags.Public | BindingFlags.Instance);
                            while (mn != null && cur != null)
                            {
                                bool more = false;
                                try { more = (bool)mn.Invoke(en, null); } catch { break; }
                                if (!more) break;
                                object item = null;
                                try { item = cur.GetValue(en); } catch { }
                                if (item == null) continue;
                                try { add.Invoke(list, new[] { item }); baseN++; baseVia = "reflect"; } catch { }
                                int sid = SlotIdOf(item);
                                if (sid >= 0) seen.Add(sid);
                                if (baseN >= 512) break;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        GameBridge.Log("getslots_patch base_enum=reflect_fail call=" + call + " err=" +
                            (e.InnerException ?? e).GetType().Name);
                    }
                }

                if (baseN == 0)
                {
                    // Never replace the real enumeration with extras only: that would hide 0-26.
                    GameBridge.Log("getslots_patch skip call=" + call +
                        " reason=base_empty base_enum_via=" + baseVia);
                    return null;
                }
            }

            int extraN = 0;
            try
            {
                string dir = SaveStore.DefaultDir();
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (string p in Directory.GetFiles(dir, "RoomSaveDataV2_*.bin"))
                    {
                        Match m = Regex.Match(Path.GetFileNameWithoutExtension(p), @"^RoomSaveDataV2_(\d+)$");
                        if (!m.Success) continue;
                        int slot;
                        if (!int.TryParse(m.Groups[1].Value, out slot)) continue;
                        if (slot < 27) continue;
                        if (seen.Contains(slot)) continue;
                        object fs = null;
                        try { fs = Activator.CreateInstance(slotType, new object[] { slot }); } catch { }
                        if (fs == null) continue;
                        try { add.Invoke(list, new[] { fs }); extraN++; seen.Add(slot); } catch { }
                    }
                }
            }
            catch (Exception e)
            {
                GameBridge.Log("getslots_patch extra_scan=fail call=" + call + " err=" + e.GetType().Name);
            }

            // FINAL-TEMP: a temp slot may be below 27; append it explicitly.
            try
            {
                if (TempSlot.Active)
                {
                    int ts = TempSlot.Slot;
                    if (ts >= 0 && !seen.Contains(ts) &&
                        File.Exists(Path.Combine(SaveStore.DefaultDir(),
                            "RoomSaveDataV2_" + ts + ".bin")))
                    {
                        object fs = null;
                        try { fs = Activator.CreateInstance(slotType, new object[] { ts }); } catch { }
                        if (fs != null)
                        {
                            add.Invoke(list, new[] { fs });
                            extraN++;
                            seen.Add(ts);
                        }
                        TempSlot.LogExtraOnce();
                    }
                }
            }
            catch (Exception e)
            {
                GameBridge.Log("getslots_patch temp_append=fail err=" + e.GetType().Name);
            }

            seen.Sort();
            string slots = seen.Count == 0 ? "-" : string.Join(",", seen.Take(64).Select(x => x.ToString()).ToArray());
            GameBridge.Log("getslots_patch call=" + call + " base=" + baseN + " extra=" + extraN +
                " total=" + (baseN + extraN) + " slots=" + slots +
                " base_enum_via=" + baseVia);
            return list;
        }

        private static int SlotIdOf(object item)
        {
            try
            {
                object v = GameBridge.Prop(item, "SlotId");
                if (v != null) return Convert.ToInt32(v);
            }
            catch { }
            try
            {
                FieldInfo f = item.GetType().GetField("SlotId",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return Convert.ToInt32(f.GetValue(item));
            }
            catch { }
            return -1;
        }
    }
}
