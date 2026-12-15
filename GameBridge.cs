using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace RoomPreview
{
    internal static class GameBridge
    {
        private static readonly List<object> Containers = new List<object>();

        public static void RefreshContainers()
        {
            Containers.Clear();
            try
            {
                Type pc = T("ProjectContext");
                if (pc != null)
                {
                    PropertyInfo inst = pc.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                    object pci = inst != null ? inst.GetValue(null) : null;
                    object c = Prop(pci, "Container");
                    if (c != null) Containers.Add(c);
                }
            }
            catch { }

            try
            {
                Type sc = T("SceneContext");
                if (sc != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(sc));
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            UnityEngine.Object o = null;
                            try { o = arr[i]; } catch { continue; }
                            if (o == null) continue;
                            object so = Retype(o, sc);
                            object c = Prop(so, "Container");
                            if (c != null && !Containers.Contains(c)) Containers.Add(c);
                        }
                    }
                }
            }
            catch { }
        }

        private static readonly Dictionary<Assembly, Type[]> AsmTypes = new Dictionary<Assembly, Type[]>();
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>(StringComparer.Ordinal);
        private static bool _scanSummaryLogged;

        /// <summary>P4.7: strip user/account path prefix; keep only the relative part after SteamCloudSynced.</summary>
        public static string SafePath(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            const string marker = "SteamCloudSynced";
            int ix = p.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (ix >= 0) return "<cloud>" + p.Substring(ix + marker.Length);
            return "<path>";
        }

        public static void Log(string s)
        {
            try { MelonLogger.Msg("[PV] " + s); } catch { }
        }

        /// <summary>T-131: GetTypes() 可能抛 ReflectionTypeLoadException，不能整包跳过；取 ex.Types 非 null 项。</summary>
        private static Type[] TypesOf(Assembly a)
        {
            if (AsmTypes.TryGetValue(a, out Type[] cached)) return cached;

            Type[] types;
            try
            {
                types = a.GetTypes();
                Log("type_scan asm=" + a.GetName().Name + " ok types=" + types.Length);
            }
            catch (ReflectionTypeLoadException ex)
            {
                List<Type> list = new List<Type>();
                if (ex.Types != null)
                {
                    foreach (Type t in ex.Types)
                        if (t != null) list.Add(t);
                }
                types = list.ToArray();
                Log("type_scan asm=" + a.GetName().Name + " fail partial=" + types.Length +
                    " loader=" + (ex.LoaderExceptions != null ? ex.LoaderExceptions.Length : 0));
            }
            catch (Exception e)
            {
                types = Array.Empty<Type>();
                Log("type_scan asm=" + a.GetName().Name + " fail err=" + e.GetType().Name);
            }

            AsmTypes[a] = types;
            return types;
        }

        public static System.Collections.Generic.List<string> TypeNamesContaining(string token, int max)
        {
            var list = new System.Collections.Generic.List<string>();
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (Type t in TypesOf(a))
                {
                    if (t == null || t.Name == null) continue;
                    if (t.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string full = t.FullName ?? t.Name;
                    if (!list.Contains(full)) list.Add(full);
                    if (list.Count >= max) return list;
                }
            }
            return list;
        }

        public static Type T(string name)        {
            if (string.IsNullOrEmpty(name)) return null;
            if (TypeCache.TryGetValue(name, out Type hit) && hit != null) return hit;

            int asmCount = 0, typeCount = 0;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                asmCount++;
                foreach (Type t in TypesOf(a))
                {
                    if (t == null) continue;
                    typeCount++;
                    string n = t.Name;
                    string full = t.FullName ?? n;
                    if (n == name || full == name || full.EndsWith("." + name, StringComparison.Ordinal))
                    {
                        TypeCache[name] = t;
                        return t;
                    }
                    if (n == "Il2Cpp" + name || full.EndsWith(".Il2Cpp" + name, StringComparison.Ordinal))
                    {
                        TypeCache[name] = t;
                        return t;
                    }
                }
            }

            if (!_scanSummaryLogged)
            {
                _scanSummaryLogged = true;
                Log("type_scan summary asm=" + asmCount + " types=" + typeCount + " miss=" + name);
            }
            return null;
        }

        public static object Resolve(Type t)
        {
            if (t == null) return null;
            if (Containers.Count == 0) RefreshContainers();
            object ilType;
            try { ilType = Il2CppType.From(t); } catch { return null; }
            foreach (object c in Containers)
            {
                foreach (string m in new[] { "TryResolve", "Resolve" })
                {
                    object r = ResolveIn(c, ilType, m);
                    if (r != null) return r;
                }
            }
            return null;
        }

        private static object ResolveIn(object container, object ilType, string name)
        {
            try
            {
                foreach (MethodInfo m in container.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != name) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType.Name != "Type") continue;
                    try { object r = m.Invoke(container, new[] { ilType }); if (r != null) return r; } catch { }
                }
            }
            catch { }
            return null;
        }

        public static bool IsAlive(object o)
        {
            if (o == null) return false;
            try
            {
                var ob = o as Il2CppObjectBase;
                if (ob != null) return ob.Pointer != IntPtr.Zero && !ob.WasCollected;
                return true;
            }
            catch { return false; }
        }

        /// <summary>Unity-native liveness (catches destroyed Components whose proxy pointer
        /// is still non-zero). Use before touching transform/gameObject from a stale handler.</summary>
        public static bool IsUnityAlive(object o)
        {
            try
            {
                if (o == null) return false;
                UnityEngine.Object uo = o as UnityEngine.Object;
                return uo != null;
            }
            catch { return false; }
        }

        public static bool IsSceneObject(object o)
        {
            if (!IsAlive(o)) return false;
            try
            {
                object go = Prop(o, "gameObject");
                if (go == null) go = o;
                object sc = Prop(go, "scene");
                if (sc == null) return false;
                MethodInfo m = sc.GetType().GetMethod("IsValid",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                return m != null && (bool)m.Invoke(sc, null);
            }
            catch { return false; }
        }

        public static object NewInteropCt()
        {
            try { return Il2CppSystem.Threading.CancellationToken.None; }
            catch { return null; }
        }

        public static object Prop(object o, string name)
        {
            if (o == null) return null;
            if (!IsAlive(o)) return null;
            try
            {
                PropertyInfo p = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) return p.GetValue(o);
            }
            catch { }
            return Field(o, name);
        }

        public static object Field(object o, string name)
        {
            if (o == null) return null;
            if (!IsAlive(o)) return null;
            try
            {
                FieldInfo f = o.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(o);
            }
            catch { }
            return null;
        }

        public static bool SetProp(object o, string name, object value)
        {
            if (o == null) return false;
            try
            {
                PropertyInfo p = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanWrite) { p.SetValue(o, value); return true; }
            }
            catch { }
            try
            {
                FieldInfo f = o.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { f.SetValue(o, value); return true; }
            }
            catch { }
            return false;
        }

        public static object Retype(object o, Type type)
        {
            if (o == null || type == null) return o;
            try
            {
                if (o.GetType() == type) return o;
                Il2CppObjectBase ob = o as Il2CppObjectBase;
                if (ob != null) return Activator.CreateInstance(type, new object[] { ob.Pointer });
            }
            catch { }
            return o;
        }

        public static string ActiveSceneName()
        {
            try { return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; }
            catch { return "?"; }
        }

        /// <summary>C48: is the given scene the active one and loaded.</summary>
        public static bool IsActiveScene(string sceneName)
        {
            try
            {
                var s = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                return s.IsValid() && s.isLoaded && s.name == sceneName;
            }
            catch { return false; }
        }

        /// <summary>C45: exact scene presence (GetSceneByName + isLoaded), name must match "S_RoomEditScene".</summary>
        public static bool IsSceneLoaded(string sceneName)
        {
            try
            {
                if (string.IsNullOrEmpty(sceneName)) return false;
                var s = UnityEngine.SceneManagement.SceneManager.GetSceneByName(sceneName);
                return s.IsValid() && s.isLoaded;
            }
            catch { return false; }
        }

        /// <summary>C45: build List&lt;T&gt; on the il2cpp side. T("List`1") resolves System.List,
        /// which RestoreAsync rejects with "System.List cannot convert to Il2CppSystem.List".</summary>
        private static Type Il2CppListOf(Type element)
        {
            if (element == null) return null;
            try
            {
                Type open = typeof(Il2CppSystem.Collections.Generic.List<int>).GetGenericTypeDefinition();
                return open.MakeGenericType(element);
            }
            catch (Exception e) { Log("il2cpp_list_type_fail err=" + e.GetType().Name); return null; }
        }

        /// <summary>T-171: scene handle used to detect a real reload; 0 when unavailable.</summary>
        public static int ActiveSceneHandle()
        {
            try { return UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle; }
            catch { return 0; }
        }

        /// <summary>T-191: find a loaded RoomEdit scene even when it is not the active scene (additive load).</summary>
        public static string FindEditSceneName()
        {
            try
            {
                var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (active.name == "S_RoomEditScene") return active.name;

                int n = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = 0; i < n; i++)
                {
                    var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!s.isLoaded || string.IsNullOrEmpty(s.name)) continue;
                    if (s.name.IndexOf("RoomEdit", StringComparison.OrdinalIgnoreCase) >= 0) return s.name;
                }
            }
            catch { }
            return null;
        }

        public const string VarsFullName = "Project.HomeScene.RoomScene.RoomSceneVariables";
        private static string _lastVarsVia;

        private static object _capturedVars;
        private static bool _captureLogged;

        public static object CapturedVars => _capturedVars;

        public static void CaptureVars(object vars)
        {
            if (vars == null) return;
            _capturedVars = vars;
            if (!_captureLogged)
            {
                _captureLogged = true;
                Log("vars_captured via=ctor");
            }
        }

        private static object FindFirst(Type type, out int count)
        {
            count = 0;
            try
            {
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(type));
                if (arr == null) return null;
                count = arr.Length;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object typed = Retype(o, type);
                    if (typed != null) return typed;
                }
            }
            catch { }
            return null;
        }

        private static object ResolveInContainer(object container, Type type)
        {
            if (container == null || type == null) return null;
            try
            {
                object ilType = Il2CppType.From(type);
                foreach (string m in new[] { "TryResolve", "Resolve" })
                {
                    object r = ResolveIn(container, ilType, m);
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        /// <summary>T-182: RoomSceneInstaller._sceneSequence(0x948) → RoomSceneSequence.&lt;RoomSceneVariables&gt;k__BackingField(0x30), via Il2Cpp fields.</summary>
        private static DateTime _instLogAt = DateTime.MinValue;
        private static object _varsCache;
        private static int _varsCacheHandle = int.MinValue;
        private static string _varsCacheName = null;
        private static DateTime _varsCacheAt = DateTime.MinValue;
        private static int _varsHit;
        private static int _varsMiss;
        private static DateTime _varsSumAt = DateTime.MinValue;
        private static DateTime _instBySceneAt = DateTime.MinValue;
        private static DateTime _handlersBySceneAt = DateTime.MinValue;
        private static string _hcSceneName;
        private static int _hcCount = -1;
        private static DateTime _hcAt = DateTime.MinValue;
        private static int _placedCache = -1;
        private static DateTime _placedCacheAt = DateTime.MinValue;
        private static int _placedCacheHandle = int.MinValue;
        private static string _placedCacheDetail = null;

        public static object ResolveVarsViaInstaller(out string reason)
        {
            reason = null;
            try
            {
                int ah0 = ActiveSceneHandle();
                string sn0 = ActiveSceneName();
                if (_varsCache != null && sn0 == _varsCacheName && ah0 == _varsCacheHandle &&
                    (DateTime.UtcNow - _varsCacheAt).TotalSeconds < 2.0)
                {
                    reason = "cached";
                    _varsHit++;
                    VarsSum(sn0);
                    return _varsCache;
                }
                _varsMiss++;
                Type instType = T("RoomSceneInstaller");
                if (instType == null) { reason = "installer_type_missing"; VarsSum(sn0); return null; }
                object vars = PickVarsFromInstallers(instType, sn0, out string pickLog);
                if (!string.IsNullOrEmpty(pickLog)) Log(pickLog);
                if (vars == null) { reason = "vars_missing_all"; VarsSum(sn0); return null; }
                _varsCache = vars;
                _varsCacheHandle = ah0;
                _varsCacheName = sn0;
                _varsCacheAt = DateTime.UtcNow;
                VarsSum(sn0);
                return vars;
            }
            catch (Exception e)
            {
                reason = "installer_exception:" + e.GetType().Name;
                return null;
            }
        }

        /// <summary>T-134 备选：room scene DI 容器（RoomSceneInstaller.Container@0x20）TryResolve(Type)；泛型 Resolve&lt;T&gt; 不用。</summary>
        /// <summary>FINAL3: scene name of a live object; null when it is a prefab/bundle asset.</summary>
        private static string SceneNameOf(UnityEngine.Object o)
        {
            if (o == null) return null;
            try
            {
                UnityEngine.Component comp = null;
                try { comp = o.TryCast<UnityEngine.Component>(); } catch { }
                UnityEngine.GameObject go = comp == null ? null : comp.gameObject;
                if (go != null)
                {
                    var sc = go.scene;
                    if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) return sc.name;
                }
            }
            catch { }
            return null;
        }

        public static int CountHandlersInScene(string sceneName)
        {
            try
            {
                if (string.IsNullOrEmpty(sceneName)) return -1;
                if (_hcSceneName == sceneName && _hcCount >= 0 &&
                    (DateTime.UtcNow - _hcAt).TotalMilliseconds < 500)
                    return _hcCount;
                Type ht = T("RoomItemObjectHandler");
                if (ht == null) return -1;
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(ht));
                if (arr == null) return 0;
                int n = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    if (SceneNameOf(o) == sceneName) n++;
                }
                _hcSceneName = sceneName;
                _hcCount = n;
                _hcAt = DateTime.UtcNow;
                return n;
            }
            catch { return -1; }
        }

        private static DateTime _pickLogAt = DateTime.MinValue;
        private static DateTime _varsLogAt = DateTime.MinValue;
        private static DateTime _varsPathAt = DateTime.MinValue;
        private static DateTime _varsMissAt = DateTime.MinValue;

        private static bool Rate(ref DateTime at, double sec)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now < at) return false;
                at = now.AddSeconds(sec);
                return true;
            }
            catch { return true; }
        }

        /// <summary>P2-p3: installer_pick n=0 max 1 per 5s (hits are always logged).</summary>
        private static bool PickLogAllowed() { return Rate(ref _pickLogAt, 10.0); }

        /// <summary>P2-p3: vars failure logs max 1 per 5s (success paths always logged).</summary>
        private static bool VarsLogAllowed() { return Rate(ref _varsLogAt, 5.0); }

        /// <summary>SP9-d17: vars_path logs have their own 5s budget (do not eat the fail budget).</summary>
        private static bool VarsPathAllowed() { return Rate(ref _varsPathAt, 5.0); }

        private static object PickVarsFromInstallers(Type instType, string activeName, out string pickLog)
        {
            pickLog = null;
            object bestVars = null;
            string bestName = "-";
            string bestSeq = "-";
            string bestInst = "-";
            int bestPlaced = -1;
            int bestIdx = 0;
            bool bestMatch = false;
            int total = 0;
            try
            {
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(instType));
                if (arr == null)
                {
                    pickLog = PickLogAllowed()
                        ? "installer_pick name=- seq=- handlers=- n=0 total=0" : null;
                    return null;
                }
                total = arr.Length;
                Type seqType = T("RoomSceneSequence");
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object inst = Retype(o, instType);
                    if (inst == null) continue;
                    string instName = SceneNameOf(o) ?? "-";
                    object seq = null;
                    object vars = null;
                    try
                    {
                        if (seqType != null &&
                            TryReadField(inst, instType, "_sceneSequence", out seq, out _) && seq != null)
                        {
                            object sq = CastObject(seq, seqType) ?? seq;
                            if (!TryReadField(sq, seqType, "<RoomSceneVariables>k__BackingField", out vars, out _))
                                vars = Prop(sq, "RoomSceneVariables");
                            seq = sq;
                        }
                    }
                    catch { }
                    if (vars == null) continue;
                    string seqName = "-";
                    try
                    {
                        UnityEngine.Object so = seq as UnityEngine.Object;
                        if (so != null)
                        {
                            string s1 = SceneNameOf(so);
                            if (!string.IsNullOrEmpty(s1)) seqName = s1;
                        }
                    }
                    catch { }
                    string pickName = seqName != "-" ? seqName : instName;
                    int placed = -1;
                    try
                    {
                        object list = ReadMember(vars, "PlacedRoomObjectList");
                        if (list != null) placed = CountOf(list);
                    }
                    catch { }
                    bool match = !string.IsNullOrEmpty(activeName) && pickName == activeName;
                    bool take;
                    if (match != bestMatch) take = match;
                    else take = placed > bestPlaced;
                    if (!take) continue;
                    bestVars = vars;
                    bestName = pickName;
                    bestSeq = seqName;
                    bestInst = instName;
                    bestPlaced = placed;
                    bestIdx = i + 1;
                    bestMatch = match;
                }
            }
            catch { }
            if (bestVars == null)
            {
                pickLog = PickLogAllowed()
                    ? "installer_pick name=- seq=- handlers=- n=0 total=" + total : null;
                return null;
            }
            int handlers = -1;
            try { handlers = CountHandlersInScene(bestName); } catch { }
            pickLog = "installer_pick name=" + bestName + " seq=" + bestSeq +
                      " handlers=" + handlers + " n=" + bestIdx + " total=" + total +
                      " inst=" + bestInst + " placed=" + bestPlaced;
            return bestVars;
        }

        private static void VarsSum(string sn)
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                if (_varsSumAt == DateTime.MinValue) _varsSumAt = now.AddSeconds(5);
                if (now < _varsSumAt) return;
                Log("vars_cache hit=" + _varsHit + " miss=" + _varsMiss +
                    " name=" + (string.IsNullOrEmpty(sn) ? "-" : sn));
                _varsHit = 0;
                _varsMiss = 0;
                _varsSumAt = now.AddSeconds(5);
            }
            catch { }
        }

        /// <summary>P5-FINAL: group live instances of a type by owning scene, 5s rate limited.</summary>
        /// <summary>FINAL3: group live objects by owning scene; installer lines key on the sequence scene.</summary>
        public static void DumpByScene(string typeName, string tag)
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                bool isInst = tag == "installer";
                if (isInst)
                {
                    if (now < _instBySceneAt) return;
                    _instBySceneAt = now.AddSeconds(5);
                }
                else
                {
                    if (now < _handlersBySceneAt) return;
                    _handlersBySceneAt = now.AddSeconds(5);
                }
                string lbl = isInst ? "installer_by_scene" : "handlers_by_scene";
                Type t = T(typeName);
                if (t == null) { Log(lbl + " type_missing"); return; }
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(t));
                if (arr == null) { Log(lbl + " n=0"); return; }
                Type seqType = isInst ? T("RoomSceneSequence") : null;
                var dict = new Dictionary<string, int>(StringComparer.Ordinal);
                var samp = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    string instName = SceneNameOf(o);
                    if (instName == null) continue; // prefab/bundle asset, not in a loaded scene
                    string key = instName;
                    string seqName = "-";
                    if (isInst && seqType != null)
                    {
                        try
                        {
                            object inst = Retype(o, t);
                            object seq = null;
                            if (inst != null &&
                                TryReadField(inst, t, "_sceneSequence", out seq, out _) && seq != null)
                            {
                                UnityEngine.Object so = seq as UnityEngine.Object;
                                if (so != null)
                                {
                                    string s1 = SceneNameOf(so);
                                    if (!string.IsNullOrEmpty(s1)) seqName = s1;
                                }
                            }
                        }
                        catch { }
                        if (seqName != "-") key = seqName;
                        samp[key] = "inst=" + instName + " seq=" + seqName;
                    }
                    dict.TryGetValue(key, out int c);
                    dict[key] = c + 1;
                }
                if (dict.Count == 0) { Log(lbl + " n=0"); return; }
                foreach (var kv in dict)
                {
                    string extra = "";
                    if (isInst && samp.ContainsKey(kv.Key)) extra = " " + samp[kv.Key];
                    Log(lbl + " name=" + kv.Key + " n=" + kv.Value + extra);
                }
            }
            catch { }
        }

        public static object ResolveVarsViaRoomContainer(out string reason, out bool interfaceOnly)
        {
            reason = null;
            interfaceOnly = false;
            try
            {
                Type varsType = T("RoomSceneVariables") ?? TFull(VarsFullName);
                if (varsType == null) { reason = "vars_type_missing"; return null; }

                Type instType = T("RoomSceneInstaller");
                if (instType == null) { reason = "installer_type_missing"; return null; }

                object inst = FindFirst(instType, out _);
                if (inst == null) { reason = "installer_null"; return null; }

                object container = Prop(inst, "Container");
                if (container == null) container = Field(inst, "<Container>k__BackingField");
                if (container == null) { reason = "container_missing"; return null; }

                object vars = TryResolveDi(container, varsType);
                if (vars != null) return vars;

                Type getterType = TFull(GetterFullName);
                if (getterType != null)
                {
                    object iface = TryResolveDi(container, getterType);
                    if (iface != null) { interfaceOnly = true; return iface; }
                }

                reason = "di=interface_only";
                return null;
            }
            catch (Exception e)
            {
                reason = "roomContainer_exception:" + e.GetType().Name;
                return null;
            }
        }

        private static object TryResolveDi(object container, Type type)
        {
            if (container == null || type == null) return null;
            try
            {
                object ilType = Il2CppType.From(type);
                foreach (MethodInfo m in container.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "TryResolve" && m.Name != "Resolve") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1) continue;
                    if (ps[0].ParameterType.Name != "Type") continue;
                    try { object r = m.Invoke(container, new[] { ilType }); if (r != null) return r; } catch { }
                }
            }
            catch { }
            return null;
        }

        /// <summary>T-134 兜底：ProjectContext.Instance.Container（project 容器）。</summary>
        public static object ResolveVarsViaProjectContext(out string reason)
        {
            reason = null;
            try
            {
                Type varsType = T("RoomSceneVariables") ?? TFull(VarsFullName);
                if (varsType == null) { reason = "vars_type_missing"; return null; }

                Type pcType = T("ProjectContext");
                if (pcType == null) { reason = "projectContext_type_missing"; return null; }

                PropertyInfo inst = pcType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                object pci = inst != null ? inst.GetValue(null) : null;
                if (pci == null) { reason = "projectContext_null"; return null; }

                object container = Prop(pci, "Container");
                if (container == null) container = Field(pci, "Container");
                if (container == null) { reason = "container_missing"; return null; }

                object vars = ResolveInContainer(container, varsType);
                if (vars == null) { reason = "tryResolve_null"; return null; }
                return vars;
            }
            catch (Exception e)
            {
                reason = "projectContext_exception:" + e.GetType().Name;
                return null;
            }
        }

        /// <summary>T-134: installer → sceneContext → projectContext 三路依次。</summary>
        public static object ResolveVars(out string reason, out string via)
        {
            reason = null;
            via = null;
            try
            {
                if (_capturedVars != null)
                {
                    via = "captured";
                    NoteVarsOk(via);
                    return _capturedVars;
                }
                if (DateTime.UtcNow < _varsMissAt)
                {
                    reason = "vars_miss_throttle";
                    return null;
                }

                object vars = ResolveVarsViaInstaller(out string r1);
                if (vars != null)
                {
                    via = "installer.sceneSequence";
                    Log("vars_path installer=ok");
                    NoteVarsOk(via);
                    return vars;
                }
                if (VarsPathAllowed()) Log("vars_path installer=" + r1);

                vars = ResolveVarsViaRoomContainer(out string r2, out bool interfaceOnly);
                if (vars != null)
                {
                    via = interfaceOnly ? "roomContainer.interface" : "roomContainer.instance";
                    Log("vars_path roomContainer=ok" + (interfaceOnly ? " interface_only" : ""));
                    NoteVarsOk(via);
                    return vars;
                }
                if (VarsPathAllowed()) Log("vars_path roomContainer=" + r2);

                vars = ResolveVarsViaProjectContext(out string r3);
                if (vars != null)
                {
                    via = "projectContext.container";
                    Log("vars_path projectContext=ok");
                    NoteVarsOk(via);
                    return vars;
                }
                if (VarsPathAllowed()) Log("vars_path projectContext=" + r3);

                _varsMissAt = DateTime.UtcNow.AddSeconds(1.0);
                reason = "vars_resolve_fail";
                if (VarsLogAllowed())
                Log("vars_resolve_fail installer=" + r1 + " roomContainer=" + r2 +
                    " projectContext=" + r3);
                return null;
            }
            catch (Exception e)
            {
                reason = "vars_exception:" + e.GetType().Name;
                return null;
            }
        }

        private static void NoteVarsOk(string via)
        {
            if (via == _lastVarsVia) return;
            _lastVarsVia = via;
            Log("vars_ok via=" + via);
        }

        public static bool InRoomScene(out object sceneVars)
        {
            return InRoomScene(out sceneVars, out _);
        }

        public static bool InRoomScene(out object sceneVars, out string reason)
        {
            sceneVars = null;
            reason = null;
            if (ActiveSceneName() != "S_RoomScene")
            {
                reason = "not_in_room_scene";
                return false;
            }

            sceneVars = ResolveVars(out reason, out string via);
            if (sceneVars == null)
            {
                Log("in_room_scene=no reason=" + reason + (via != null ? " via=" + via : ""));
                return false;
            }
            var ob = sceneVars as Il2CppObjectBase;
            if (ob != null && ob.Pointer == IntPtr.Zero)
            {
                reason = "dead_vars";
                sceneVars = null;
                Log("in_room_scene=no reason=dead_vars");
                return false;
            }
            return true;
        }

        public const string GetterFullName = "Project.HomeScene.RoomScene.ICurrentUserRoomDataGetter";

        /// <summary>Exact full-name type lookup (no short-name fuzzing). Used only as getter fallback.</summary>
        public static Type TFull(string fullName)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (Type t in TypesOf(a))
                {
                    if (t != null && t.FullName == fullName) return t;
                }
            }
            return null;
        }

        /// <summary>RoomSceneVariables itself implements the getter: read CurrentUserRoomData off the resolved instance.</summary>
        public static object CurrentFromVars(object vars)
        {
            if (vars == null) return null;
            try
            {
                PropertyInfo p = vars.GetType().GetProperty("CurrentUserRoomData",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead)
                {
                    try { object v = p.GetValue(vars); if (v != null) return v; } catch { }
                }
            }
            catch { }
            try
            {
                MethodInfo m = vars.GetType().GetMethod("get_CurrentUserRoomData",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null && m.GetParameters().Length == 0)
                {
                    try { object v = m.Invoke(vars, null); if (v != null) return v; } catch { }
                }
            }
            catch { }
            try
            {
                foreach (MethodInfo m in vars.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (!m.Name.EndsWith("GetCurrentUserRoomData", StringComparison.Ordinal)) continue;
                    if (m.GetParameters().Length != 0) continue;
                    try { object v = m.Invoke(vars, null); if (v != null) return v; } catch { }
                }
            }
            catch { }
            try
            {
                object variable = GetCurrentRoomDataVariable(vars);
                object v = GetVariableValue(variable);
                if (v != null) return v;
            }
            catch { }
            return null;
        }

        public static object GetCurrentRoomDataVariable(object vars)        {
            if (vars == null) return null;
            object variable = Prop(vars, "CurrentUserRoomDataVariable");
            if (variable != null) return variable;
            Type vt = T("RoomSceneVariables");
            if (vt == null) vt = vars.GetType();
            string fvia;
            if (TryReadField(vars, vt, "<CurrentUserRoomDataVariable>k__BackingField", out variable, out fvia))
            {
                Log("vars_current_variable via=" + fvia);
                return variable;
            }
            return null;
        }

        private static object GetVariableValue(object variable)
        {
            if (variable == null) return null;
            if (TryReadVariableValue(variable, T("CurrentUserRoomData"), out object v, out _)) return v;
            return null;
        }

        /// <summary>
        /// T-183: read ObservableVariable&lt;T&gt; value through IVariableReader&lt;T&gt;.Read(), then
        /// ObservableVariable&lt;T&gt;._reactiveProperty@0x0 → ReactiveProperty&lt;T&gt;.Value.
        /// Read-only; never assigns.
        /// </summary>
        public static bool TryReadVariableValue(object variable, Type valueType, out object value, out string via)
        {
            value = null;
            via = null;
            if (variable == null || valueType == null) return false;

            // path 1: IVariableReader<T>.Read()
            try
            {
                Type open = T("IVariableReader`1");
                if (open != null)
                {
                    Type iface = open.MakeGenericType(valueType);
                    object typed = TryCastTo(variable, iface);
                    Log("value_reader_cast=" + (typed != null ? "ok" : "fail") + " rawclass=" + RawClass(variable));
                    if (typed != null)
                    {
                        MethodInfo read = null;
                        try { read = iface.GetMethod("Read", Type.EmptyTypes); } catch { }
                        if (read == null)
                        {
                            foreach (MethodInfo m in iface.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                            {
                                if (m.Name == "Read" && m.GetParameters().Length == 0) { read = m; break; }
                            }
                        }
                        if (read != null)
                        {
                            try
                            {
                                object v = read.Invoke(typed, null);
                                if (v != null) { value = v; via = "iface"; Log("value_via=iface"); return true; }
                            }
                            catch (Exception e)
                            {
                                Log("value_iface_read_fail err=" + (e.InnerException ?? e).GetType().Name);
                            }
                        }
                    }
                }
            }
            catch (Exception e) { Log("value_iface_fail err=" + e.GetType().Name); }

            // path 2: ObservableVariable<T>._reactiveProperty @0x0 → ReactiveProperty<T>.Value
            try
            {
                Type ovOpen = T("ObservableVariable`1");
                Type rpOpen = T("ReactiveProperty`1");
                if (ovOpen != null && rpOpen != null)
                {
                    Type obsType = ovOpen.MakeGenericType(valueType);
                    object obs = TryCastTo(variable, obsType) ?? variable;

                    object rp;
                    string fvia;
                    if (TryReadField(obs, obsType, "_reactiveProperty", out rp, out fvia))
                    {
                        Log("value_reactive_field via=" + fvia);
                        Type rpType = rpOpen.MakeGenericType(valueType);
                        object typed = TryCastTo(rp, rpType) ?? rp;

                        object v = ReadMember(typed, "Value");
                        if (v == null)
                        {
                            try
                            {
                                MethodInfo g = typed.GetType().GetMethod("get_Value",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                    null, Type.EmptyTypes, null);
                                if (g != null) v = g.Invoke(typed, null);
                            }
                            catch { }
                        }
                        if (v == null)
                        {
                            string rfvia;
                            TryReadField(typed, rpType, "currentValue", out v, out rfvia);
                        }
                        if (v != null) { value = v; via = "reactive"; Log("value_via=reactive"); return true; }
                        Log("value_fail at=field err=reactive_value_null");
                    }
                    else Log("value_fail at=field err=_reactiveProperty_missing");
                }
            }
            catch (Exception e) { Log("value_reactive_fail err=" + e.GetType().Name); }

            if (via == null) Log("value_fail at=iface|field err=null");
            return false;
        }

        public static string CurrentId(object current) => IdOfCurrent(current);

        private static string IdOfCurrent(object current)
        {
            try
            {
                object urd = ReadMember(current, "UserRoomData");
                object rid = ReadMember(urd, "RoomBaseId");
                object v = ReadMember(rid, "Value") ?? ReadMember(rid, "Id");
                if (v != null) return ToInt(v).ToString();
                object list = ReadMember(urd, "UserRoomItemPlacementDataList");
                if (list != null) return "items=" + CountOf(list);
            }
            catch { }
            return "?";
        }

        /// <summary>Read the live room data. Primary: RoomSceneVariables.CurrentUserRoomData; fallback: full-name getter.</summary>
        /// <summary>TEMP-f: roomId carried by the live CurrentUserRoomData (best effort).</summary>
        public static int CurrentRoomIdFromUrd()
        {
            try
            {
                object cur = GetCurrentUserRoomData(null, out _, out _);
                if (cur == null) return -1;
                object id = Prop(cur, "UserRoomId");
                object idx = id != null ? Prop(id, "Index") : null;
                if (idx == null) idx = Prop(cur, "Index");
                if (idx == null) return -1;
                return Convert.ToInt32(idx);
            }
            catch { return -1; }
        }

        public static object GetCurrentUserRoomData(object sceneVars, out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                object vars = sceneVars;
                if (vars == null) vars = _capturedVars;
                if (vars == null)
                {
                    vars = ResolveVars(out string vreason, out _);
                    if (vars == null) err = vreason;
                }

                if (vars != null)
                {
                    object v = CurrentFromVars(vars);
                    if (v != null)
                    {
                        via = ReferenceEquals(vars, _capturedVars) ? "captured" : "RoomSceneVariables.CurrentUserRoomData";
                        return v;
                    }
                    err = "prop_null";
                }

                Type getterType = TFull(GetterFullName);
                if (getterType != null)
                {
                    object getter = Resolve(getterType);
                    if (getter == null) { RefreshContainers(); getter = Resolve(getterType); }
                    if (getter != null)
                    {
                        object v = CurrentFromVars(getter);
                        if (v != null) { via = "IFACE:" + getterType.Name; return v; }
                        err = "getter_null";
                    }
                    else
                    {
                        err = "getter_resolve";
                    }
                }
                else if (err == null)
                {
                    err = "getter_type_missing";
                }
                return null;
            }
            catch (Exception e)
            {
                err = "getter_exception:" + e.GetType().Name;
                return null;
            }
        }

        public static object DeserializeSave(string json, out string err)
        {
            err = null;
            try
            {
                Type saveType = T("RoomSaveDataV2");
                if (saveType == null) { err = "RoomSaveDataV2 type missing"; return null; }

                Type js = T("JsonSerializer");
                if (js != null)
                {
                    object inst = null;
                    try { inst = Activator.CreateInstance(js); } catch { }
                    if (inst == null) inst = Resolve(T("IJsonSerializer"));
                    if (inst != null)
                    {
                        MethodInfo def = js.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition &&
                                                 m.GetParameters().Length == 1 &&
                                                 m.GetParameters()[0].ParameterType == typeof(string));
                        if (def != null)
                        {
                            try
                            {
                                MethodInfo m = def.MakeGenericMethod(saveType);
                                object r = m.Invoke(inst, new object[] { json });
                                if (r != null) return r;
                            }
                            catch (Exception e) { err = "game_json: " + e.GetType().Name; }
                        }
                    }
                }

                Type jc = T("JsonConvert");
                if (jc != null)
                {
                    foreach (MethodInfo m in jc.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "DeserializeObject") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length != 2 || ps[0].ParameterType != typeof(string)) continue;
                        try
                        {
                            object arg = ps[1].ParameterType == typeof(Type) ? saveType : (object)Il2CppType.From(saveType);
                            object r = m.Invoke(null, new[] { json, arg });
                            if (r != null) return r;
                        }
                        catch { }
                    }
                }

                if (err == null) err = "no_serializer";
                return null;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return null;
            }
        }

        public static object UserRoomDataOf(object save)
        {
            object wrapper = Prop(save, "UserRoomDataWrapper");
            return Prop(wrapper, "UserRoomData");
        }

        public static object SaveWrapper(object save)
        {
            object wrapper = Prop(save, "UserRoomDataWrapper");
            if (wrapper != null) return wrapper;
            string v;
            TryReadField(save, save == null ? null : save.GetType(), "<UserRoomDataWrapper>k__BackingField", out wrapper, out v);
            return wrapper;
        }

        public static bool Inject(object urd, out object sceneVars, out string err)
        {
            err = null;
            sceneVars = null;
            try
            {
                if (!InRoomScene(out sceneVars)) { err = "not_in_room_scene"; return false; }
                object variable = GetCurrentRoomDataVariable(sceneVars);
                if (variable == null) { err = "current_variable_missing"; return false; }

                Type curType = T("CurrentUserRoomData");
                object cur = Activator.CreateInstance(curType, new object[] { urd });
                if (SetProp(variable, "Value", cur)) return true;

                foreach (string mName in new[] { "Set", "set_Value" })
                {
                    foreach (MethodInfo m in variable.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != mName) continue;
                        if (m.GetParameters().Length != 1) continue;
                        try { m.Invoke(variable, new[] { cur }); return true; } catch { }
                    }
                }
                err = "set_value_failed";
                return false;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>P2.6: push MoveToTitleRequest via IRequestPusher&lt;MoveToTitleRequest&gt; (title scene).</summary>
        public static bool PushMoveToTitleRequest(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("MoveToTitleRequest");
                Type open = T("IRequestPusher`1");
                if (rt == null || open == null) { err = "type_missing"; return false; }
                Type closed = open.MakeGenericType(rt);
                object pusher = Resolve(closed);
                if (pusher == null) { err = "pusher_null"; return false; }
                object req = Activator.CreateInstance(rt);
                Type iface = PusherIface(rt);
                object typed = iface == null ? null : TryCastTo(pusher, iface);
                if (typed != null && TryInvokeInterface(typed, iface, rt, req)) { via = "di"; return true; }
                if (TryInvokeRequest(pusher, req, rt, out _)) { via = "di_raw"; return true; }
                err = "invoke_fail";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.6b: push TitleSequenceNextRequest (title full-screen click layer).</summary>
        public static bool PushTitleSequenceNext(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("TitleSequenceNextRequest");
                Type open = T("IRequestPusher`1");
                if (rt == null || open == null) { err = "type_missing"; return false; }
                Type closed = open.MakeGenericType(rt);
                object pusher = Resolve(closed);
                object req = Activator.CreateInstance(rt);
                if (pusher != null)
                {
                    Type iface = PusherIface(rt);
                    object typed = iface == null ? null : TryCastTo(pusher, iface);
                    if (typed != null && TryInvokeInterface(typed, iface, rt, req)) { via = "di"; return true; }
                    if (TryInvokeRequest(pusher, req, rt, out _)) { via = "di_raw"; return true; }
                }

                // TitleSceneSequence consumer @0x30 fallback
                try
                {
                    Type st = T("TitleSceneSequence");
                    if (st != null)
                    {
                        object seq = FindFirst(st, out _);
                        if (seq != null)
                        {
                            object cons;
                            if (TryReadField(seq, st, "<TitleSequenceNextRequestConsumer>k__BackingField",
                                    out cons, out _) && cons != null)
                            {
                                if (TryInvokeConsumerPush(cons, rt, req, out _, out _))
                                { via = "seq_consumer"; return true; }
                            }
                        }
                    }
                }
                catch { }
                err = pusher == null ? "pusher_null" : "invoke_fail";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.6: click the title scene's start/continue button by label text.</summary>
        public static bool ClickTitleStart(out string name, out string err)
        {
            name = null;
            err = null;
            try
            {
                Type bt = T("Button");
                if (bt == null) { err = "button_type"; return false; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                if (arr == null) { err = "no_buttons"; return false; }
                int n = 0;
                for (int i = 0; i < arr.Length && n < 40; i++)
                {
                    UnityEngine.Object uo = null;
                    try { uo = arr[i]; } catch { continue; }
                    if (uo == null) continue;
                    var comp = uo as UnityEngine.Component;
                    var go = comp == null ? null : comp.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    n++;
                    string txt = ButtonText(comp);
                    string lt = (txt ?? "").ToLowerInvariant();
                    string nm = go.name;
                    if (!(lt.Contains("开始") || lt.Contains("继续") || lt.Contains("start") ||
                          lt.Contains("continue") || lt.Contains("つづき") || lt.Contains("はじめ")))
                        continue;
                    object onClick = Prop(uo, "onClick");
                    if (onClick == null) continue;
                    MethodInfo inv = null;
                    foreach (MethodInfo m in onClick.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                    }
                    if (inv == null) continue;
                    inv.Invoke(onClick, null);
                    name = txt + "@" + nm;
                    Log("p26_title_click name=" + name + " path=" + PathOf(comp));
                    return true;
                }
                err = "no_start_button";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.5: set the current room data variable directly (restore/overwrite).</summary>
        public static bool SetCurrentUserRoomData(object cur, out object sceneVars, out string err)
        {
            err = null;
            sceneVars = null;
            try
            {
                if (!InRoomScene(out sceneVars)) { err = "not_in_room_scene"; return false; }
                object variable = GetCurrentRoomDataVariable(sceneVars);
                if (variable == null) { err = "current_variable_missing"; return false; }
                if (cur == null) { err = "value_null"; return false; }
                if (SetProp(variable, "Value", cur)) return true;
                foreach (string mName in new[] { "Set", "set_Value" })
                {
                    foreach (MethodInfo m in variable.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != mName || m.GetParameters().Length != 1) continue;
                        try { m.Invoke(variable, new[] { cur }); return true; } catch { }
                    }
                }
                err = "set_value_failed";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>T-182 v3: read-only chain probe (installer → sequence → vars → current value).</summary>
        public static bool ProbeVarsChain(out object vars, out object current)
        {
            vars = null;
            current = null;
            try
            {
                vars = ResolveVarsViaInstaller(out string reason);
                if (vars == null)
                {
                    Log("chain_fail at=sceneSequence|vars err=" + reason);
                    return false;
                }
                object variable = GetCurrentRoomDataVariable(vars);
                if (variable == null)
                {
                    Log("chain_fail at=value err=variable_missing");
                    return false;
                }
                if (!TryReadVariableValue(variable, T("CurrentUserRoomData"), out current, out string vvia))
                {
                    Log("chain_fail at=value err=value_missing");
                    return false;
                }
                Log("value_ok via=" + vvia + " id=" + IdOfCurrent(current));
                Log("chain_ok sceneSequence=1 vars=1");
                return true;
            }
            catch (Exception e)
            {
                Log("chain_fail at=exception err=" + e.GetType().Name);
                return false;
            }
        }

        /// <summary>T-182 v3: deep-copy CurrentUserRoomData to JSON (game serializer first, Newtonsoft fallback).</summary>
        public static string SerializeCurrent(object wrapper, out string err)
        {
            err = null;
            if (wrapper == null) { err = "null"; return null; }
            Type wt = wrapper.GetType();

            try
            {
                Type js = T("JsonSerializer");
                if (js != null)
                {
                    object inst = null;
                    try { inst = Activator.CreateInstance(js); } catch { }
                    if (inst == null) inst = Resolve(T("IJsonSerializer"));
                    if (inst != null)
                    {
                        MethodInfo def = js.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "Serialize" && m.IsGenericMethodDefinition &&
                                                 m.GetParameters().Length == 1);
                        if (def != null)
                        {
                            try
                            {
                                string s = def.MakeGenericMethod(wt).Invoke(inst, new[] { wrapper }) as string;
                                if (!string.IsNullOrEmpty(s)) return s;
                            }
                            catch (Exception e) { err = "game_json:" + e.GetType().Name; }
                        }
                    }
                }
            }
            catch { }

            try
            {
                Type jc = T("JsonConvert");
                Il2CppSystem.Object ilObj = ToIl2CppObject(wrapper);
                if (jc != null && ilObj != null)
                {
                    foreach (MethodInfo m in jc.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "SerializeObject") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length != 1 || ps[0].ParameterType.Name != "Object") continue;
                        try
                        {
                            string s = m.Invoke(null, new object[] { ilObj }) as string;
                            if (!string.IsNullOrEmpty(s)) return s;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            if (err == null) err = "no_serializer";
            return null;
        }

        /// <summary>T-182 v3: deserialize a CurrentUserRoomData JSON into a NEW instance.</summary>
        public static object DeserializeCurrent(string json, out string err)
        {
            err = null;
            if (string.IsNullOrEmpty(json)) { err = "empty"; return null; }
            Type cur = T("CurrentUserRoomData");
            if (cur == null) { err = "type_missing"; return null; }

            try
            {
                Type js = T("JsonSerializer");
                if (js != null)
                {
                    object inst = null;
                    try { inst = Activator.CreateInstance(js); } catch { }
                    if (inst == null) inst = Resolve(T("IJsonSerializer"));
                    if (inst != null)
                    {
                        MethodInfo def = js.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition &&
                                                 m.GetParameters().Length == 1 &&
                                                 m.GetParameters()[0].ParameterType == typeof(string));
                        if (def != null)
                        {
                            try
                            {
                                object r = def.MakeGenericMethod(cur).Invoke(inst, new object[] { json });
                                if (r != null) return r;
                            }
                            catch (Exception e) { err = "game_json:" + e.GetType().Name; }
                        }
                    }
                }
            }
            catch { }

            try
            {
                Type jc = T("JsonConvert");
                if (jc != null)
                {
                    foreach (MethodInfo m in jc.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "DeserializeObject") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length != 2 || ps[0].ParameterType != typeof(string)) continue;
                        try
                        {
                            object arg = ps[1].ParameterType == typeof(Type) ? cur : (object)Il2CppType.From(cur);
                            object r = m.Invoke(null, new[] { json, arg });
                            if (r != null) return r;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            if (err == null) err = "no_serializer";
            return null;
        }

        /// <summary>T-182 v3: set CurrentUserRoomDataVariable.Value to an existing wrapper (no wrapping).</summary>
        public static bool RestoreCurrent(object wrapper, out string err)
        {
            err = null;
            if (wrapper == null) { err = "null"; return false; }
            try
            {
                if (!InRoomScene(out object sceneVars)) { err = "not_in_room_scene"; return false; }
                object variable = GetCurrentRoomDataVariable(sceneVars);
                if (variable == null) { err = "current_variable_missing"; return false; }
                if (SetProp(variable, "Value", wrapper)) return true;
                foreach (string mName in new[] { "Set", "set_Value" })
                {
                    foreach (MethodInfo m in variable.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != mName || m.GetParameters().Length != 1) continue;
                        try { m.Invoke(variable, new[] { wrapper }); return true; } catch { }
                    }
                }
                err = "set_value_failed";
                return false;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>T-182 v3: disable the inactivity auto-save view while guest is in the edit scene.</summary>
        private static bool _idleSaveOff;

        /// <summary>T-238-412-C26: read-only last applied idle-save flag.</summary>
        public static bool IdleSaveOff => _idleSaveOff;

        public static bool SetIdleSaveDisabled(bool off, bool log = true)
        {
            _idleSaveOff = off;
            try
            {
                Type t = T("SaveRoomWhenUserInactivityObjectView");
                if (t == null) { Log("idle_save type_missing"); return false; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                int n = 0;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    object comp = null;
                    try { comp = arr[i]; } catch { }
                    if (comp == null) continue;
                    try
                    {
                        object go = Prop(comp, "gameObject");
                        if (go != null)
                        {
                            MethodInfo sa = go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
                            if (sa != null) sa.Invoke(go, new object[] { !off });
                        }
                    }
                    catch { }
                    try { SetProp(comp, "enabled", !off); } catch { }
                    n++;
                }
                if (log) Log(off ? ("idle_save_off=1 count=" + n) : ("idle_save_on=1 count=" + n));
                return n > 0;
            }
            catch (Exception e)
            {
                Log("idle_save_fail err=" + e.GetType().Name);
                return false;
            }
        }

        /// <summary>T-238-412-C26: read-only current URD chain (no logs).</summary>
        public static bool TryReadCurrentUrdDiag(out string cls, out long ptr, out int items, out string via, out string err)
        {
            cls = "-";
            ptr = 0;
            items = -1;
            via = "-";
            err = null;
            try
            {
                object vars = ResolveVarsViaInstaller(out string reason);
                if (vars == null) { err = "vars:" + reason; return false; }
                object variable = GetCurrentRoomDataVariable(vars);
                if (variable == null) { err = "variable_missing"; return false; }
                object cur;
                if (!TryReadVariableValue(variable, T("CurrentUserRoomData"), out cur, out string vvia))
                {
                    err = "value_missing";
                    return false;
                }
                if (cur == null) { err = "null"; return false; }
                cls = RawClass(cur);
                ptr = PtrOf(cur);
                via = vvia;
                object urd = ReadMember(cur, "UserRoomData");
                object list = urd == null ? null : ReadMember(urd, "UserRoomItemPlacementDataList");
                items = list == null ? -1 : CountOf(list);
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        public static long PtrOf(object o)
        {
            try
            {
                var b = o as Il2CppObjectBase;
                return b == null ? 0 : b.Pointer.ToInt64();
            }
            catch { return 0; }
        }

        /// <summary>T-184: wrap a UserRoomDataV2 into a NEW CurrentUserRoomData instance.</summary>
        public static object MakeCurrentWrapper(object urd, out string err)
        {
            err = null;
            try
            {
                Type cur = T("CurrentUserRoomData");
                if (cur == null || urd == null) { err = "type_or_urd_missing"; return null; }
                return Activator.CreateInstance(cur, new object[] { urd });
            }
            catch (Exception e) { err = e.GetType().Name; return null; }
        }

        /// <summary>T-184: MoveRoomEditRequest via sequence consumer@0xC0, then button installer@0x30, then multi.</summary>
        public static bool PushMoveRoomEditMemory(out string via, out string err)
        {
            via = null;
            err = null;
            Type req = T("MoveRoomEditRequest");
            if (req == null) { err = "type_missing"; return false; }
            object request;
            try { request = Activator.CreateInstance(req); }
            catch (Exception e) { err = "ctor:" + e.GetType().Name; return false; }
            Type iface = PusherIface(req);

            try
            {
                object seq = ResolveSceneSequence(out string sqv);
                if (seq == null) Log("edit_push_consumer seq=missing via=" + (sqv ?? "-"));
                Type seqType = T("RoomSceneSequence");
                if (seq != null && seqType != null && iface != null)
                {
                    object consumer;
                    string fvia;
                    if (TryReadField(seq, seqType, "<MoveRoomEditRequestConsumer>k__BackingField", out consumer, out fvia))
                    {
                        Log("edit_push_consumer via=" + fvia);
                        string d;
                        if (TryPushTyped(consumer, req, request, iface, out d))
                        {
                            via = "consumer";
                            Log("edit_push=consumer detail=" + d);
                            return true;
                        }
                        Log("edit_push_consumer_fail detail=" + d + " rawclass=" + RawClass(consumer));
                    }
                    else Log("edit_push_consumer=missing");
                }
            }
            catch (Exception e) { Log("edit_push_consumer_err=" + e.GetType().Name); }

            try
            {
                Type bi = T("RoomEditButtonObjectInstaller");
                if (bi != null && iface != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bi));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        object inst = null;
                        try { inst = Retype(arr[i], bi); } catch { }
                        if (inst == null) continue;
                        object pusher;
                        string fvia;
                        if (!TryReadField(inst, bi, "_moveRoomEditRequestPusher", out pusher, out fvia)) continue;
                        string d;
                        if (TryPushTyped(pusher, req, request, iface, out d))
                        {
                            via = "button";
                            Log("edit_push=button detail=" + d);
                            return true;
                        }
                        Log("edit_push_button_fail detail=" + d + " rawclass=" + RawClass(pusher));
                    }
                    Log("edit_push_button=missing n=" + (arr == null ? 0 : arr.Length));
                }
            }
            catch (Exception e) { Log("edit_push_button_err=" + e.GetType().Name); }

            if (PushRequestMultiCore(req, "MoveRoomEditRequest", request, out string mvia, out err))
            {
                via = "multi:" + mvia;
                return true;
            }
            if (string.IsNullOrEmpty(err)) err = "edit_push_failed";
            return false;
        }

        private static object _seqResolveCache;
        private static IntPtr _seqResolvePtr = IntPtr.Zero;
        private static int _seqResolveFrame = -1;
        private static string _seqResolveVia;
        private static DateTime _seqLogAt = DateTime.MinValue;

        /// <summary>SP9-d21: one name-only path to RoomSceneSequence (field, scanned field, then DI).</summary>
        public static object ResolveSceneSequence(out string via)
        {
            via = null;
            try
            {
                Type it = T("RoomSceneInstaller");
                Type st = T("RoomSceneSequence");
                if (it == null)
                {
                    via = "no_type";
                    Log("seq_resolve ok=0 reason=installer_type");
                    return null;
                }
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(it));
                object inst = null;
                string act = ActiveSceneName();
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object cand = null;
                    try { cand = Retype(o, it); } catch { }
                    if (cand == null) continue;
                    inst = cand;
                    string sn = SceneNameOf(o) ?? "-";
                    if (!string.IsNullOrEmpty(act) && sn == act) break;
                }
                if (inst == null)
                {
                    via = "no_installer";
                    Log("seq_resolve ok=0 reason=no_installer total=" + (arr == null ? 0 : arr.Length));
                    return null;
                }

                IntPtr ip = IntPtr.Zero;
                try { ip = (IntPtr)PtrOf(inst); } catch { }
                int frame = UnityEngine.Time.frameCount;
                if (_seqResolveCache != null && ip != IntPtr.Zero &&
                    ip == _seqResolvePtr && frame == _seqResolveFrame)
                {
                    via = _seqResolveVia;
                    return _seqResolveCache;
                }

                object seq = null;
                // a) canonical field
                try
                {
                    string fvia0;
                    if (TryReadField(inst, it, "_sceneSequence", out object s0, out fvia0) &&
                        s0 != null)
                    {
                        seq = s0;
                        via = "field:_sceneSequence";
                    }
                }
                catch { seq = null; }

                // b) scan every instance field whose type name mentions RoomSceneSequence
                if (seq == null)
                {
                    var names = new List<string>();
                    FieldInfo[] fields = null;
                    try
                    {
                        fields = it.GetFields(BindingFlags.Public | BindingFlags.NonPublic |
                                              BindingFlags.Instance);
                    }
                    catch { }
                    for (int i = 0; fields != null && i < fields.Length; i++)
                    {
                        FieldInfo f = fields[i];
                        if (f == null || f.IsStatic) continue;
                        string ftn = "";
                        try { ftn = f.FieldType == null ? "" : (f.FieldType.Name ?? ""); } catch { }
                        if (ftn.IndexOf("RoomSceneSequence", StringComparison.Ordinal) < 0) continue;
                        names.Add(f.Name);
                        try
                        {
                            if (TryReadField(inst, it, f.Name, out object cv, out _) && cv != null)
                            {
                                seq = cv;
                                via = "field:" + f.Name;
                                Log("seq_field=" + f.Name);
                                break;
                            }
                        }
                        catch { }
                    }
                    if (seq == null && names.Count > 0)
                        Log("seq_scan_fields=" + string.Join(",", names.ToArray()));
                }

                // c) DI container
                if (seq == null && st != null)
                {
                    try { seq = Resolve(st); } catch { }
                    if (seq != null) via = "di";
                }

                if (seq == null)
                {
                    via = via ?? "none";
                    Log("seq_resolve ok=0 via=" + via);
                    return null;
                }

                // SP9-d24: field reads yield bare Il2Cpp shells; rebuild the real class first.
                string rawType = "-";
                try { rawType = seq.GetType().Name ?? "-"; } catch { }
                object real = null;
                try { real = Retype(seq, st); } catch { }
                string realType = "-";
                try { realType = real == null ? "-" : (real.GetType().Name ?? "-"); } catch { }
                if (real == null || realType != "RoomSceneSequence")
                {
                    Log("seq_retype ok=0 raw_type=" + rawType + " got=" + realType);
                    via = via ?? "none";
                    Log("seq_resolve ok=0 via=" + via + " retype=0");
                    return null;
                }
                Log("seq_retype ok=1 type=" + realType + " raw_type=" + rawType);
                seq = real;
                if (st != null) { try { seq = CastObject(seq, st) ?? seq; } catch { } }

                _seqResolveCache = seq;
                _seqResolvePtr = ip;
                _seqResolveFrame = frame;
                _seqResolveVia = via;
                if (DateTime.UtcNow >= _seqLogAt)
                {
                    _seqLogAt = DateTime.UtcNow.AddSeconds(2);
                    Log("seq_resolve ok=1 via=" + via);
                }
                return seq;
            }
            catch (Exception e)
            {
                via = "err:" + e.GetType().Name;
                Log("seq_resolve ok=0 err=" + e.GetType().Name);
                return null;
            }
        }

        /// <summary>T-184: RoomSceneInstaller._sceneSequence (read-only).</summary>
        /// <summary>FINAL6d: the sequence of the installer that owns the active room scene (same pick as installer_pick).</summary>
        public static object PickSequence(out string selLog)
        {
            object seq = ResolveSceneSequence(out string via);
            selLog = "pick_sequence via=" + (via ?? "-");
            return seq;
        }

        /// <summary>T-184: RoomSceneInstaller._sceneSequence (read-only).</summary>
        public static object FindSequence()
        {
            try
            {
                object picked = PickSequence(out string _);
                if (picked != null) return picked;
            }
            catch { }
            try
            {
                object seq2 = ResolveSceneSequence(out string v2);
                if (seq2 != null) return seq2;
                Log("seq_resolve ok=0 via=" + (v2 ?? "-"));
            }
            catch { }
            return null;
        }

        /// <summary>T-187: resolve the MoveRoomEdit pusher once (consumer@0xC0 → button@0x30 → DI).</summary>
        public static object ResolveMoveEditPusher(out string via)
        {
            via = null;
            try
            {
                object seq = FindSequence();
                Type seqType = T("RoomSceneSequence");
                if (seq != null && seqType != null)
                {
                    object consumer;
                    string fvia;
                    if (TryReadField(seq, seqType, "<MoveRoomEditRequestConsumer>k__BackingField", out consumer, out fvia))
                    {
                        via = "consumer";
                        return consumer;
                    }
                }

                Type bi = T("RoomEditButtonObjectInstaller");
                if (bi != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bi));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        object inst = null;
                        try { inst = Retype(arr[i], bi); } catch { }
                        if (inst == null) continue;
                        object pusher;
                        string fvia;
                        if (TryReadField(inst, bi, "_moveRoomEditRequestPusher", out pusher, out fvia))
                        {
                            via = "button";
                            return pusher;
                        }
                    }
                }

                Type iface = PusherIface(T("MoveRoomEditRequest"));
                if (iface != null)
                {
                    object p = Resolve(iface);
                    if (p != null) { via = "di"; return p; }
                }
            }
            catch (Exception e) { Log("edit_pusher_resolve_fail err=" + e.GetType().Name); }
            via = via ?? "none";
            return null;
        }

        /// <summary>T-187: one PushRequest(default); safe to call every 100ms.</summary>
        public static bool PushMoveEditOnce(object pusher, out string detail)
        {
            detail = null;
            try
            {
                Type req = T("MoveRoomEditRequest");
                Type iface = PusherIface(req);
                if (req == null || iface == null || pusher == null) { detail = "missing"; return false; }
                object request = Activator.CreateInstance(req);
                return TryPushTyped(pusher, req, request, iface, out detail);
            }
            catch (Exception e) { detail = e.GetType().Name; return false; }
        }

        /// <summary>T-187: read the sequence's loader/onClose/channel/canvas/setter and report which are null.</summary>
        public static string DumpEditNulls()
        {
            string nullAt = "none";
            try
            {
                object seq = FindSequence();
                Type st = T("RoomSceneSequence");
                if (seq == null || st == null) return "sequence";
                Il2CppSystem.Object ilObj = ToIl2CppObject(seq);
                if (ilObj == null) return "sequence_obj";

                Il2CppSystem.Type ilType = Il2CppType.From(st);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppReferenceArray<Il2CppSystem.Reflection.FieldInfo> fs = ilType.GetFields(bf);

                List<string> nulls = new List<string>();
                for (int i = 0; fs != null && i < fs.Length; i++)
                {
                    Il2CppSystem.Reflection.FieldInfo f = fs[i];
                    if (f == null || f.Name == null) continue;
                    string n = f.Name.ToLowerInvariant();
                    string token = null;
                    if (n.Contains("editsceneloader") || n.Contains("roomeditsceneloader")) token = "loader";
                    else if (n.Contains("close")) token = "onClose";
                    else if (n.Contains("channel")) token = "channel";
                    else if (n.Contains("canvas")) token = "canvas";
                    else if (n.Contains("editsceneactive") && n.Contains("setter")) token = "setter";
                    if (token == null) continue;

                    Il2CppSystem.Object v = null;
                    try { v = f.GetValue(ilObj); } catch { }
                    if (v == null || v.Pointer == IntPtr.Zero)
                    {
                        if (!nulls.Contains(token)) nulls.Add(token);
                    }
                }
                if (nulls.Count > 0) nullAt = string.Join("|", nulls);
            }
            catch (Exception e) { nullAt = "check_fail:" + e.GetType().Name; }
            return nullAt;
        }

        /// <summary>T-188: read RequestHandler&lt;T&gt;._isWaitingRequest / _requestValue via Il2Cpp fields.</summary>
        public static int ReadWaitFlag(object consumer, Type reqType, out string detail)
        {
            detail = null;
            try
            {
                if (consumer == null || reqType == null) { detail = "null"; return -1; }
                Type open = T("RequestHandler`1");
                Type rh = open == null ? null : open.MakeGenericType(reqType);
                object typed = rh == null ? consumer : (TryCastTo(consumer, rh) ?? consumer);
                Type t = rh ?? consumer.GetType();

                object v;
                string fvia;
                bool ok = TryReadField(typed, t, "_isWaitingRequest", out v, out fvia);
                int flag = ok ? ToBoolInt(v) : -1;

                object rv = null;
                string rvia;
                bool hasReq = TryReadField(typed, t, "_requestValue", out rv, out rvia);
                string reqState = !hasReq ? "unread" : (rv == null ? "null" : "obj");
                detail = "flag_read=" + (ok ? 1 : 0) + " via=" + (fvia ?? "-") +
                         " req=" + reqState + " req_via=" + (rvia ?? "-");
                return flag;
            }
            catch (Exception e)
            {
                detail = "err=" + e.GetType().Name;
                return -1;
            }
        }

        /// <summary>T-188: compare the sequence consumer instance with the pusher we actually call.</summary>
        public static bool SameConsumerInstance(object pusher, Type reqType, out string detail)
        {
            detail = null;
            try
            {
                object seq = FindSequence();
                Type seqType = T("RoomSceneSequence");
                if (seq == null || seqType == null) { detail = "sequence_missing"; return false; }
                object consumer;
                string fvia;
                if (!TryReadField(seq, seqType, "<MoveRoomEditRequestConsumer>k__BackingField", out consumer, out fvia))
                { detail = "consumer_missing"; return false; }

                var a = pusher as Il2CppObjectBase;
                var b = consumer as Il2CppObjectBase;
                bool same = a != null && b != null && a.Pointer == b.Pointer;
                detail = "same=" + (same ? 1 : 0) + " field_via=" + fvia +
                         " push_ptr=" + (a == null ? "0" : "1") +
                         " seq_ptr=" + (b == null ? "0" : "1");
                return same;
            }
            catch (Exception e) { detail = "err=" + e.GetType().Name; return false; }
        }

        /// <summary>T-188: read IRoomEditSceneLoader off the sequence and report its LoadRoomEditSceneAsync signature.</summary>
        public static string ProbeEditLoader()
        {
            try
            {
                object seq = FindSequence();
                Type seqType = T("RoomSceneSequence");
                if (seq == null || seqType == null) return "sequence_missing";

                Il2CppSystem.Object ilObj = ToIl2CppObject(seq);
                if (ilObj == null) return "sequence_obj";

                Il2CppSystem.Type ilType = Il2CppType.From(seqType);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppReferenceArray<Il2CppSystem.Reflection.FieldInfo> fs = ilType.GetFields(bf);

                object loader = null;
                string fname = null;
                for (int i = 0; fs != null && i < fs.Length; i++)
                {
                    var f = fs[i];
                    if (f == null || f.Name == null) continue;
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("editsceneloader") || n.Contains("roomeditsceneloader"))
                    {
                        var v = f.GetValue(ilObj);
                        if (v != null && v.Pointer != IntPtr.Zero) { loader = v; fname = f.Name; }
                        break;
                    }
                }
                if (loader == null) return "loader=missing";

                try
                {
                    Type lt0 = T("IRoomEditSceneLoader");
                    if (lt0 != null) loader = TryCastTo(loader, lt0) ?? loader;
                }
                catch { }

                string sig = "sig=unknown";
                try
                {
                    Type lt = loader.GetType();
                    MethodInfo m = null;
                    foreach (MethodInfo x in lt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x.Name.IndexOf("LoadRoomEditSceneAsync", StringComparison.Ordinal) >= 0) { m = x; break; }
                    }
                    if (m != null)
                    {
                        ParameterInfo[] ps = m.GetParameters();
                        sig = "method=" + m.Name + " params=" + ps.Length + " ret=" + m.ReturnType.Name;
                    }
                    else sig = "method=missing";
                }
                catch (Exception e) { sig = "sig_err=" + e.GetType().Name; }

                return "loader=ok field=" + fname + " " + sig;
            }
            catch (Exception e) { return "loader_probe_err=" + e.GetType().Name; }
        }

        /// <summary>T-186b: pointer of the native save button (SaveRoomButtonObjectView._saveRoomButton._button).</summary>
        public static IntPtr FindRoomEditSaveButton()
        {
            try
            {
                Type vt = T("SaveRoomButtonObjectView");
                Type bt = T("CommonButtonBehaviour");
                if (vt == null || bt == null) return IntPtr.Zero;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(vt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    object view = null;
                    try { view = Retype(arr[i], vt); } catch { }
                    if (view == null) continue;
                    object btn;
                    string v1;
                    if (!TryReadField(view, vt, "_saveRoomButton", out btn, out v1)) continue;
                    object button;
                    string v2;
                    if (!TryReadField(btn, bt, "_button", out button, out v2)) continue;
                    var ob = button as Il2CppObjectBase;
                    if (ob != null && ob.Pointer != IntPtr.Zero) return ob.Pointer;
                }
            }
            catch (Exception e) { Log("save_button_find_fail err=" + e.GetType().Name); }
            return IntPtr.Zero;
        }

        /// <summary>T-197: edit scene has its own CurrentUserRoomData setter/reader on RoomEditSceneInstaller.</summary>
        public static bool ReinjectEditScene(object friend, out int beforeItems, out int afterItems,
                                             out string via, out string err)
        {
            beforeItems = -1;
            afterItems = -1;
            via = null;
            err = null;
            if (friend == null) { err = "friend_null"; return false; }
            try
            {
                Type it = T("RoomEditSceneInstaller");
                if (it == null) { err = "installer_type_missing"; return false; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(it));
                int n = arr == null ? 0 : arr.Length;
                if (n == 0) { err = "installer_n=0"; return false; }

                Type curType = T("CurrentUserRoomData");
                Type open = T("IVariableSetter`1");
                Type setterIface = open == null || curType == null ? null : open.MakeGenericType(curType);

                for (int i = 0; i < n; i++)
                {
                    object inst = null;
                    try { inst = Retype(arr[i], it); } catch { }
                    if (inst == null) continue;

                    object reader;
                    string rvia;
                    if (TryReadField(inst, it, "_currentUserRoomDataReader", out reader, out rvia))
                    {
                        object cur = null;
                        try
                        {
                            object typed = curType == null ? reader : (TryCastTo(reader, T("IVariableReader`1")?.MakeGenericType(curType)) ?? reader);
                            MethodInfo read = typed.GetType().GetMethod("Read",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                null, Type.EmptyTypes, null);
                            if (read != null) cur = read.Invoke(typed, null);
                        }
                        catch { }
                        beforeItems = CurrentItems(cur);
                    }

                    object setter;
                    string fvia;
                    if (!TryReadField(inst, it, "_currentUserRoomDataSetter", out setter, out fvia))
                    {
                        err = "setter_missing";
                        continue;
                    }
                    object typedSetter = setterIface == null ? setter : (TryCastTo(setter, setterIface) ?? setter);
                    if (!SetVariableValue(typedSetter, friend)) { err = "set_fail"; continue; }

                    via = "edit_installer";
                    Log("reinject_via=edit_installer");

                    object reader2;
                    string rvia2;
                    if (TryReadField(inst, it, "_currentUserRoomDataReader", out reader2, out rvia2))
                    {
                        object cur2 = null;
                        try
                        {
                            object typed = curType == null ? reader2 : (TryCastTo(reader2, T("IVariableReader`1")?.MakeGenericType(curType)) ?? reader2);
                            MethodInfo read = typed.GetType().GetMethod("Read",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                null, Type.EmptyTypes, null);
                            if (read != null) cur2 = read.Invoke(typed, null);
                        }
                        catch { }
                        afterItems = CurrentItems(cur2);
                        Log("edit_ud id=" + CurrentId(cur2) + " items=" + afterItems + " name=-");
                        Log("edit_set via=installer items=" + afterItems);
                    }
                    return true;
                }
            }
            catch (Exception e) { err = e.GetType().Name; }
            return false;
        }

        public static int CurrentItems(object current)
        {
            try
            {
                object urd = ReadMember(current, "UserRoomData");
                object list = ReadMember(urd, "UserRoomItemPlacementDataList");
                if (list != null) return CountOf(list);
            }
            catch { }
            return -1;
        }

        /// <summary>T-198: read true item list from UserRoomDataV2.&lt;UserRoomItemPlacementDataList&gt;@0x18.</summary>
        public static int EditUdItems(object current, out string typeName, out bool hasList)
        {
            typeName = "-";
            hasList = false;
            try
            {
                object urd = ReadMember(current, "UserRoomData");
                if (urd == null) return -1;
                Type ut = T("UserRoomDataV2");
                if (ut != null) typeName = ut.Name;

                object list;
                string via;
                if (!TryReadField(urd, ut, "<UserRoomItemPlacementDataList>k__BackingField", out list, out via))
                    list = ReadMember(urd, "UserRoomItemPlacementDataList");
                if (list == null) return -1;
                hasList = true;
                return CountOf(list);
            }
            catch { }
            return -1;
        }

        /// <summary>T-213: native RestoreAsync(list,list,CT,false) via il2cpp_runtime_invoke.</summary>
        private static unsafe bool RestoreEditItemsNative(object restorer, object placements, object customs, out string detail)
        {
            detail = null;
            IntPtr ct = IntPtr.Zero;
            try
            {
                var r = restorer as Il2CppObjectBase;
                var p = placements as Il2CppObjectBase;
                var c = customs as Il2CppObjectBase;
                if (r == null || p == null || r.Pointer == IntPtr.Zero) { detail = "native_ptr"; return false; }

                IntPtr obj = r.Pointer;
                IntPtr cls = IL2CPP.il2cpp_object_get_class(obj);
                IntPtr m = IL2CPP.il2cpp_class_get_method_from_name(cls, "RestoreAsync", 4);
                if (m == IntPtr.Zero)
                    m = IL2CPP.il2cpp_class_get_method_from_name(cls,
                        "Project_HomeScene_RoomScene_IRoomItemObjectRestorer_RestoreAsync", 4);
                if (m == IntPtr.Zero) { detail = "native_method_missing"; return false; }

                ct = Marshal.AllocHGlobal(64);
                for (int i = 0; i < 64; i++) Marshal.WriteByte(ct, i, 0);

                IntPtr v0 = p.Pointer;
                IntPtr v1 = c == null ? IntPtr.Zero : c.Pointer;
                byte b = 0;
                IntPtr* args = stackalloc IntPtr[4];
                args[0] = (IntPtr)(&v0);
                args[1] = (IntPtr)(&v1);
                args[2] = ct;
                args[3] = (IntPtr)(&b);

                IntPtr exc = IntPtr.Zero;
                IL2CPP.il2cpp_runtime_invoke(m, obj, (void**)args, ref exc);
                if (exc != IntPtr.Zero)
                {
                    IntPtr ec = IL2CPP.il2cpp_object_get_class(exc);
                    string en = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(ec));
                    detail = "native_exception=" + (en ?? "?");
                    Log("restore_native exception=" + detail);
                    return false;
                }
                detail = "restore_native=ok";
                Log("restore_native=ok");
                return true;
            }
            catch (Exception e) { detail = "native_err=" + e.GetType().Name; return false; }
            finally { if (ct != IntPtr.Zero) Marshal.FreeHGlobal(ct); }
        }

        private static bool ConfigNone(string reason, out string detail)
        {
            detail = reason;
            Log("restore_src=config_none reason=" + reason);
            return false;
        }

        /// <summary>SP9-d16: RestoreAsync from an explicit URD (rollback rebuild, lists deep-copied).</summary>
        /// <summary>SP9-d114: call RestoreAsync on an already-resolved restorer instance (no internal Resolve).</summary>
        public static bool RestoreWithInstance(object restorer, object urd, object single, out string detail, out object uniTask)
        {
            detail = null;
            uniTask = null;
            try
            {
                if (restorer == null) { detail = "restorer_null"; return false; }
                Type pListType = Il2CppListOf(T("UserRoomItemPlacementData"));
                Type cListType = Il2CppListOf(T("UserCustomRoomItemData"));
                object placements = null, customs = null;
                if (single != null && pListType != null)
                {
                    try
                    {
                        placements = Activator.CreateInstance(pListType);
                        if (placements != null)
                        {
                            var am = placements.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (am != null) am.Invoke(placements, new[] { single });
                        }
                    }
                    catch { placements = null; }
                }
                if (placements == null)
                {
                    if (urd == null) { detail = "urd_null"; return false; }
                    string[] pf = { "<UserRoomItemPlacementDataList>k__BackingField", "UserRoomItemPlacementDataList" };
                    for (int i = 0; i < pf.Length && placements == null; i++) { try { placements = Prop(urd, pf[i]); } catch { } }
                    if (placements == null) { detail = "placements_null"; return false; }
                    try { if (pListType != null) placements = CastObject(placements, pListType); } catch { }
                    placements = CloneList(placements, pListType, out _);
                }
                if (cListType != null)
                {
                    try { customs = Activator.CreateInstance(cListType); } catch { }
                }
                if (customs == null && urd != null)
                {
                    string[] cf = { "<UserCustomRoomItemDataList>k__BackingField", "UserCustomRoomItemDataList" };
                    for (int i = 0; i < cf.Length && customs == null; i++) { try { customs = Prop(urd, cf[i]); } catch { } }
                    try { if (cListType != null && customs != null) customs = CastObject(customs, cListType); } catch { }
                    customs = CloneList(customs, cListType, out _);
                }
                int pCount = CountOf(placements);
                int cCount = CountOf(customs);
                MethodInfo m = null;
                foreach (MethodInfo x in restorer.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (x.Name.IndexOf("RestoreAsync", StringComparison.Ordinal) < 0) continue;
                    if (x.GetParameters().Length == 4) { m = x; break; }
                }
                if (m == null)
                {
                    detail = "method_missing";
                    Log("restorer_call via=instance p=" + pCount + " c=" + cCount + " ok=0 detail=" + detail);
                    return false;
                }
                ParameterInfo[] ps = m.GetParameters();
                object ct = null;
                try { ct = Activator.CreateInstance(ps[2].ParameterType); } catch { }
                if (ct == null) { detail = "ct_fail"; Log("restorer_call via=instance p=" + pCount + " c=" + cCount + " ok=0 detail=ct_fail"); return false; }
                try
                {
                    uniTask = m.Invoke(restorer, new[] { placements, customs, ct, (object)false });
                    detail = "p=" + pCount + " c=" + cCount;
                    if (pCount == 1) Log("restorer_call via=instance p=1 c=" + cCount + " ok=1 detail=" + detail);
                    else Log("restorer_call via=instance p=" + pCount + " c=" + cCount + " ok=1 detail=" + detail);
                    return true;
                }
                catch (Exception ex)
                {
                    detail = ex.GetType().Name;
                    Log("restorer_call via=instance p=" + pCount + " c=" + cCount + " ok=0 detail=" + detail);
                    return false;
                }
            }
            catch (Exception e) { detail = e.GetType().Name; return false; }
        }

        public static bool RestoreItemsFromUrd(object urd, out string detail, out object uniTask)
        {
            detail = null;
            uniTask = null;
            try
            {
                if (urd == null) { detail = "urd_null"; return false; }
                object placements = null, customs = null;
                string[] pf = { "<UserRoomItemPlacementDataList>k__BackingField",
                                "UserRoomItemPlacementDataList" };
                string[] cf = { "<UserCustomRoomItemDataList>k__BackingField",
                                "UserCustomRoomItemDataList" };
                for (int i = 0; i < pf.Length && placements == null; i++)
                {
                    try { placements = Prop(urd, pf[i]); } catch { }
                }
                for (int i = 0; i < cf.Length && customs == null; i++)
                {
                    try { customs = Prop(urd, cf[i]); } catch { }
                }
                if (placements == null) { detail = "placements_null"; return false; }

                Type pListType = Il2CppListOf(T("UserRoomItemPlacementData"));
                Type cListType = Il2CppListOf(T("UserCustomRoomItemData"));
                try
                {
                    if (pListType != null) placements = CastObject(placements, pListType);
                    if (cListType != null && customs != null) customs = CastObject(customs, cListType);
                }
                catch { }
                int pCount = CountOf(placements);
                int cCount = NormalizeList(ref customs, cListType, "customs_rebuild");
                Log("restore_rebuild_src p=" + pCount + " c=" + cCount);
                if (pCount <= 0) { detail = "empty_placements"; return false; }

                placements = CloneList(placements, pListType, out int pCopy);
                customs = CloneList(customs, cListType, out int cCopy);

                Type rt = T("IRoomItemObjectRestorer") ?? T("RoomItemObjectRestorer");
                if (rt == null) { detail = "restorer_type_missing"; return false; }
                object restorer = null;
                try { restorer = Resolve(rt); } catch { }
                if (restorer == null) { try { restorer = Resolve(T("RoomItemObjectRestorer")); } catch { } }
                if (restorer == null) { detail = "restorer_resolve_null"; return false; }
                restorer = TryCastTo(restorer, rt) ?? restorer;

                MethodInfo m = null;
                foreach (MethodInfo x in restorer.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (x.Name.IndexOf("RestoreAsync", StringComparison.Ordinal) < 0) continue;
                    if (x.GetParameters().Length == 4) { m = x; break; }
                }
                if (m == null) { detail = "method_missing"; return false; }

                ParameterInfo[] ps = m.GetParameters();
                object ct = null;
                try { ct = Activator.CreateInstance(ps[2].ParameterType); } catch { }
                if (ct == null) { detail = "ct_fail"; return false; }

                try
                {
                    uniTask = m.Invoke(restorer, new[] { placements, customs, ct, (object)false });
                    detail = "p=" + pCopy + " c=" + cCopy;
                    Log("restore_rebuild_call ok p=" + pCopy + " c=" + cCopy);
                    return true;
                }
                catch (Exception e)
                {
                    detail = "managed_fail_" + (e.InnerException ?? e).GetType().Name;
                    Log("restore_rebuild_call fail=" + detail);
                    return false;
                }
            }
            catch (Exception e) { detail = "err_" + e.GetType().Name; return false; }
        }

        /// <summary>SP9-d16: delete every currently placed room item via IPlacedRoomItemDeleter.</summary>
        public static int DeletePlacedItems(out string via, out string err)
        {
            via = "none";
            err = null;
            int del = 0;
            try
            {
                var ids = new List<object>();
                Type ht = T("RoomItemObjectHandler");
                if (ht != null)
                {
                    var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                        Il2CppInterop.Runtime.Il2CppType.From(ht));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        UnityEngine.Object o = null;
                        try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        object data = Prop(o, "UserRoomItemPlacementData");
                        if (data == null) continue;
                        object pid = Prop(data, "RoomItemPlacementId");
                        object idv = pid == null ? null : Prop(pid, "Id");
                        if (idv != null) ids.Add(idv);
                    }
                }

                object deleter = null;
                Type concrete = T("PlacedRoomItemDeleter");
                Type iface = T("IPlacedRoomItemDeleter");
                if (concrete != null)
                {
                    try { deleter = Resolve(concrete); } catch { }
                    if (deleter != null) via = "concrete";
                }
                if (deleter == null && iface != null)
                {
                    try { deleter = Resolve(iface); } catch { }
                    if (deleter != null) via = "iface";
                }
                if (deleter == null)
                {
                    err = "deleter_missing";
                    Log("delete_items via=none del=0 ids=" + ids.Count + " err=" + err);
                    return 0;
                }
                if (iface != null) { try { deleter = TryCastTo(deleter, iface) ?? deleter; } catch { } }

                MethodInfo all = null, one = null;
                foreach (MethodInfo m in deleter.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "DeleteAll" && all == null) all = m;
                    else if (m.Name == "Delete" && one == null) one = m;
                }

                if (all != null)
                {
                    ParameterInfo[] ps = all.GetParameters();
                    try
                    {
                        if (ps.Length == 0)
                        {
                            all.Invoke(deleter, new object[0]);
                            del = ids.Count;
                        }
                        else if (ps.Length == 3)
                        {
                            object a0 = ids;
                            Type l0 = ps[0].ParameterType;
                            if (l0 != null && l0.IsGenericType)
                            {
                                object typed = BuildTypedList(l0, l0.GetGenericArguments()[0], ids, out _);
                                if (typed != null) a0 = typed;
                            }
                            object a1 = null;
                            try { a1 = Activator.CreateInstance(ps[1].ParameterType); } catch { }
                            all.Invoke(deleter, new[] { a0, a1, (object)false });
                            del = ids.Count;
                        }
                    }
                    catch (Exception e) { err = (e.InnerException ?? e).GetType().Name; }
                }
                if (del == 0 && one != null && one.GetParameters().Length == 1)
                {
                    for (int i = 0; i < ids.Count; i++)
                    {
                        try { one.Invoke(deleter, new[] { ids[i] }); del++; }
                        catch { }
                    }
                }
                int left = -1;
                try { left = CountHandlersInScene(ActiveSceneName()); } catch { }
                Log("delete_items via=" + via + " del=" + del + " ids=" + ids.Count +
                    " left=" + left + " err=" + (err ?? "-"));
            }
            catch (Exception e) { err = e.GetType().Name; }
            return del;
        }

        /// <summary>T-238-412-C31: restore source = ConfigHook.LastConfig.RoomData (cache first, resolve fallback).</summary>
        public static bool TryGetConfigPlacements(out object placements, out object customs, out string detail)
        {
            placements = null;
            customs = null;
            detail = null;
            try
            {
                Type ct = T("RoomSceneConfig");
                if (ct == null) return ConfigNone("config_type_missing", out detail);

                object cfg = ConfigHook.LastConfig;
                string csrc = "cache";
                if (cfg == null)
                {
                    csrc = "resolve";
                    cfg = Resolve(ct);
                }
                if (cfg == null) return ConfigNone("config_null", out detail);
                Log("config_src=" + csrc);

                object rd = ReadFieldIl2CppOnly(cfg, ct, "<RoomData>k__BackingField");
                if (rd == null) rd = ReadFieldIl2CppOnly(cfg, ct, "RoomData");
                if (rd == null) return ConfigNone("roomdata_null", out detail);
                Type ut = T("UserRoomDataV2");
                if (ut == null) return ConfigNone("urd_type_missing", out detail);

                placements = ReadFieldIl2CppOnly(rd, ut, "<UserRoomItemPlacementDataList>k__BackingField");
                customs = ReadFieldIl2CppOnly(rd, ut, "<UserCustomRoomItemDataList>k__BackingField");
                if (placements == null) return ConfigNone("placements_null", out detail);

                Type pType = Il2CppListOf(T("UserRoomItemPlacementData"));
                Type cType = Il2CppListOf(T("UserCustomRoomItemData"));
                try
                {
                    if (pType != null) placements = CastObject(placements, pType);
                    if (cType != null && customs != null) customs = CastObject(customs, cType);
                }
                catch { }

                int p = CountOf(placements);
                // C44: a failed cast leaves an Il2CppSystem.Object shell (Count=-1), not null.
                int c = NormalizeList(ref customs, cType, "customs_config");
                if (p < 0)
                {
                    string pclass = "-";
                    string pptr = "-";
                    string propCount = "-";
                    try { pclass = RawClass(placements); } catch { }
                    try { pptr = "0x" + PtrOf(placements).ToString("x"); } catch { }
                    try
                    {
                        object pv = Prop(placements, "Count");
                        propCount = pv == null ? "null" : pv.ToString();
                    }
                    catch { propCount = "err"; }
                    Log("config_count_bad pclass=" + pclass + " pptr=" + pptr + " propCount=" + propCount);
                    try
                    {
                        if (pType != null) placements = CastObject(placements, pType);
                        p = CountOf(placements);
                    }
                    catch { }
                }
                if (p < 0) return ConfigNone("count_fail", out detail);

                detail = "p=" + p + " c=" + c;
                Log("restore_src=config p=" + p + " c=" + c);
                return true;
            }
            catch (Exception e) { return ConfigNone(e.GetType().Name, out detail); }
        }

        public static bool RestoreEditItems(object friend, out string detail)
        {
            return RestoreEditItems(friend, out detail, out _);
        }

        /// <summary>T-238-412-C44: hand back the UniTask returned by RestoreAsync. A faulted task must be
        /// observed (status poll) or it resurfaces as UnobservedTaskException on the next GC.
        /// Reading the status is non-blocking; only a Faulted task is unpacked.</summary>
        public static bool RestoreEditItems(object friend, out string detail, out object uniTask)
        {
            detail = null;
            uniTask = null;
            try
            {
                object placements = null;
                object customs = null;
                string cdet;
                if (!TryGetConfigPlacements(out placements, out customs, out cdet))
                {
                    detail = "empty_placements";
                    Log("restore_skip=config_none detail=" + (cdet ?? "-"));
                    return false;
                }

                // T-219/C44: field reads yield Il2CppSystem.Object shells; cast to exact List<T>.
                Type pListType = null, cListType = null;
                try
                {
                    pListType = Il2CppListOf(T("UserRoomItemPlacementData"));
                    cListType = Il2CppListOf(T("UserCustomRoomItemData"));
                    if (pListType != null) placements = CastObject(placements, pListType);
                    if (cListType != null && customs != null) customs = CastObject(customs, cListType);
                    Log("list_cast p=" + ClassName(placements) + " c=" + ClassName(customs));
                }
                catch (Exception e) { Log("list_cast_fail err=" + e.GetType().Name); }

                int pCount = CountOf(placements);
                int cCount = NormalizeList(ref customs, cListType, "customs_restore");
                Log("restore_list p=" + pCount + " c=" + cCount +
                    " pc=" + ClassName(placements) + " cc=" + ClassName(customs));
                if (pCount <= 0) { detail = "empty_placements"; return false; }

                // C49: hand RestoreAsync private copies (it enumerates while the scene mutates).
                placements = CloneList(placements, pListType, out int pCopy);
                customs = CloneList(customs, cListType, out int cCopy);
                Log("restore_copy p=" + pCopy + " c=" + cCopy);

                Type rt = T("IRoomItemObjectRestorer") ?? T("RoomItemObjectRestorer");
                if (rt == null) { detail = "restorer_type_missing"; return false; }
                object restorer = Resolve(rt);
                if (restorer == null)
                {
                    object r2 = Resolve(T("RoomItemObjectRestorer"));
                    if (r2 != null) { restorer = r2; rt = T("RoomItemObjectRestorer") ?? rt; }
                }
                if (restorer == null) { detail = "restorer_resolve_null"; return false; }

                // T-213: resolve returns an Il2CppSystem.Object shell; cast before method lookup.
                restorer = TryCastTo(restorer, rt) ?? restorer;
                Log("restorer_type=" + RawClass(restorer) + " declared=" + rt.Name);

                MethodInfo m = null;
                foreach (MethodInfo x in restorer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (x.Name.IndexOf("RestoreAsync", StringComparison.Ordinal) < 0) continue;
                    if (x.GetParameters().Length == 4) { m = x; break; }
                }
                if (m == null)
                {
                    foreach (MethodInfo x in restorer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x.Name.IndexOf("RestoreAsync", StringComparison.Ordinal) >= 0)
                        { m = x; break; }
                    }
                }
                if (m == null)
                {
                    detail = "method_missing native=skipped type=" + RawClass(restorer);
                    return false;
                }

                ParameterInfo[] ps = m.GetParameters();
                object ct = null;
                try { ct = Activator.CreateInstance(ps[2].ParameterType); } catch { }
                if (ct == null) { detail = "ct_fail"; return false; }

                try
                {
                    object ut = m.Invoke(restorer, new[] { placements, customs, ct, (object)false });
                    uniTask = ut;
                    detail = "restore_call=ok placements=" + CountOf(placements) +
                             " customs=" + CountOf(customs) +
                             " ut=" + (ut == null ? "null" : ClassName(ut));
                    if (ut == null) Log("restore_ut=null");
                    return true;
                }
                catch (Exception e)
                {
                    Exception ie = e.InnerException ?? e;
                    Log("restore_managed_fail err=" + ie.GetType().Name + ":" + ie.Message);
                    detail = "managed_fail native=skipped err=" + ie.GetType().Name;
                    return false;
                }
            }
            catch (Exception e) { detail = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name; return false; }
        }

        /// <summary>T-198: probe which scene owns the existing RoomItemObjectHandlers.</summary>
        public static string ProbeHandlerScenes(out int roomScene, out int editScene)
        {
            roomScene = 0;
            editScene = 0;
            try
            {
                Type ht = T("RoomItemObjectHandler");
                if (ht == null) return "handler_type_missing";
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ht));
                int n = arr == null ? 0 : arr.Length;
                var sb = new System.Text.StringBuilder("n=" + n);
                int shown = 0;
                for (int i = 0; i < n; i++)
                {
                    object h = null;
                    try { h = arr[i]; } catch { }
                    if (h == null) continue;
                    string scene = "-";
                    try
                    {
                        object go = Prop(h, "gameObject");
                        object sc = go == null ? null : Prop(go, "scene");
                        object nm = sc == null ? null : Prop(sc, "name");
                        if (nm != null) scene = nm.ToString();
                    }
                    catch { }
                    if (scene == "S_RoomScene") roomScene++;
                    else if (scene == "S_RoomEditScene") editScene++;
                    if (shown < 3) { sb.Append(" h").Append(shown + 1).Append('=').Append(scene); shown++; }
                }
                sb.Append(" room=").Append(roomScene).Append(" edit=").Append(editScene);
                return sb.ToString();
            }
            catch (Exception e) { return "probe_err=" + e.GetType().Name; }
        }

        /// <summary>T-198: hide handlers that belong to the room scene before rebuilding in edit scene.</summary>
        public static int HideRoomSceneHandlers()
        {
            int n = 0;
            try
            {
                Type ht = T("RoomItemObjectHandler");
                if (ht == null) return 0;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ht));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    object h = null;
                    try { h = arr[i]; } catch { }
                    if (h == null) continue;
                    string scene = "-";
                    try
                    {
                        object go = Prop(h, "gameObject");
                        object sc = go == null ? null : Prop(go, "scene");
                        object nm = sc == null ? null : Prop(sc, "name");
                        if (nm != null) scene = nm.ToString();
                    }
                    catch { }
                    if (scene != "S_RoomScene") continue;
                    try
                    {
                        object go = Prop(h, "gameObject");
                        if (go != null)
                        {
                            MethodInfo sa = go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
                            if (sa != null) { sa.Invoke(go, new object[] { false }); n++; }
                        }
                    }
                    catch { }
                }
                if (n > 0) Log("handlers_off room_scene=" + n);
            }
            catch { }
            return n;
        }

        private static object _resetTcs;

        /// <summary>T-238-412-C20: il2cpp-only field read; never falls back to AccessTools (no Harmony warning).</summary>
        public static object ReadFieldIl2CppOnly(object inst, Type declaredType, string fieldName)
        {
            try
            {
                if (inst == null || declaredType == null || string.IsNullOrEmpty(fieldName)) return null;
                Il2CppSystem.Object ilObj = ToIl2CppObject(inst);
                if (ilObj == null) return null;
                Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                if (ilType == null) return null;
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppSystem.Reflection.FieldInfo f = ilType.GetField(fieldName, bf);
                if (f == null) return null;
                Il2CppSystem.Object v = f.GetValue(ilObj);
                if (v == null || v.Pointer == IntPtr.Zero) return null;
                return v;
            }
            catch { return null; }
        }

        /// <summary>T-238-412-C20: RoomEditSceneInstaller._sequence@0x260 → RoomEditSceneSequence.&lt;OnCloseTask&gt;@0x28 → UniTaskCompletionSource.intStatus@0x40.</summary>
        public static bool TryGetEditCloseState(out int status, out string detail)
        {
            status = -1;
            detail = null;
            try
            {
                Type st = T("RoomEditSceneSequence");
                if (st == null) { detail = "sequence_type_missing"; return false; }
                Type it = T("RoomEditSceneInstaller");
                if (it == null) { detail = "installer_type_missing"; return false; }

                object seq = null;
                int scanned = 0;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(it));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var uo = arr[i] as UnityEngine.Object;
                    if (uo == null) continue;
                    scanned++;
                    object inst = Retype(uo, it);
                    if (inst == null) continue;
                    object s = ReadFieldIl2CppOnly(inst, it, "_sequence");
                    if (s == null) continue;
                    s = TryCastTo(s, st) ?? s;
                    string scn = "-";
                    try
                    {
                        object gp = Prop(uo, "gameObject");
                        var g = gp as UnityEngine.GameObject;
                        scn = g == null ? "-" : g.scene.name;
                    }
                    catch { }
                    if (seq == null || scn == "S_RoomEditScene")
                    {
                        seq = s;
                        if (scn == "S_RoomEditScene") break;
                    }
                }
                if (seq == null) { detail = "installer_null n=" + scanned; return false; }

                object tcs = ReadFieldIl2CppOnly(seq, st, "<OnCloseTask>k__BackingField");
                if (tcs == null) tcs = ReadFieldIl2CppOnly(seq, st, "OnCloseTask");
                if (tcs == null) { detail = "onclose_null n=" + scanned; return false; }
                Type tct = T("UniTaskCompletionSource");
                if (tct == null) { detail = "tcs_type_missing"; return false; }
                object v = ReadFieldIl2CppOnly(tcs, tct, "intStatus");
                if (v == null) { detail = "status_null n=" + scanned; return false; }
                int n = ToInt(v);
                if (n < 0) { detail = "status_bad n=" + scanned; return false; }
                status = n;
                detail = "n=" + scanned;
                return true;
            }
            catch (Exception e) { detail = e.GetType().Name; return false; }
        }

        private static List<object> FindResetWriters(out List<string> srcs)
        {
            var list = new List<object>();
            srcs = new List<string>();
            try
            {
                object seq = FindSequence();
                Type seqt = T("RoomSceneSequence");
                if (seq != null && seqt != null)
                {
                    object w = ReadFieldIl2CppOnly(seq, seqt, "<ResetRoomRequestChannelWriter>k__BackingField");
                    if (w == null) w = ReadFieldIl2CppOnly(seq, seqt, "ResetRoomRequestChannelWriter");
                    if (w != null) { list.Add(w); srcs.Add("sequence"); }
                }
                object cfg = Resolve(T("RoomSceneConfig"));
                Type ct = T("RoomSceneConfig");
                if (cfg != null && ct != null)
                {
                    object w = ReadFieldIl2CppOnly(cfg, ct, "<ResetRoomRequestChannelWriter>k__BackingField");
                    if (w == null) w = ReadFieldIl2CppOnly(cfg, ct, "ResetRoomRequestChannelWriter");
                    if (w != null && !list.Contains(w)) { list.Add(w); srcs.Add("config"); }
                }
            }
            catch { }
            return list;
        }

        /// <summary>T-238-412-C22: read-only loaded S_RoomScene count (for remain= log).</summary>
        /// <summary>P2-m3: live RoomSceneInstaller instances, de-duplicated by pointer.</summary>
        public static int CountInstallers(out int onExtraScenes)
        {
            onExtraScenes = 0;
            try
            {
                Type it = T("RoomSceneInstaller");
                if (it == null) return -1;
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(it));
                if (arr == null) return 0;
                var seen = new HashSet<long>();
                string act = ActiveSceneName();
                int n = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    long p = 0;
                    try { p = PtrOf(o); } catch { }
                    if (p == 0 || !seen.Add(p)) continue;
                    n++;
                    string scn = SceneNameOf(o);
                    if (!string.IsNullOrEmpty(scn) && scn == "S_RoomScene" && scn != act)
                        onExtraScenes++;
                }
                return n;
            }
            catch { return -1; }
        }

        /// <summary>P2-m3: destroy installers that live on non-active duplicate S_RoomScene only.</summary>
        public static int DedupeInstallers(out int before, out int after, out string via)
        {
            before = -1;
            after = -1;
            via = "none";
            try
            {
                Type it = T("RoomSceneInstaller");
                if (it == null) { via = "type_missing"; return -1; }
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(it));
                if (arr == null) { before = after = 0; return 0; }
                string act = ActiveSceneName();
                var seen = new HashSet<long>();
                var list = new List<UnityEngine.Object>();
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    long p = 0;
                    try { p = PtrOf(o); } catch { }
                    if (p == 0 || !seen.Add(p)) continue;
                    list.Add(o);
                }
                before = list.Count;
                int rooms = CountLoadedRooms();
                bool sameScene = rooms <= 1;
                int destroyed = 0;
                bool kept = false;
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (!kept) { kept = true; continue; }
                    string scn = SceneNameOf(o);
                    if (scn != "S_RoomScene") continue;
                    if (!sameScene && string.Equals(scn, act, StringComparison.Ordinal)) continue;
                    try
                    {
                        UnityEngine.Component c = null;
                        try { c = o.TryCast<UnityEngine.Component>(); } catch { }
                        UnityEngine.GameObject go = c == null ? null : c.gameObject;
                        if (go != null) { UnityEngine.Object.Destroy(go); destroyed++; }
                    }
                    catch { }
                }
                after = CountInstallers(out _);
                via = destroyed > 0
                    ? (sameScene ? "destroy_same_scene" : "destroy")
                    : (before <= 1 ? "none" : "scene");
                return after;
            }
            catch { return -1; }
        }

        /// <summary>P2-m3: read-only probe of SceneLoader.CurrentLoadedScenes for a scene name.</summary>
        public static bool TryProbeLoadedSceneCount(string key, out int n, out string why)
        {
            n = -1;
            why = null;
            try
            {
                Type cl = T("CurrentLoadedScenes");
                Type rt = T("IVariableReader`1");
                if (cl == null || rt == null) { why = "type_missing"; return false; }
                object reader = null;
                try { reader = Resolve(rt.MakeGenericType(cl)); } catch { }
                if (reader == null) { why = "reader_null"; return false; }
                object typed = reader;
                try { typed = TryCastTo(reader, rt.MakeGenericType(cl)) ?? reader; } catch { }
                object cache = null;
                try
                {
                    MethodInfo read = typed.GetType().GetMethod("Read",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (read != null) cache = read.Invoke(typed, null);
                }
                catch { }
                if (cache == null) { why = "cache_null"; return false; }
                object list = Prop(cache, "LoadedScenes");
                if (list == null) { why = "list_null"; return false; }
                MethodInfo gc = list.GetType().GetMethod("get_Count");
                MethodInfo gi = list.GetType().GetMethod("get_Item");
                if (gc == null || gi == null) { why = "list_shape"; return false; }
                int c = 0;
                try { c = Convert.ToInt32(gc.Invoke(list, null)); } catch { why = "count_fail"; return false; }
                int hit = 0;
                for (int i = 0; i < c; i++)
                {
                    object item = null;
                    try { item = gi.Invoke(list, new object[] { i }); } catch { continue; }
                    if (item == null) continue;
                    string sn = null;
                    try { sn = Prop(item, "SceneName") as string; } catch { }
                    if (string.IsNullOrEmpty(sn))
                    {
                        object sc = null;
                        try { sc = Prop(item, "Scene"); } catch { }
                        if (sc != null) { try { sn = Prop(sc, "name") as string; } catch { } }
                    }
                    if (string.Equals(sn, key, StringComparison.Ordinal)) hit++;
                }
                n = hit;
                return true;
            }
            catch (Exception e) { why = "ex_" + e.GetType().Name; return false; }
        }

        private static int SceneHandleOf(UnityEngine.Object o)
        {
            try
            {
                if (o == null) return 0;
                UnityEngine.Component c = null;
                try { c = o.TryCast<UnityEngine.Component>(); } catch { }
                UnityEngine.GameObject go = c == null ? null : c.gameObject;
                if (go == null) return 0;
                var sc = go.scene;
                return sc.IsValid() ? sc.handle : 0;
            }
            catch { return 0; }
        }

        /// <summary>P2-m8: loaded S_RoomScene count excluding the kept handle.</summary>
        public static int CountExtraRoomScenes(int keepHandle)
        {
            try
            {
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                int n = 0;
                for (int i = 0; i < c; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    if (sc.name != "S_RoomScene") continue;
                    if (sc.handle == keepHandle) continue;
                    n++;
                }
                return n;
            }
            catch { return -1; }
        }

        /// <summary>P2-m10: unload extra S_RoomScene instances; never unloads the last room, never outside a room.</summary>
        public static int UnloadExtraRoomScenes(int keepHandle, out int n, out string via)
        {
            n = 0;
            via = "none";
            try
            {
                var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (keepHandle <= 0)
                {
                    if (active.IsValid() &&
                        string.Equals(active.name, "S_RoomScene", StringComparison.Ordinal))
                        keepHandle = active.handle;
                    else
                        keepHandle = Math.Max(0, keepHandle);
                }
                if (!active.IsValid() ||
                    !string.Equals(active.name, "S_RoomScene", StringComparison.Ordinal))
                {
                    via = "skip_not_in_room";
                    Log("room_scene_other skip_not_in_room active=" +
                        (active.IsValid() ? active.name : "-") + " keep=" + keepHandle);
                    return 0;
                }

                int rooms = CountLoadedRooms();
                var targets = new List<int>();
                int c0 = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = 0; i < c0; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    if (sc.name != "S_RoomScene") continue;
                    if (sc.handle == keepHandle) continue;
                    targets.Add(sc.handle);
                }
                if (targets.Count == 0) return 0;
                if (rooms - targets.Count <= 0)
                {
                    Log("room_scene_keep_last n=1");
                    return 0;
                }

                Type it = T("RoomSceneInstaller");
                Type st = T("RoomSceneSequence");
                for (int t = 0; t < targets.Count; t++)
                {
                    if (CountLoadedRooms() <= 1)
                    {
                        Log("room_scene_keep_last n=1");
                        break;
                    }
                    int target = targets[t];
                    bool done = false;
                    string how = "none";
                    if (it != null)
                    {
                        var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                            Il2CppInterop.Runtime.Il2CppType.From(it));
                        for (int k = 0; arr != null && k < arr.Length && !done; k++)
                        {
                            UnityEngine.Object o = null;
                            try { o = arr[k]; } catch { continue; }
                            if (o == null) continue;
                            if (SceneHandleOf(o) != target) continue;
                            object seq = null;
                            try { TryReadField(o, it, "_sceneSequence", out seq, out _); } catch { }
                            if (seq == null) continue;
                            object sq = seq;
                            try { sq = st == null ? seq : (CastObject(seq, st) ?? seq); } catch { }
                            try { done = InvokeUnloadOn(sq); } catch { done = false; }
                            if (done) how = "handler";
                        }
                    }
                    if (done) n++;
                    if (how != "none") via = how;
                    Log("room_scene_other handle=" + target + " active=" + keepHandle +
                        " unload=" + (done ? 1 : 0) + " count_after=" + CountLoadedRooms());

                    int left = CountLoadedRooms();
                    if (left == 0)
                    {
                        via = "zero";
                        Log("room_scene_zero action=banner");
                        try { EnterOverlay.ShowBanner("场景异常，请重启"); } catch { }
                        break;
                    }
                }
                return n;
            }
            catch { return n; }
        }

        /// <summary>SP9-d13 P05: unload exactly one NON-active S_RoomScene (never to zero).</summary>
        public static bool UnloadOneNonActiveRoom(out int seq, out int roomsAfter)
        {
            seq = 0;
            roomsAfter = -1;
            try
            {
                int rooms = CountLoadedRooms();
                if (rooms <= 1) { roomsAfter = rooms; Log("room_scene_keep_last n=1"); return false; }
                var act = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = c - 1; i >= 0; i--)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    if (sc.name != "S_RoomScene") continue;
                    if (sc.handle == act.handle) continue;
                    seq = sc.handle;
                    var op = UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(sc);
                    roomsAfter = CountLoadedRooms();
                    return op != null;
                }
            }
            catch { }
            roomsAfter = CountLoadedRooms();
            return false;
        }

        public static int CountLoadedRooms()
        {
            try
            {
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                int n = 0;
                for (int i = 0; i < c; i++)
                {
                    var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (s.IsValid() && s.isLoaded && s.name == "S_RoomScene") n++;
                }
                return n;
            }
            catch { return -1; }
        }

        /// <summary>T-238-412-C22/C44: il2cpp_class_get_method_from_name only checks the class itself;
        /// walk parents and interfaces, accept WriteAsync(1|2) or TryWrite(1).</summary>
        private static unsafe IntPtr FindWriterMethodInParents(IntPtr obj, out string chain, out bool isTry)
        {
            chain = null;
            isTry = false;
            IntPtr cls = IL2CPP.il2cpp_object_get_class(obj);
            int depth = 0;
            while (cls != IntPtr.Zero && depth < 32)
            {
                string cname = null;
                try { cname = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls)); } catch { }

                IntPtr m = IL2CPP.il2cpp_class_get_method_from_name(cls, "WriteAsync", 2);
                if (m != IntPtr.Zero) { chain = (cname ?? "?") + ".WriteAsync(2)"; return m; }
                m = IL2CPP.il2cpp_class_get_method_from_name(cls, "WriteAsync", 1);
                if (m != IntPtr.Zero) { chain = (cname ?? "?") + ".WriteAsync(1)"; return m; }
                m = IL2CPP.il2cpp_class_get_method_from_name(cls, "TryWrite", 1);
                if (m != IntPtr.Zero) { chain = (cname ?? "?") + ".TryWrite(1)"; isTry = true; return m; }

                IntPtr iter = IntPtr.Zero;
                IntPtr iface;
                while ((iface = IL2CPP.il2cpp_class_get_interfaces(cls, ref iter)) != IntPtr.Zero)
                {
                    string iname = null;
                    try { iname = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(iface)); } catch { }
                    m = IL2CPP.il2cpp_class_get_method_from_name(iface, "WriteAsync", 2);
                    if (m != IntPtr.Zero) { chain = (iname ?? "?") + ".WriteAsync(2)"; return m; }
                    m = IL2CPP.il2cpp_class_get_method_from_name(iface, "WriteAsync", 1);
                    if (m != IntPtr.Zero) { chain = (iname ?? "?") + ".WriteAsync(1)"; return m; }
                    m = IL2CPP.il2cpp_class_get_method_from_name(iface, "TryWrite", 1);
                    if (m != IntPtr.Zero) { chain = (iname ?? "?") + ".TryWrite(1)"; isTry = true; return m; }
                }

                cls = IL2CPP.il2cpp_class_get_parent(cls);
                depth++;
            }
            return IntPtr.Zero;
        }

        private static unsafe string TryWriteResetOne(object writer, string src, object req, Type rrt, out string err)
        {
            err = null;
            object typed = writer;
            string baseVia = "typed";
            Type open = T("ChannelWriter`1");
            if (open != null)
            {
                try
                {
                    Type iface = open.MakeGenericType(rrt);
                    object cast = TryCastTo(writer, iface);
                    if (cast != null) { typed = cast; baseVia = "iface"; }
                }
                catch { }
            }

            var sigs = new List<string>();
            MethodInfo write2 = null, try1 = null, write1 = null;
            try
            {
                foreach (MethodInfo m in typed.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    string mn = m.Name ?? "";
                    bool isW = mn == "WriteAsync" || mn.EndsWith("WriteAsync", StringComparison.Ordinal);
                    bool isT = mn == "TryWrite" || mn.EndsWith("TryWrite", StringComparison.Ordinal);
                    if (!isW && !isT) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    string sig = mn + "(" + ps.Length + ")";
                    if (!sigs.Contains(sig)) sigs.Add(sig);
                    if (isW && ps.Length == 2 && write2 == null)
                    {
                        Type p0 = ps[0].ParameterType;
                        if (p0 == rrt || p0.IsAssignableFrom(rrt)) write2 = m;
                    }
                    else if (isT && ps.Length == 1 && try1 == null) try1 = m;
                    else if (isW && ps.Length == 1 && write1 == null) write1 = m;
                }
            }
            catch { }

            // C44: verify the native method really exists before invoking (4.1.2 drift guard).
            bool twExists = WriterMethodExists(typed, "TryWrite", 1, out string twHow);
            Log("reset_trywrite exists=" + (twExists ? 1 : 0) + " how=" + twHow +
                " found=" + (try1 != null ? 1 : 0) + " writer=" + (src ?? "-"));

            if (write2 != null)
            {
                try
                {
                    ParameterInfo[] ps = write2.GetParameters();
                    write2.Invoke(typed, new[] { req, MakeDefault(ps[1].ParameterType) });
                    return baseVia;
                }
                catch (Exception e) { err = "write2:" + (e.InnerException ?? e).GetType().Name; }
            }
            if (try1 != null && twExists)
            {
                try
                {
                    object rv = try1.Invoke(typed, new[] { req });
                    bool ok = rv is bool b && b;
                    if (!ok) { try { ok = Convert.ToBoolean(rv); } catch { } }
                    Log("reset_channel trywrite=" + (ok ? 1 : 0) + " writer=" + (src ?? "-"));
                    if (ok) return baseVia;
                    Log("reset_trywrite=skip reason=return_false writer=" + (src ?? "-"));
                    err = (err == null ? "" : err + "|") + "trywrite_false";
                }
                catch (Exception e)
                {
                    err = (err == null ? "" : err + "|") + "try1:" + (e.InnerException ?? e).GetType().Name;
                    Log("reset_trywrite=skip reason=invoke_fail err=" + (e.InnerException ?? e).GetType().Name);
                }
            }
            else if (try1 != null)
            {
                Log("reset_trywrite=skip reason=" + twHow + " writer=" + (src ?? "-"));
                err = (err == null ? "" : err + "|") + "trywrite_missing(" + twHow + ")";
            }
            if (write1 != null)
            {
                try
                {
                    write1.Invoke(typed, new[] { req });
                    return baseVia;
                }
                catch (Exception e) { err = (err == null ? "" : err + "|") + "write1:" + (e.InnerException ?? e).GetType().Name; }
            }

            var rob = req as Il2CppObjectBase;
            var wob = writer as Il2CppObjectBase;
            if (rob != null && wob != null && rob.Pointer != IntPtr.Zero && wob.Pointer != IntPtr.Zero)
            {
                IntPtr ct = IntPtr.Zero;
                try
                {
                    string chain;
                    bool isTry;
                    IntPtr m = FindWriterMethodInParents(wob.Pointer, out chain, out isTry);
                    if (m != IntPtr.Zero)
                    {
                        Log("reset_write src=parent:" + (chain ?? "?") + " writer=" + (src ?? "-"));
                        uint argc = IL2CPP.il2cpp_method_get_param_count(m);
                        ct = Marshal.AllocHGlobal(64);
                        for (int i = 0; i < 64; i++) Marshal.WriteByte(ct, i, 0);
                        IntPtr a = rob.Pointer;
                        IntPtr* args = stackalloc IntPtr[2];
                        args[0] = (IntPtr)(&a);
                        args[1] = argc >= 2 ? ct : IntPtr.Zero;
                        IntPtr exc = IntPtr.Zero;
                        IntPtr ret = IL2CPP.il2cpp_runtime_invoke(m, wob.Pointer, (void**)args, ref exc);
                        if (exc == IntPtr.Zero)
                        {
                            if (isTry)
                            {
                                // value-type return: il2cpp_runtime_invoke hands back a pointer to the raw bool
                                bool ok = ret != IntPtr.Zero && *(byte*)ret != 0;
                                Log("reset_write trywrite=" + (ok ? 1 : 0) + " src=parent:" + (chain ?? "?"));
                                if (ok) return "il2cpp_try";
                                err = (err == null ? "" : err + "|") + "trywrite_false_parent";
                            }
                            else return "il2cpp";
                        }
                        else
                        {
                            IntPtr ec = IL2CPP.il2cpp_object_get_class(exc);
                            string en = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(ec));
                            Log("reset_channel invoke=il2cpp exc=" + (en ?? "?"));
                            err = (err == null ? "" : err + "|") + "il2cpp_exc:" + (en ?? "?");
                        }
                    }
                    else err = (err == null ? "" : err + "|") + "writer_method_missing";
                }
                catch (Exception e) { err = (err == null ? "" : err + "|") + "il2cpp:" + e.GetType().Name; }
                finally { if (ct != IntPtr.Zero) Marshal.FreeHGlobal(ct); }
            }
            else err = (err == null ? "" : err + "|") + "writer_not_il2cpp";

            string sigAll = sigs.Count == 0 ? "none" : string.Join(",", sigs.ToArray());
            err = (err ?? "write_failed") + " names=" + sigAll;
            return null;
        }

        /// <summary>T-238-412-C22: try sequence then config writer; managed 2-arg → TryWrite → parent chain il2cpp.</summary>
        public static bool TryReloadViaResetChannel(out string detail)
        {
            detail = null;
            _resetTcs = null;
            try
            {
                Type tct = T("UniTaskCompletionSource");
                Type rrt = T("ResetRoomRequest");
                if (tct == null || rrt == null) { detail = "type_missing"; Log("reset_channel=fail err=" + detail); return false; }

                object tcs = Activator.CreateInstance(tct);
                if (tcs == null) { detail = "tcs_null"; Log("reset_channel=fail err=" + detail); return false; }

                object req = null;
                foreach (ConstructorInfo c in rrt.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    ParameterInfo[] ps = c.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != tct) continue;
                    try { req = c.Invoke(new[] { tcs }); if (req != null) break; } catch { }
                }
                if (req == null) { detail = "req_ctor"; Log("reset_channel=fail err=" + detail); return false; }

                var writers = FindResetWriters(out List<string> srcs);
                if (writers.Count == 0) { detail = "writer_null"; Log("reset_channel=fail err=" + detail); return false; }

                string allErr = null;
                for (int i = 0; i < writers.Count; i++)
                {
                    string src = i < srcs.Count ? srcs[i] : "?";
                    Log("reset_writer src=" + src);
                    string err;
                    string via = TryWriteResetOne(writers[i], src, req, rrt, out err);
                    if (via != null)
                    {
                        _resetTcs = tcs;
                        detail = "via=" + via + " writer=" + src;
                        Log("reset_channel write=ok " + detail);
                        return true;
                    }
                    allErr = (allErr == null ? "" : allErr + "|") + src + ":" + (err ?? "-");
                }

                detail = "err=" + (allErr ?? "write_failed");
                Log("reset_channel=fail " + detail);
                return false;
            }
            catch (Exception e) { detail = e.GetType().Name; Log("reset_channel=fail err=" + detail); return false; }
        }

        public static int ResetChannelStatus()
        {
            try
            {
                if (_resetTcs == null) return -1;
                Type tct = T("UniTaskCompletionSource");
                if (tct == null) return -1;
                object v = ReadFieldIl2CppOnly(_resetTcs, tct, "intStatus");
                if (v == null) return -1;
                return ToInt(v);
            }
            catch { return -1; }
        }

        /// <summary>T-238-412-C28: unconditional DOTween.KillAll(false); PlayingTweens is stats only.</summary>
        public static int KillUiTweens(out string detail)
        {
            detail = null;
            int n = 0;
            try
            {
                Type dot = T("DOTween") ?? TFull("DG.Tweening.DOTween");
                if (dot == null) { detail = "dotween_missing"; Log("tween_kill=skip reason=dotween_missing"); return 0; }

                MethodInfo killAll = null;
                try { killAll = dot.GetMethod("KillAll", new[] { typeof(bool), typeof(object[]) }); } catch { }
                if (killAll == null)
                {
                    foreach (MethodInfo m in dot.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "KillAll" || m.GetParameters().Length != 2) continue;
                        killAll = m;
                        break;
                    }
                }
                if (killAll == null) { detail = "killall_missing"; Log("tween_killall=0 reason=killall_missing"); return 0; }

                int total = -1;
                try
                {
                    MethodInfo totalM = null;
                    foreach (MethodInfo m in dot.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "TotalPlayingTweens" || m.GetParameters().Length != 0) continue;
                        totalM = m;
                        break;
                    }
                    if (totalM != null) total = ToInt(totalM.Invoke(null, null));
                }
                catch { }

                Type tt = T("Tween");
                if (tt != null)
                {
                    MethodInfo playing = null;
                    foreach (MethodInfo m in dot.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "PlayingTweens" || m.GetParameters().Length != 1) continue;
                        playing = m;
                        break;
                    }
                    if (playing != null)
                    {
                        object list = null;
                        try { list = playing.Invoke(null, new object[] { null }); } catch { }
                        if (list != null)
                        {
                            int count = -1;
                            try { count = ToInt(Prop(list, "Count")); } catch { }
                            if (count < 0) { try { count = ToInt(ReadFieldIl2CppOnly(list, list.GetType(), "_size")); } catch { } }
                            MethodInfo getItem = null;
                            try { getItem = list.GetType().GetMethod("get_Item"); } catch { }
                            for (int i = 0; getItem != null && i < count; i++)
                            {
                                object tw = null;
                                try { tw = getItem.Invoke(list, new object[] { i }); } catch { }
                                if (tw == null) continue;
                                object target = null;
                                try { target = Prop(tw, "target"); } catch { }
                                if (target == null) target = ReadFieldIl2CppOnly(tw, tt, "target");
                                if (target == null) continue;
                                string cn = RawClass(target);
                                if (!string.IsNullOrEmpty(cn) &&
                                    cn.IndexOf("CanvasGroupAlphaController", StringComparison.Ordinal) >= 0) n++;
                            }
                        }
                    }
                }

                try
                {
                    killAll.Invoke(null, new object[] { false, null });
                    detail = "n=" + total;
                    Log("tween_killall=1 n=" + total);
                }
                catch (Exception e)
                {
                    detail = "killall:" + (e.InnerException ?? e).GetType().Name;
                    Log("tween_killall=0 reason=" + detail);
                }

                Log("tween_kill n=" + n + " type=CanvasGroupAlphaController");
                return n;
            }
            catch (Exception e) { detail = e.GetType().Name; Log("tween_kill=fail err=" + detail); return n; }
        }

        /// <summary>C50: official home-side chain — HomeSceneInstaller._moveToRoomRequestPusher@0xB0 (R10 L1164476).
        /// RoomSceneInstaller is kept as a fallback only; no generic reflection (C46 AV).</summary>
        public static bool PushMoveToRoomRequest(out string via, out string err)
        {
            bool ok = PushMoveToRoomRequestCore(out via, out err);
            LastPushAccepted = ok ? 1 : 0;
            return ok;
        }

        private static bool PushMoveToRoomRequestCore(out string via, out string err)
        {
            via = null;
            err = null;
            Type rt = T("MoveToRoomRequest");
            if (rt == null) { err = "req_type_missing"; return false; }
            object req;
            try { req = Activator.CreateInstance(rt); }
            catch (Exception e) { err = "req_ctor:" + e.GetType().Name; return false; }

            if (TryPushFromInstaller(T("HomeSceneInstaller"), rt, req, "home_installer",
                                     "_moveToRoomRequestPusher", "MoveToRoomRequestPusher",
                                     out via, out err))
                return true;

            if (TryPushFromInstaller(T("RoomSceneInstaller"), rt, req, "room_installer",
                                     "_moveToRoomRequestPusher", "MoveToRoomRequestPusher",
                                     out via, out err))
                return true;

            return PushRequestMultiCore(rt, "MoveToRoom", req, out via, out err);
        }

        /// <summary>C50.1: read a pusher field on a scene installer and invoke PushRequest(request).
        /// Field name is the real dump name (`_moveToRoomRequestPusher`, R10 L1164476 @0xB0); the
        /// property name is the fallback, then a field scan by interface, then multi-core.</summary>
        private static bool TryPushFromInstaller(Type installerType, Type reqType, object req,
                                                 string label, string fieldName, string propName,
                                                 out string via, out string err)
        {
            via = null;
            err = null;
            if (installerType == null) return false;
            try
            {
                int n;
                object inst = FindFirst(installerType, out n);
                if (inst == null) { Log("push_" + label + "=no_instance n=" + n); return false; }
                Type iface = PusherIface(reqType);
                object pusher = null;
                string fvia = null;
                if (!TryReadField(inst, installerType, fieldName, out pusher, out fvia))
                {
                    pusher = ReadMember(inst, fieldName);
                    if (pusher == null) pusher = ReadMember(inst, propName);
                }
                if (pusher == null)
                {
                    string svia = null;
                    pusher = ScanPusherField(inst, installerType, iface, out svia);
                    if (pusher != null) fvia = "scan:" + (svia ?? "-");
                }
                if (pusher == null)
                {
                    Log("push_" + label + "=pusher_null n=" + n + " field=" + fieldName +
                        " prop=" + propName);
                    return false;
                }
                object typed = iface == null ? null : TryCastTo(pusher, iface);
                if (typed != null && TryInvokeInterface(typed, iface, reqType, req))
                {
                    via = label;
                    Log("push_via=" + label + " cast=ok via_field=" + (fvia ?? "-"));
                    return true;
                }
                if (TryInvokeRequest(pusher, req, reqType, out _))
                {
                    via = label + "_raw";
                    Log("push_via=" + label + " raw=1 via_field=" + (fvia ?? "-"));
                    return true;
                }
                Log("push_via=" + label + " cast=fail rawclass=" + RawClass(pusher));
            }
            catch (Exception e) { Log("push_" + label + "=fail err=" + e.GetType().Name); }
            return false;
        }

        /// <summary>C50: leave the current room through the official entry (R10 L1014447):
        /// MenuMoreGroupObjectPresenter.MoveToResetRoomRequestPusher@0x30 → PushRequest(default).</summary>
        public static bool PushCloseRequest(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("CloseRequest");
                if (rt == null) { err = "req_type_missing"; return false; }
                object req = Activator.CreateInstance(rt);
                if (PushRequestMultiCore(rt, "Close", req, out via, out err)) return true;
                if (string.IsNullOrEmpty(err)) err = "close_push_failed";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>TEMP-k: open the game's own room-slot select scene.</summary>
        private static int CountRoomSlotCells()
        {
            int n = 0;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] ts = null;
                    try { ts = asm.GetTypes(); } catch { continue; }
                    if (ts == null) continue;
                    for (int i = 0; i < ts.Length; i++)
                    {
                        Type t = ts[i];
                        if (t == null) continue;
                        string tn;
                        try { tn = t.Name; } catch { continue; }
                        if (tn.IndexOf("RoomSlotListCell", StringComparison.Ordinal) < 0) continue;
                        try
                        {
                            var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                                Il2CppInterop.Runtime.Il2CppType.From(t));
                            if (arr != null) n += arr.Length;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return n;
        }

        /// <summary>SP8-exp6: decrypt a slot file and deserialize its save object (read-only).</summary>
        public static bool ExpLoadSlotSave(int slot, out object save, out string file,
            out int plainLen, out string err)
        {
            save = null;
            file = "RoomSaveDataV2_" + slot + ".bin";
            plainLen = -1;
            err = null;
            try
            {
                if (slot < 0) { err = "slot_invalid"; return false; }
                string p = System.IO.Path.Combine(SaveStore.DefaultDir(), file);
                if (!System.IO.File.Exists(p)) { err = "file_missing"; return false; }
                byte[] raw = System.IO.File.ReadAllBytes(p);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _) || plain == null)
                {
                    err = "decrypt_fail";
                    return false;
                }
                plainLen = plain.Length;
                string json = new System.Text.UTF8Encoding(false).GetString(plain);
                object sv = DeserializeSave(json, out string derr);
                if (sv == null) { err = "deserialize:" + (derr ?? "-"); return false; }
                save = sv;
                return true;
            }
            catch (Exception e)
            {
                err = "ex_" + e.GetType().Name;
                return false;
            }
        }

        // ---- SP8-exp: restore-experiment inputs (read-only on live data) ----

        public static object ExpGetUrd(out string why)
        {
            why = null;
            try
            {
                object urd = GetCurrentUserRoomData(null, out _, out string err);
                if (urd == null) { why = err ?? "urd_null"; return null; }
                Type ut = T("UserRoomDataV2");
                if (ut != null) { try { urd = CastObject(urd, ut) ?? urd; } catch { } }
                return urd;
            }
            catch (Exception e) { why = "ex_" + e.GetType().Name; return null; }
        }

        public static int ExpHandlerCount()
        {
            try
            {
                Type cpt = T("CurrentPlacedRoomObjects");
                Type rt = T("IVariableReader`1");
                if (cpt == null || rt == null) return -1;
                object reader = Resolve(rt.MakeGenericType(cpt));
                if (reader == null) return -1;
                object typed = reader;
                try { typed = TryCastTo(reader, rt.MakeGenericType(cpt)) ?? reader; } catch { }
                MethodInfo read = typed.GetType().GetMethod("Read",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                object val = read == null ? null : read.Invoke(typed, null);
                if (val == null) return -1;
                object dict = Prop(val, "PlacedRoomObjects");
                return dict == null ? -1 : CountOf(dict);
            }
            catch { return -1; }
        }

        /// <summary>SP8-exp: clone placement list minus the last item; optionally offset one copy by +0.1m.</summary>
        public static bool ExpBuildRestoreInputs(object urd, out object placeList, out object customList,
            out int before, out bool moved, out string err)
        {
            placeList = null;
            customList = null;
            before = -1;
            moved = false;
            err = null;
            try
            {
                object src = ReadMember(urd, "UserRoomItemPlacementDataList");
                if (src == null) { err = "place_list_null"; return false; }
                before = CountOf(src);
                if (before <= 1) { err = "place_list_short"; return false; }

                Type srcType = src.GetType();
                object dst = Activator.CreateInstance(srcType);
                MethodInfo add = srcType.GetMethod("Add");
                MethodInfo getItem = srcType.GetMethod("get_Item");
                if (dst == null || add == null || getItem == null) { err = "list_shape"; return false; }

                for (int i = 0; i < before - 1; i++)
                {
                    object item = getItem.Invoke(src, new object[] { i });
                    if (item == null) continue;
                    add.Invoke(dst, new[] { item });
                }

                object cust = ReadMember(urd, "UserCustomRoomItemDataList");
                customList = cust;
                placeList = dst;
                return true;
            }
            catch (Exception e)
            {
                err = "ex_" + (e.InnerException ?? e).GetType().Name;
                return false;
            }
        }

        private static object ExpOffsetCopy(object item)
        {
            try
            {
                Type t = item.GetType();
                ConstructorInfo ci = null;
                foreach (ConstructorInfo c in t.GetConstructors(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (c.GetParameters().Length == 9) { ci = c; break; }
                }
                if (ci == null) return null;
                ParameterInfo[] ps = ci.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    object v = null;
                    string pn = ps[i].Name ?? "";
                    if (pn.IndexOf("PlacedPosition", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        object cur = ReadMember(item, "PlacedPosition");
                        UnityEngine.Vector3 vec;
                        if (cur is UnityEngine.Vector3 v0) vec = v0;
                        else vec = new UnityEngine.Vector3(0f, 0f, 0f);
                        vec = new UnityEngine.Vector3(vec.x, vec.y + 0.1f, vec.z);
                        v = vec;
                    }
                    else
                    {
                        string simple = pn;
                        if (simple.Length > 0 && char.IsLower(simple[0]))
                            simple = char.ToUpperInvariant(simple[0]) + simple.Substring(1);
                        try { v = ReadMember(item, simple); } catch { v = null; }
                    }
                    if (v != null && !ps[i].ParameterType.IsInstanceOfType(v))
                        v = TryCastTo(v, ps[i].ParameterType) ?? v;
                    args[i] = v;
                }
                return ci.Invoke(args);
            }
            catch { return null; }
        }

        /// <summary>SP9-d62: public facade for the placed-objects dictionary (wrapper path).</summary>
        public static object GetPlacedDict(out int n)
        {
            n = -1;
            try
            {
                int wc = -1;
                object w = GetPlacedObjectsWrapper(out wc);
                if (w == null) return null;
                object d = Prop(w, "PlacedRoomObjects");
                if (d == null) return null;
                n = CountOf(d);
                if (n < 0) n = wc;
                return d;
            }
            catch { return null; }
        }

        private static object GetPlacedObjectsWrapper(out int dictCount)
        {
            dictCount = -1;
            try
            {
                Type cpt = T("CurrentPlacedRoomObjects");
                Type rt = T("IVariableReader`1");
                if (cpt == null || rt == null) return null;
                object reader = Resolve(rt.MakeGenericType(cpt));
                if (reader == null) return null;
                object typed = reader;
                try { typed = TryCastTo(reader, rt.MakeGenericType(cpt)) ?? reader; } catch { }
                MethodInfo read = typed.GetType().GetMethod("Read",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                object val = read == null ? null : read.Invoke(typed, null);
                if (val == null) return null;
                dictCount = ExpDictCount(val);
                return val;
            }
            catch { return null; }
        }

        private static int ExpDictCount(object wrapper)
        {
            try
            {
                object dict = Prop(wrapper, "PlacedRoomObjects");
                return dict == null ? -1 : CountOf(dict);
            }
            catch { return -1; }
        }

        /// <summary>SP8-exp10: distinct live RoomItemObjectHandler instances in loaded scenes.</summary>
        public static int ExpHandlersInScene()
        {
            try
            {
                Type ht = T("RoomItemObjectHandler");
                if (ht == null) return -1;
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(ht));
                if (arr == null) return 0;
                var seen = new HashSet<long>();
                int n = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    try
                    {
                        UnityEngine.Component c = o.TryCast<UnityEngine.Component>();
                        var go = c == null ? null : c.gameObject;
                        if (go == null) continue;
                        var sc = go.scene;
                        if (!sc.IsValid() || !sc.isLoaded) continue;
                    }
                    catch { continue; }
                    long p = 0;
                    try { p = PtrOf(o); } catch { }
                    if (p == 0 || !seen.Add(p)) continue;
                    n++;
                }
                return n;
            }
            catch { return -1; }
        }

        /// <summary>SP8-exp3 plan B: Destroy every live handler GameObject, clear the dict, zero the count.</summary>
        public static bool ExpClearPlaced(out int dictBefore, out int destroyed, out int dictAfter,
            out int countSet, out string via, out string err, out int nofail, out string castErr)
        {
            dictBefore = -1;
            destroyed = 0;
            dictAfter = -1;
            countSet = -1;
            via = "clear";
            err = null;
            nofail = 0;
            castErr = null;
            try
            {
                object wrapper = GetPlacedObjectsWrapper(out dictBefore);
                if (wrapper == null) { err = "wrapper_null"; return false; }
                object dict = Prop(wrapper, "PlacedRoomObjects");
                if (dict == null) { err = "dict_null"; return false; }

                var seen = new HashSet<long>();
                try
                {
                    MethodInfo ge = dict.GetType().GetMethod("GetEnumerator");
                    object en = ge == null ? null : ge.Invoke(dict, null);
                    MethodInfo mv = en == null ? null : en.GetType().GetMethod("MoveNext");
                    PropertyInfo cur = en == null ? null : en.GetType().GetProperty("Current");
                    int guard = 0;
                    while (en != null && mv != null && cur != null && guard++ < 4096)
                    {
                        object more = mv.Invoke(en, null);
                        if (!(more is bool b) || !b) break;
                        object kv = cur.GetValue(en, null);
                        if (kv == null) continue;
                        object h = Prop(kv, "Value");
                        if (h == null) continue;
                        long p = 0;
                        try { p = PtrOf(h); } catch { }
                        if (p == 0 || !seen.Add(p)) continue;
                        bool done = false;
                        string ce = null;
                        try
                        {
                            UnityEngine.Component c = null;
                            try { c = h as UnityEngine.Component; } catch { }
                            if (c == null)
                            {
                                try { c = TryCastTo(h, T("Component")) as UnityEngine.Component; }
                                catch { }
                            }
                            if (c != null && c.gameObject != null)
                            {
                                UnityEngine.Object.Destroy(c.gameObject);
                                destroyed++;
                                done = true;
                            }
                        }
                        catch (Exception e1) { ce = "s1:" + ShortMsg(e1, 80); }

                        if (!done)
                        {
                            try
                            {
                                object o2 = Retype(h, typeof(UnityEngine.Object));
                                UnityEngine.Object uo = o2 as UnityEngine.Object;
                                if (uo != null)
                                {
                                    UnityEngine.Object.Destroy(uo);
                                    destroyed++;
                                    done = true;
                                }
                                else ce = "s2:null";
                            }
                            catch (Exception e2) { ce = "s2:" + ShortMsg(e2, 80); }
                        }
                        if (!done)
                        {
                            try
                            {
                                object g2 = Retype(h, typeof(UnityEngine.GameObject));
                                UnityEngine.GameObject go2 = g2 as UnityEngine.GameObject;
                                if (go2 != null)
                                {
                                    UnityEngine.Object.Destroy(go2);
                                    destroyed++;
                                    done = true;
                                }
                                else ce = "s3:null";
                            }
                            catch (Exception e3) { ce = "s3:" + ShortMsg(e3, 80); }
                        }
                        if (!done)
                        {
                            try
                            {
                                MethodInfo gm = h.GetType().GetMethod("get_gameObject",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                object g3 = gm == null ? null : gm.Invoke(h, null);
                                UnityEngine.GameObject go3 = g3 as UnityEngine.GameObject;
                                if (go3 != null)
                                {
                                    UnityEngine.Object.Destroy(go3);
                                    destroyed++;
                                    done = true;
                                }
                                else ce = "s4:null";
                            }
                            catch (Exception e4) { ce = "s4:" + ShortMsg(e4, 80); }
                        }
                        if (!done)
                        {
                            nofail++;
                            if (ce != null) castErr = ce;
                        }
                    }
                }
                catch { }

                bool cleared = false;
                try
                {
                    MethodInfo cl = dict.GetType().GetMethod("Clear");
                    if (cl != null) { cl.Invoke(dict, null); cleared = true; }
                }
                catch { }
                if (!cleared)
                {
                    try
                    {
                        object nd = Activator.CreateInstance(dict.GetType());
                        MethodInfo set = wrapper.GetType().GetMethod("set_PlacedRoomObjects");
                        if (set != null && nd != null)
                        {
                            set.Invoke(wrapper, new[] { nd });
                            cleared = true;
                            via = "set_new";
                        }
                    }
                    catch { }
                }
                if (!cleared) { via = "none"; }
                dictAfter = ExpDictCount(wrapper);

                try
                {
                    Type cnt = T("CurrentPlacedRoomItemCount");
                    Type st = T("IVariableSetter`1");
                    if (cnt != null && st != null)
                    {
                        object setter = Resolve(st.MakeGenericType(cnt));
                        object val = cnt == null ? null : Activator.CreateInstance(cnt, new object[] { 0 });
                        MethodInfo sm = null;
                        if (setter != null)
                        {
                            foreach (MethodInfo m in setter.GetType().GetMethods(
                                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                            {
                                if (m.Name == "Set" && m.GetParameters().Length == 1) { sm = m; break; }
                            }
                        }
                        if (sm != null && val != null) { sm.Invoke(setter, new[] { val }); countSet = 0; }
                    }
                }
                catch { countSet = -1; }

                return cleared;
            }
            catch (Exception e)
            {
                err = (e.InnerException ?? e).GetType().Name;
                return false;
            }
        }

        /// <summary>SP8-exp2: name-only probe of IPlacedRoomItemDeleter surface.</summary>
        public static void LogDeleterProbe()
        {
            try
            {
                Type t = T("IPlacedRoomItemDeleter");
                if (t == null) { Log("deleter_probe has_delete=0 has_deleteall=0 type=missing"); return; }
                int dArgs = -1, daArgs = -1;
                foreach (MethodInfo m in t.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "Delete") dArgs = m.GetParameters().Length;
                    else if (m.Name == "DeleteAll") daArgs = m.GetParameters().Length;
                }
                Log("deleter_probe has_delete=" + (dArgs >= 0 ? 1 : 0) +
                    " has_deleteall=" + (daArgs >= 0 ? 1 : 0) +
                    " delete_args=" + dArgs + " deleteall_args=" + daArgs);
            }
            catch (Exception e)
            {
                Log("deleter_probe has_delete=0 has_deleteall=0 err=" + e.GetType().Name);
            }
        }

        private static MethodInfo FindRestoreMethod(object restorer, Type iface, bool useMap)
        {
            try
            {
                if (useMap && iface != null && restorer != null)
                {
                    var map = restorer.GetType().GetInterfaceMap(iface);
                    for (int i = 0; i < map.InterfaceMethods.Length; i++)
                    {
                        if (!string.Equals(map.InterfaceMethods[i].Name, "RestoreAsync",
                                StringComparison.Ordinal)) continue;
                        if (map.InterfaceMethods[i].GetParameters().Length != 4) continue;
                        return map.TargetMethods[i];
                    }
                }
                if (restorer == null) return null;
                foreach (MethodInfo m in restorer.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (!string.Equals(m.Name, "RestoreAsync", StringComparison.Ordinal)) continue;
                    if (m.GetParameters().Length != 4) continue;
                    return m;
                }
            }
            catch { }
            return null;
        }

        private static string FullType(object o)
        {
            if (o == null) return "-";
            try { return o.GetType().FullName ?? o.GetType().Name; } catch { return "?"; }
        }

        private static string ShortType(object o)
        {
            if (o == null) return "-";
            try { return o.GetType().Name; } catch { return "?"; }
        }

        private static string ShortMsg(Exception e, int max)
        {
            try
            {
                string m = (e.InnerException ?? e).Message ?? "";
                if (m.Length > max) m = m.Substring(0, max);
                return (e.InnerException ?? e).GetType().Name + ":" + m;
            }
            catch { return "ex"; }
        }

        private static object BuildTypedList(Type pt, Type elem, object src, out string err)
        {
            err = null;
            try
            {
                object dst = Activator.CreateInstance(pt);
                MethodInfo add = pt.GetMethod("Add");
                if (dst == null || add == null) { err = "list_shape"; return null; }
                MethodInfo gc = src.GetType().GetMethod("get_Count");
                MethodInfo gi = src.GetType().GetMethod("get_Item");
                if (gc == null || gi == null) { err = "src_shape"; return null; }
                int n = Convert.ToInt32(gc.Invoke(src, null));
                for (int i = 0; i < n; i++)
                {
                    object item = null;
                    try { item = gi.Invoke(src, new object[] { i }); } catch { continue; }
                    if (item == null) continue;
                    if (elem != null) item = CastObject(item, elem) ?? TryCastTo(item, elem) ?? item;
                    add.Invoke(dst, new[] { item });
                }
                return dst;
            }
            catch (Exception e)
            {
                err = "ex_" + (e.InnerException ?? e).GetType().Name;
                return null;
            }
        }

        private static bool InvokeRestoreWith(object restorer, MethodInfo m, object placeSrc,
            object customSrc, out string err)
        {
            err = null;
            try
            {
                ParameterInfo[] ps = m.GetParameters();
                Type pt0 = ps[0].ParameterType;
                Type pt1 = ps[1].ParameterType;
                Type pt2 = ps[2].ParameterType;
                Type T0 = pt0.IsGenericType ? pt0.GetGenericArguments()[0] : null;
                Type T1 = pt1.IsGenericType ? pt1.GetGenericArguments()[0] : null;

                object a0 = BuildTypedList(pt0, T0, placeSrc, out string e0);
                object a1 = BuildTypedList(pt1, T1, customSrc, out string e1);
                if (a0 == null || a1 == null)
                {
                    err = "list_build:" + (e0 ?? e1 ?? "-");
                    return false;
                }
                object a2 = null;
                string ctVia = null;
                try
                {
                    PropertyInfo np = pt2.GetProperty("None",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (np != null) { a2 = np.GetValue(null); if (a2 != null) ctVia = "none_prop"; }
                }
                catch { }
                if (a2 == null)
                {
                    try { a2 = Activator.CreateInstance(pt2); if (a2 != null) ctVia = "activator"; }
                    catch { }
                }
                if (a2 == null)
                {
                    try
                    {
                        ConstructorInfo ci = pt2.GetConstructor(Type.EmptyTypes);
                        if (ci != null) { a2 = ci.Invoke(null); if (a2 != null) ctVia = "ctor"; }
                    }
                    catch { }
                }
                if (a2 == null) { ctVia = "fail"; Log("ct_fallback=1"); }
                Log("ct_via=" + ctVia);
                object a3 = false;

                Log("exp_restore args p0=" + (pt0.FullName ?? pt0.Name) +
                    " a0=" + FullType(a0) + " p1=" + (pt1.FullName ?? pt1.Name) +
                    " a1=" + FullType(a1) + " p2=" + (pt2.FullName ?? pt2.Name) +
                    " a2=" + FullType(a2) + " p3=" +
                    (ps[3].ParameterType.FullName ?? ps[3].ParameterType.Name) +
                    " a3=" + FullType(a3));
                try
                {
                    m.Invoke(restorer, new[] { a0, a1, a2, a3 });
                    return true;
                }
                catch (Exception e)
                {
                    err = ShortMsg(e, 200);
                    Log("exp_restore fail1 err=" + err);
                    return false;
                }
            }
            catch (Exception e)
            {
                err = ShortMsg(e, 200);
                return false;
            }
        }

        /// <summary>SP8-exp8: typed-arg invoke with orig-list fallback.</summary>
        public static bool ExpInvokeRestore(object placeList, object customList, object origList,
            out string via, out string err)
        {
            via = null;
            err = null;
            object restorer = null;
            bool useMap = false;
            try
            {
                Type concrete = T("RoomItemObjectRestorer");
                Type iface = T("IRoomItemObjectRestorer");
                if (concrete != null)
                {
                    try { restorer = Resolve(concrete); } catch { }
                    if (restorer != null) via = "concrete";
                }
                if (restorer == null && iface != null)
                {
                    object proxy = null;
                    try { proxy = Resolve(iface); } catch { }
                    if (proxy != null)
                    {
                        object typed = null;
                        if (concrete != null)
                        {
                            try { typed = Retype(proxy, concrete); } catch { }
                        }
                        if (typed != null) { restorer = typed; via = "retype"; }
                        else { restorer = proxy; via = "iface_map"; useMap = true; }
                    }
                }
                if (restorer == null) { err = "restorer_null"; return false; }

                MethodInfo m = FindRestoreMethod(restorer, T("IRoomItemObjectRestorer"), useMap);
                if (m == null)
                {
                    int nRestore = 0;
                    var names = new List<string>();
                    try
                    {
                        foreach (MethodInfo x in restorer.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (x.Name.IndexOf("Restore", StringComparison.Ordinal) >= 0) nRestore++;
                            if (names.Count < 5) names.Add(x.Name);
                        }
                    }
                    catch { }
                    err = "method_missing";
                    Log("exp_restore ok=0 err=method_missing restorer_type=" +
                        restorer.GetType().Name + " nRestore=" + nRestore +
                        " names=" + string.Join("|", names.ToArray()));
                    return false;
                }

                if (InvokeRestoreWith(restorer, m, placeList, customList, out string e1))
                {
                    try { Log("exp_restore via=" + via + " decl=" + m.DeclaringType.Name); } catch { }
                    return true;
                }
                string e2 = null;
                if (origList != null &&
                    InvokeRestoreWith(restorer, m, origList, customList, out e2))
                {
                    via = "orig_list";
                    try { Log("exp_restore via=orig_list ok=1 decl=" + m.DeclaringType.Name); }
                    catch { }
                    return true;
                }
                err = e1 ?? "invoke_fail";
                try { Log("exp_restore via=orig_list ok=0 err=" + (e2 ?? "-")); } catch { }
                return false;
            }
            catch (Exception e)
            {
                err = ShortMsg(e, 200);
                return false;
            }
        }

        /// <summary>P2-p4: cell count for the list-present check (read-only).</summary>
        public static int RoomSlotCellCount() { return CountRoomSlotCells(); }

        private static int CountRoomListCanvases()
        {
            int n = 0;
            try
            {
                Type ct = T("Canvas");
                if (ct == null) return 0;
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(ct));
                if (arr == null) return 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    string nm = null;
                    try
                    {
                        UnityEngine.Component c = o.TryCast<UnityEngine.Component>();
                        var go = c == null ? null : c.gameObject;
                        nm = go == null ? null : go.name;
                    }
                    catch { }
                    if (string.IsNullOrEmpty(nm)) continue;
                    string low = nm.ToLowerInvariant();
                    if (low.IndexOf("selectroomslot", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("roomslotlist", StringComparison.Ordinal) >= 0)
                        n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>P2-p3: true when the select-room-slot list is already present (scene or cells).</summary>
        public static bool HasRoomSlotListUi()
        {
            try
            {
                if (CountRoomSlotCells() > 0) return true;
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = 0; i < c; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    if (sc.name != null &&
                        sc.name.IndexOf("SelectRoomSlot", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>P2-p: read-only scene/probe line (no active-scene-only assumptions).</summary>
        public static void LogUiProbe(int t)
        {
            try
            {
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                var act = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                string scenes = "";
                string handles = "";
                for (int i = 0; i < c; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.IsValid()) continue;
                    scenes += sc.name + ":" + sc.handle +
                              (sc.handle == act.handle ? ":A" : "") + "|";
                    handles += sc.handle + ",";
                }
                Log("ui_probe t=" + t + " scenes=" + (scenes.Length == 0 ? "-" : scenes) +
                    " active=" + (act.IsValid() ? act.name : "-") +
                    " handles=" + (handles.Length == 0 ? "-" : handles.TrimEnd(',')) +
                    " cells=" + CountRoomSlotCells() +
                    " canvases=" + CountRoomListCanvases());
            }
            catch { }
        }

        /// <summary>P2-p: directly invoke the official select-room-slot scene loader (no unload, no write).</summary>
        public static bool TrySlotLoaderX(out string via, out string err)
        {
            via = "-";
            err = null;
            try
            {
                object seq = null;
                string seqVia = null;
                string[] seqTypes = { "RoomSceneInstaller", "RoomSceneSequenceInstaller" };
                // pass 0: installers inside loaded S_RoomScene; pass 1: any installer
                for (int pass = 0; pass < 2 && seq == null; pass++)
                {
                    for (int i = 0; i < seqTypes.Length && seq == null; i++)
                    {
                        Type it = T(seqTypes[i]);
                        if (it == null) continue;
                        var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                            Il2CppInterop.Runtime.Il2CppType.From(it));
                        for (int k = 0; arr != null && k < arr.Length && seq == null; k++)
                        {
                            UnityEngine.Object o = null;
                            try { o = arr[k]; } catch { continue; }
                            if (o == null) continue;
                            string scn = SceneNameOf(o);
                            bool inRoomScene = string.Equals(scn, "S_RoomScene",
                                StringComparison.Ordinal);
                            if (pass == 0 && !inRoomScene) continue;
                            object sq = null;
                            try { TryReadField(o, it, "_sceneSequence", out sq, out _); }
                            catch { sq = null; }
                            if (sq == null) continue;
                            seq = sq;
                            seqVia = seqTypes[i] + (inRoomScene ? "/room" : "/other");
                        }
                    }
                }
                if (seq == null)
                {
                    Log("list_loader_direct ok=0 err=seq_null");
                    return false;
                }
                Type st = T("RoomSceneSequence");
                if (st != null)
                {
                    try { seq = CastObject(seq, st) ?? seq; } catch { }
                }

                object loader = null;
                try
                {
                    loader = Prop(seq, "SelectRoomSlotSceneLoader");
                    if (loader != null) via = "prop";
                }
                catch { }
                if (loader == null && st != null)
                {
                    try
                    {
                        TryReadField(seq, st, "<SelectRoomSlotSceneLoader>k__BackingField",
                            out loader, out _);
                        if (loader != null) via = "field";
                    }
                    catch { }
                }
                if (loader == null)
                {
                    err = "loader_missing seq=" + (seqVia ?? "-");
                    Log("list_loader_direct ok=0 via=- err=" + err);
                    return false;
                }

                Type iface = T("ISelectRoomSlotSceneLoader");
                MethodInfo target = null;
                if (iface != null)
                {
                    try
                    {
                        foreach (MethodInfo im in iface.GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (im.Name != "LoadSelectRoomSlotSceneAsync") continue;
                            if (im.GetParameters().Length != 2) continue;
                            target = im;
                            break;
                        }
                    }
                    catch { }
                    if (target != null)
                    {
                        try
                        {
                            var map = loader.GetType().GetInterfaceMap(iface);
                            for (int i = 0; i < map.InterfaceMethods.Length; i++)
                            {
                                if (!string.Equals(map.InterfaceMethods[i].Name,
                                        "LoadSelectRoomSlotSceneAsync", StringComparison.Ordinal))
                                    continue;
                                if (map.InterfaceMethods[i].GetParameters().Length != 2) continue;
                                target = map.TargetMethods[i];
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (target == null)
                {
                    foreach (MethodInfo x in loader.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x.Name != "LoadSelectRoomSlotSceneAsync") continue;
                        if (x.GetParameters().Length != 2) continue;
                        target = x;
                        break;
                    }
                }
                if (target == null)
                {
                    err = "method_missing";
                    Log("list_loader_direct ok=0 via=" + via + " err=" + err);
                    return false;
                }

                Type tct = T("UniTaskCompletionSource");
                object close = tct == null ? null : Activator.CreateInstance(tct);
                if (close == null)
                {
                    err = "tcs_missing";
                    Log("list_loader_direct ok=0 via=" + via + " err=" + err);
                    return false;
                }
                object ct = NewInteropCt() ?? (object)System.Threading.CancellationToken.None;
                ParameterInfo[] ps = target.GetParameters();
                object[] av = { close, ct };
                for (int i = 0; i < av.Length; i++)
                {
                    if (av[i] != null && i < ps.Length && !ps[i].ParameterType.IsInstanceOfType(av[i]))
                        av[i] = TryCastTo(av[i], ps[i].ParameterType) ?? av[i];
                }
                target.Invoke(loader, av);
                Log("list_loader_direct ok=1 via=" + via + " seq=" + (seqVia ?? "-") +
                    " method=" + target.Name + " decl=" + target.DeclaringType.Name);
                return true;
            }
            catch (Exception e)
            {
                Exception inx = e.InnerException ?? e;
                err = inx.GetType().Name + ":" + inx.Message;
                Log("list_loader_direct ok=0 via=" + via + " err=" + err);
                return false;
            }
        }

        private static bool _roomListProbeLogged;

        /// <summary>P2-n: click the official "room list" button inside S_RoomScene.</summary>
        public static bool ClickRoomListButton(out string name, out string path)
        {
            name = null;
            path = null;
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = UnityEngine.Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(bt));
                if (arr == null) return false;
                var hits = new List<UnityEngine.UI.Button>();
                var names = new List<string>();
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    UnityEngine.UI.Button b = null;
                    try { b = o.TryCast<UnityEngine.UI.Button>(); } catch { }
                    if (b == null) continue;
                    UnityEngine.GameObject go = null;
                    try { go = b.gameObject; } catch { }
                    if (go == null || !go.activeInHierarchy) continue;
                    string nm = go.name ?? "";
                    string pth = null;
                    try { pth = PathOf(b); } catch { }
                    string hay = (nm + " " + (pth ?? "")).ToLowerInvariant();
                    if (hay.IndexOf("selectroomslot", StringComparison.Ordinal) < 0 &&
                        hay.IndexOf("roomlist", StringComparison.Ordinal) < 0 &&
                        hay.IndexOf("movetoselectroomslot", StringComparison.Ordinal) < 0 &&
                        hay.IndexOf("房间", StringComparison.Ordinal) < 0)
                        continue;
                    hits.Add(b);
                    if (names.Count < 5) names.Add(nm + "@" + (pth ?? "-"));
                }
                if (!_roomListProbeLogged)
                {
                    _roomListProbeLogged = true;
                    Log("room_list_btn_probe n=" + hits.Count + " names=" +
                        (names.Count == 0 ? "-" : string.Join("|", names.ToArray())));
                }
                if (hits.Count == 0) return false;
                var btn = hits[0];
                UnityEngine.GameObject g0 = null;
                try { g0 = btn.gameObject; } catch { }
                name = g0 == null ? "-" : (g0.name ?? "-");
                try { path = PathOf(btn); } catch { }
                object onClick = Prop(btn, "onClick");
                if (onClick == null) return false;
                MethodInfo inv = null;
                foreach (MethodInfo m in onClick.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                }
                if (inv == null) return false;
                inv.Invoke(onClick, null);
                return true;
            }
            catch { return false; }
        }

        public static bool PushSlotOpenX(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("MoveSelectRoomSlotRequest");
                if (rt == null) { err = "req_type_missing"; return false; }
                object req = Activator.CreateInstance(rt);
                bool ok = PushRequestMultiCore(rt, "MoveSelectRoomSlot", req, out via, out err);
                GameBridge.Log("open_select_list push=" + (ok ? 1 : 0) + " via=" + (via ?? "-") +
                    " err=" + (err ?? "-"));
                return ok;
            }
            catch (Exception e)
            {
                err = e.GetType().Name;
                GameBridge.Log("open_select_list push=0 via=- err=" + err);
                return false;
            }
        }


        /// <summary>C50: home is the active scene and HomeSceneSequence@0x2D0 is resolvable with its
        /// MoveToRoomRequestConsumer ready (the official WaitRequestSequenceAsync waiter).</summary>
        /// <summary>P1.2: resolve the official home push chain by real il2cpp fields.
        /// Consumer: installer field 0xA8 -> sequence backing field 0x50 -> property -> ReadMember.
        /// A missing consumer is NOT "ready" (that is exactly how pushes got dropped).</summary>
        private static bool ResolveHomeChain(out object consumer, out int busy,
                                             out string consumerVia, out string busyVia, out string detail)
        {
            consumer = null;
            busy = -1;
            consumerVia = "none";
            busyVia = "none";
            detail = null;
            try
            {
                if (!IsActiveScene("S_HomeScene")) { detail = "home_not_active"; return false; }
                object seq = null;
                Type it = T("HomeSceneInstaller");
                int n = 0;
                object inst = it == null ? null : FindFirst(it, out n);
                if (inst != null)
                {
                    string fvia = null;
                    TryReadField(inst, it, "_sequence", out seq, out fvia);
                    if (seq == null) seq = ReadMember(inst, "_sequence");
                }
                Type st = T("HomeSceneSequence");
                if (seq == null && st != null) seq = Resolve(st);
                if (seq == null) { detail = "seq_null installer_n=" + n; return false; }

                // 1) HomeSceneInstaller._moveToRoomRequestConsumer (0xA8)
                if (inst != null && it != null)
                {
                    object c;
                    if (TryReadField(inst, it, "_moveToRoomRequestConsumer", out c, out _) && c != null)
                    {
                        consumer = c;
                        consumerVia = "installer";
                    }
                }
                // 2) HomeSceneSequence backing field 0x50, then property, then ReadMember
                if (consumer == null && seq != null && st != null)
                {
                    object c;
                    if (TryReadField(seq, st, "<MoveToRoomRequestConsumer>k__BackingField", out c, out _) && c != null)
                    {
                        consumer = c;
                        consumerVia = "seq";
                    }
                    else if (TryReadField(seq, st, "MoveToRoomRequestConsumer", out c, out _) && c != null)
                    {
                        consumer = c;
                        consumerVia = "backing";
                    }
                    else
                    {
                        c = ReadMember(seq, "MoveToRoomRequestConsumer");
                        if (c != null) { consumer = c; consumerVia = "member"; }
                    }
                }

                if (consumer != null)
                {
                    Type ct = consumer.GetType();
                    object b;
                    if (TryReadField(consumer, ct, "_isWaitingRequest", out b, out _) && b != null)
                    {
                        try { busy = Convert.ToInt32(b); busyVia = "field"; } catch { }
                    }
                    if (busy < 0)
                    {
                        b = ReadMember(consumer, "_isWaitingRequest");
                        if (b != null)
                        {
                            try { busy = Convert.ToInt32(b); busyVia = "member"; } catch { }
                        }
                    }
                }

                detail = "seq=1 consumer=" + (consumer != null ? 1 : 0) +
                         " busy=" + (busy < 0 ? "-" : busy.ToString()) +
                         " consumer_via=" + consumerVia + " busy_via=" + busyVia +
                         " installer_n=" + n;
                return consumer != null && busy != 1;
            }
            catch (Exception e) { detail = "err:" + e.GetType().Name; return false; }
        }

        public static bool HomeSequenceReady(out string detail)
        {
            return ResolveHomeChain(out _, out _, out _, out _, out detail);
        }

        public static int LastPushAccepted = -1;
        public static string LastPushType = "-";
        public static string LastPushConsumerVia = "-";

        /// <summary>P1.4: read the consumer's wait state and pending request type. PushRequest is
        /// void, so "accepted" is inferred from _isWaitingRequest / pending request after the call.</summary>
        public static void ProbePushState(string stage, out int busy, out string reqType)
        {
            busy = -1;
            reqType = "-";
            try
            {
                ResolveHomeChain(out object consumer, out _, out string cVia, out _, out _);
                LastPushConsumerVia = cVia ?? "-";
                if (consumer == null)
                {
                    Log("push_wait stage=" + stage + " consumer=0 busy=- type=-");
                    return;
                }
                Type ct = consumer.GetType();
                object v = null;
                string via = null;

                if (!TryReadField(consumer, ct, "_isWaitingRequest", out v, out via) || v == null)
                {
                    for (Type t = ct.BaseType; t != null && v == null; t = t.BaseType)
                        if (TryReadField(consumer, t, "_isWaitingRequest", out v, out via) && v != null) break;
                }
                if (v == null) v = ReadMember(consumer, "_isWaitingRequest");
                if (v == null && ct.IsInterface)
                {
                    try
                    {
                        foreach (Type it in ct.GetInterfaces())
                        {
                            if (TryReadField(consumer, it, "_isWaitingRequest", out v, out via) && v != null) break;
                        }
                    }
                    catch { }
                }
                if (v != null) { try { busy = Convert.ToInt32(v); } catch { } }

                object cur = null;
                string[] names = { "_currentRequest", "_requestValue", "_request", "CurrentRequest" };
                foreach (string n in names)
                {
                    if (TryReadField(consumer, ct, n, out cur, out via) && cur != null) break;
                    cur = ReadMember(consumer, n);
                    if (cur != null) break;
                }
                if (cur == null)
                {
                    var fn = new List<string>();
                    try
                    {
                        foreach (FieldInfo f in ct.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            fn.Add(f.Name);
                            if (fn.Count >= 20) break;
                        }
                    }
                    catch { }
                    if (fn.Count == 0)
                    {
                        try
                        {
                            Il2CppSystem.Object io = ToIl2CppObject(consumer);
                            Il2CppSystem.Type it = Il2CppType.From(ct);
                            Il2CppSystem.Reflection.BindingFlags bf =
                                Il2CppSystem.Reflection.BindingFlags.Instance |
                                Il2CppSystem.Reflection.BindingFlags.Public |
                                Il2CppSystem.Reflection.BindingFlags.NonPublic;
                            var fs = it.GetFields(bf);
                            for (int i = 0; fs != null && i < fs.Length && fn.Count < 20; i++)
                            {
                                try { fn.Add(fs[i].Name); } catch { }
                            }
                        }
                        catch { }
                    }
                    Log("push_wait stage=" + stage + " fields=" + (fn.Count == 0 ? "-" : string.Join(",", fn.ToArray())));
                }
                reqType = cur == null ? "-" : (RawClass(cur) ?? cur.GetType().Name);
                LastPushType = reqType;
                Log("push_wait stage=" + stage + " consumer=1 busy=" + (busy < 0 ? "-" : busy.ToString()) +
                    " type=" + reqType + " via=" + (via ?? "-"));
            }
            catch (Exception e)
            {
                Log("push_wait stage=" + stage + " err=" + e.GetType().Name);
            }
        }

        /// <summary>P1.5b: no Consume/SetRequest exists, so arm the real RequestHandler by writing
        /// _isWaitingRequest = true through il2cpp (field by name; raw offset 0x12 only as fallback).</summary>
        public static unsafe bool ForceArmConsumer(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                ResolveHomeChain(out object consumer, out int busy, out string cVia, out _, out string detail);
                if (consumer == null)
                {
                    err = "consumer_null";
                    Log("consumer_force=fail reason=consumer_null " + (detail ?? "-"));
                    return false;
                }
                if (busy == 1)
                {
                    via = "already";
                    Log("consumer_force=ok via=already consumer_via=" + (cVia ?? "-"));
                    return true;
                }
                var ob = consumer as Il2CppObjectBase;
                if (ob == null || ob.Pointer == IntPtr.Zero)
                {
                    err = "not_il2cpp";
                    Log("consumer_force=fail reason=not_il2cpp");
                    return false;
                }
                IntPtr ptr = ob.Pointer;
                IntPtr klass = IL2CPP.il2cpp_object_get_class(ptr);
                IntPtr field = klass == IntPtr.Zero ? IntPtr.Zero : Il2Field(klass, "_isWaitingRequest");
                if (field != IntPtr.Zero)
                {
                    byte one = 1;
                    IL2CPP.il2cpp_field_set_value(ptr, field, &one);
                    via = "field";
                    Log("consumer_force=ok via=field consumer_via=" + (cVia ?? "-") +
                        " " + (detail ?? "-"));
                    return true;
                }
                // Research offset: mov byte[r14+0x12],1. No field metadata matched; write that byte only.
                try
                {
                    Marshal.WriteByte(ptr, 0x12, 1);
                    via = "offset";
                    Log("consumer_force=ok via=offset:0x12 consumer_via=" + (cVia ?? "-") +
                        " class=" + RawClass(consumer));
                    return true;
                }
                catch (Exception e)
                {
                    err = "offset:" + e.GetType().Name;
                }
                err = err ?? "field_missing";
                Log("consumer_force=fail reason=" + err + " class=" + RawClass(consumer));
                return false;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name;
                Log("consumer_force=fail err=" + err);
                return false;
            }
        }

        private static DateTime _accessSkipAt = DateTime.MinValue;

        private static DateTime _armLogAt = DateTime.MinValue;
        private static int _armLogState = int.MinValue;

        /// <summary>P1.5: push gate — only an armed consumer (busy == 1) can accept. busy -1/0
        /// means WaitRequestAndConsumeAsync has not entered its wait loop yet; pushing then is dropped.</summary>
        public static bool HomePushGate(out bool consumerOk, out int busy, out string detail)
        {
            bool ready = ResolveHomeChain(out object c, out busy, out string cVia, out _, out detail);
            consumerOk = c != null;
            bool armed = consumerOk && busy == 1;
            if (!armed)
            {
                int state = (consumerOk ? 1 : 0) * 10 + (busy + 1);
                if (state != _armLogState || DateTime.UtcNow >= _armLogAt)
                {
                    _armLogState = state;
                    _armLogAt = DateTime.UtcNow.AddSeconds(2);
                    Log("push_arm_wait busy=" + (busy < 0 ? "-" : busy.ToString()) +
                        " consumer=" + (consumerOk ? 1 : 0) + " via=" + (cVia ?? "-") +
                        " " + (detail ?? "-"));
                }
            }
            return armed;
        }

        /// <summary>C49: a destroyed room UI CanvasGroup + tween kill = NRE in HideWindowAsync.
        /// Returns false when the UI panel is gone (skip tween work).</summary>
        public static bool UiAliveCheck(out string detail)
        {
            detail = "-";
            try
            {
                Type t = T("CoordApplyPanelObjectView");
                if (t == null) { detail = "type_missing"; return true; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                int n = arr == null ? 0 : arr.Length;
                int alive = 0;
                for (int i = 0; i < n; i++)
                {
                    object v = null;
                    try { v = arr[i]; } catch { }
                    if (v == null) continue;
                    object go = Prop(v, "gameObject");
                    if (go == null) continue;
                    alive++;
                }
                detail = "n=" + n + " alive=" + alive;
                return n != 0 && alive > 0;
            }
            catch (Exception e) { detail = "err:" + e.GetType().Name; return true; }
        }

        /// <summary>C48: write a null to an il2cpp reference field (SetFieldIl2Cpp refuses null).</summary>
        public static unsafe bool SetFieldNull(object inst, Type declaredType, string name)
        {
            try
            {
                if (inst == null || declaredType == null) return false;
                Il2CppSystem.Object ilObj = ToIl2CppObject(inst);
                if (ilObj == null) return false;
                Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppSystem.Reflection.FieldInfo f = ilType.GetField("<" + name + ">k__BackingField", bf);
                if (f == null) f = ilType.GetField(name, bf);
                if (f == null) return false;
                IL2CPP.il2cpp_field_set_value(ilObj.Pointer, f.Pointer, (void*)IntPtr.Zero);
                object back = null;
                try { back = f.GetValue(ilObj); } catch { }
                bool ok = back == null;
                Log("setfield_null name=" + name + " ok=" + (ok ? 1 : 0));
                return ok;
            }
            catch (Exception e) { Log("setfield_null=fail name=" + name + " err=" + e.GetType().Name); return false; }
        }

        /// <summary>C46: names of loaded avatar scenes (S_AvatarTopScene/S_AvatarCustomScene/...).</summary>
        public static string LoadedAvatarScenes()
        {
            try
            {
                var names = new List<string>();
                int c = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = 0; i < c; i++)
                {
                    UnityEngine.SceneManagement.Scene s;
                    try { s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i); } catch { continue; }
                    if (!s.IsValid() || !s.isLoaded || string.IsNullOrEmpty(s.name)) continue;
                    if (s.name.IndexOf("Avatar", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!names.Contains(s.name)) names.Add(s.name);
                }
                return names.Count == 0 ? "none" : string.Join(",", names.ToArray());
            }
            catch { return "?"; }
        }

        /// <summary>C46: official unload by scene name (ICurrentSceneUnLoader.UnloadAsync), no SceneManager.</summary>

        /// <summary>C46: black-screen fallback — hide RoomScreenFaderView objects. Returns how many seen.</summary>
        public static int ClearScreenFader(out string detail)
        {
            detail = null;
            int n = 0;
            try
            {
                Type t = T("RoomScreenFaderView");
                if (t == null) { detail = "type_missing"; return 0; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                int len = arr == null ? 0 : arr.Length;
                for (int i = 0; i < len; i++)
                {
                    object v = null;
                    try { v = arr[i]; } catch { }
                    if (v == null) continue;
                    n++;
                    try
                    {
                        object go = Prop(v, "gameObject");
                        if (go != null)
                        {
                            MethodInfo sa = go.GetType().GetMethod("SetActive",
                                BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                            if (sa != null) sa.Invoke(go, new object[] { false });
                        }
                    }
                    catch { }
                }
                detail = "n=" + n;
            }
            catch (Exception e) { detail = e.GetType().Name; }
            return n;
        }

        /// <summary>T-199b: trigger the game's own reset/reload through ResetRoomRequest (no direct loader).</summary>
        public static bool ReloadViaResetRequest(out string detail)
        {
            detail = null;
            try
            {
                object seq = FindSequence();
                Type seqType = T("RoomSceneSequence");
                object writer = null;
                if (seq != null && seqType != null)
                {
                    string v;
                    if (!TryReadField(seq, seqType, "<ResetRoomRequestChannelWriter>k__BackingField", out writer, out v))
                        writer = ReadMember(seq, "ResetRoomRequestChannelWriter");
                }
                if (writer == null)
                {
                    object cfg = Resolve(T("RoomSceneConfig"));
                    if (cfg != null)
                    {
                        Type ct = cfg.GetType();
                        string v;
                        if (!TryReadField(cfg, ct, "<ResetRoomRequestChannelWriter>k__BackingField", out writer, out v))
                            writer = ReadMember(cfg, "ResetRoomRequestChannelWriter");
                    }
                }
                if (writer == null) { detail = "writer_missing"; return false; }

                Type utcs = T("UniTaskCompletionSource");
                Type reqType = T("ResetRoomRequest");
                if (utcs == null || reqType == null) { detail = "type_missing"; return false; }

                object task = Activator.CreateInstance(utcs);
                object request = Activator.CreateInstance(reqType, new[] { task });

                MethodInfo tw = null;
                foreach (MethodInfo m in writer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "TryWrite" && m.GetParameters().Length == 1) { tw = m; break; }
                }
                if (tw != null)
                {
                    object ok = tw.Invoke(writer, new[] { request });
                    bool wrote = ok is bool b && b;
                    detail = "reset_request write=" + (wrote ? 1 : 0) + " via=trywrite";
                    Log("reload_via=reset_request " + detail);
                    return wrote;
                }

                foreach (MethodInfo m in writer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "WriteAsync" && m.GetParameters().Length == 1)
                    {
                        m.Invoke(writer, new[] { request });
                        detail = "reset_request write=1 via=writeasync";
                        Log("reload_via=reset_request " + detail);
                        return true;
                    }
                }

                detail = "writer_method_missing";
                return false;
            }
            catch (Exception e)
            {
                detail = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name;
                return false;
            }
        }

        private static object MakeDefault(Type t)
        {
            try
            {
                var none = t.GetProperty("None", BindingFlags.Public | BindingFlags.Static);
                if (none != null) return none.GetValue(null);
            }
            catch { }
            try { var v = Activator.CreateInstance(t); if (v != null) return v; } catch { }
            try { var arr = Array.CreateInstance(t, 1); return arr.GetValue(0); } catch { }
            return null;
        }

        private static bool HasUnload(object target)
        {
            return target != null && FindUnload(target) != null;
        }

        private static MethodInfo FindUnload(object target)
        {
            try
            {
                foreach (MethodInfo m in target.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.GetParameters().Length == 0 && m.Name.EndsWith("Unload", StringComparison.Ordinal)) return m;
                }
            }
            catch { }
            return null;
        }

        /// <summary>T-198 v3: write host wrapper into UserRoomDataCache (memory) keyed by current UserRoomId.</summary>
        private static string CacheNameOf(object wrapper)
        {
            try
            {
                object u = wrapper == null ? null : Prop(wrapper, "UserRoomData");
                object n = u == null ? null : Prop(u, "RoomName");
                return n as string;
            }
            catch { return null; }
        }

        /// <summary>d178: how many times we injected a wrapper into UserRoomDataCache.</summary>
        public static int CachePuts;

        public static bool CachePut(int roomId, object wrapper, out object oldWrapper, out string detail)
        {
            oldWrapper = null;
            detail = null;
            try
            {
                if (wrapper == null) { detail = "wrapper_null"; return false; }
                if (roomId < 0)
                {
                    detail = "key_invalid id=" + roomId;
                    Log(detail);
                    return false;
                }
                Type ct = T("UserRoomDataCache");
                Type rt = T("IVariableReader`1");
                if (ct == null || rt == null) { detail = "cache_type_missing"; return false; }

                object reader = Resolve(rt.MakeGenericType(ct));
                if (reader == null) { detail = "cache_reader_null"; return false; }
                object typed = TryCastTo(reader, rt.MakeGenericType(ct)) ?? reader;
                object cache = null;
                try
                {
                    MethodInfo read = typed.GetType().GetMethod("Read",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (read != null) cache = read.Invoke(typed, null);
                }
                catch { }
                if (cache == null) { detail = "cache_null"; return false; }

                Type uid = T("UserRoomId");
                object key = Activator.CreateInstance(uid, new object[] { roomId });

                object dict = ReadMember(cache, "UserRooms");
                if (dict != null)
                {
                    try
                    {
                        foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name != "TryGetValue" || m.GetParameters().Length != 2) continue;
                            object[] args = { key, null };
                            object ok = m.Invoke(dict, args);
                            if (ok is bool b && b) oldWrapper = args[1];
                            break;
                        }
                    }
                    catch { }
                }

                MethodInfo add = null;
                foreach (MethodInfo m in cache.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "AddOrUpdate" && m.GetParameters().Length == 2) { add = m; break; }
                }
                if (add == null) { detail = "add_method_missing"; return false; }
                add.Invoke(cache, new[] { key, wrapper });
                CachePuts++;

                long wantPtr = PtrOf(wrapper);
                bool verify = false;
                bool same = false;
                try
                {
                    MethodInfo tg = null;
                    foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name == "TryGetValue" && m.GetParameters().Length == 2) { tg = m; break; }
                    }
                    if (tg != null)
                    {
                        object[] args = { key, null };
                        object ok = tg.Invoke(dict, args);
                        verify = ok is bool b && b && args[1] != null;
                        if (verify) same = wantPtr != 0 && PtrOf(args[1]) == wantPtr;
                    }
                }
                catch { }

                if (!verify || !same)
                {
                    // P2.0f: AddOrUpdate may leave the old wrapper; force the dictionary slot itself.
                    try
                    {
                        MethodInfo set = null;
                        foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name == "set_Item" && m.GetParameters().Length == 2) { set = m; break; }
                        }
                        if (set != null)
                        {
                            set.Invoke(dict, new[] { key, wrapper });

                        }
                        else
                        {
                            PropertyInfo pi = dict.GetType().GetProperty("Item",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (pi != null) { pi.SetValue(dict, wrapper, new object[] { key }); }
                        }
                    }
                    catch { }

                    try
                    {
                        MethodInfo tg2 = null;
                        foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name == "TryGetValue" && m.GetParameters().Length == 2) { tg2 = m; break; }
                        }
                        if (tg2 != null)
                        {
                            object[] args = { key, null };
                            object ok = tg2.Invoke(dict, args);
                            verify = ok is bool b && b && args[1] != null;
                            same = verify && wantPtr != 0 && PtrOf(args[1]) == wantPtr;
                        }
                    }
                    catch { }
                }

                string oldName = CacheNameOf(oldWrapper);
                string newName = CacheNameOf(wrapper);
                bool nameSame = string.Equals(oldName, newName, StringComparison.Ordinal);
                if (!nameSame)
                {
                    try
                    {
                        MethodInfo set2 = null;
                        foreach (MethodInfo m in dict.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name == "set_Item" && m.GetParameters().Length == 2) { set2 = m; break; }
                        }
                        if (set2 != null) set2.Invoke(dict, new[] { key, wrapper });
                        else
                        {
                            PropertyInfo pi2 = dict.GetType().GetProperty("Item",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (pi2 != null) pi2.SetValue(dict, wrapper, new object[] { key });
                        }
                        object[] a2 = { key, null };
                        foreach (MethodInfo m in dict.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name == "TryGetValue" && m.GetParameters().Length == 2) { m.Invoke(dict, a2); break; }
                        }
                        nameSame = a2[1] != null &&
                                   string.Equals(CacheNameOf(a2[1]), newName, StringComparison.Ordinal);
                    }
                    catch { }
                }
                Log("p20_cache_name old=" + (oldName ?? "-") + " new=" + (newName ?? "-") +
                    " verify=" + (nameSame ? 1 : 0));

                detail = "cache_put key=" + roomId + " id=" + roomId + " old=" + (oldWrapper != null ? 1 : 0) +
                         " verify=" + (verify ? 1 : 0) + " same=" + (same ? 1 : 0) +
                         " fallback=dict ok=" + (verify && same ? 1 : 0) +
                         " name_verify=" + (nameSame ? 1 : 0);
                Log(detail);
                if (!verify) { detail = "cache_put_verify=0 same=" + (same ? 1 : 0); return false; }
                if (!same) { detail = "cache_put_same=0"; return false; }
                return true;
            }
            catch (Exception e) { detail = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name; return false; }
        }

        /// <summary>P1.1b: read the slot back through the official repo (Load(LocalFileSlot)), so
        /// the verification never depends on SaveStore's own AES/password derivation.</summary>
        public static object RepoLoad(int slot, out string err)
        {
            err = null;
            try
            {
                object repo = RepoInstance(out string rerr);
                if (repo == null) { err = rerr; return null; }
                Type slotType = T("LocalFileSlot");
                object slotArg = null;
                try { if (slotType != null) slotArg = Activator.CreateInstance(slotType, new object[] { slot }); }
                catch { }
                if (slotArg == null) { err = "slot_arg_missing"; return null; }

                foreach (MethodInfo m in repo.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Load") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1 || !ps[0].ParameterType.IsAssignableFrom(slotType)) continue;
                    try
                    {
                        object r = m.Invoke(repo, new[] { slotArg });
                        if (r != null) return r;
                        err = "load_null";
                    }
                    catch (Exception e) { err = "load_ex:" + (e.InnerException ?? e).GetType().Name; }
                }

                Type saveType = T("RoomSaveDataV2");
                Type genOpen = T("IGenericLocalFileRepositoryWithSlot`1");
                Type genClosed = genOpen == null || saveType == null ? null : genOpen.MakeGenericType(saveType);
                if (genClosed != null)
                {
                    object typed = TryCastTo(repo, genClosed) ?? repo;
                    foreach (MethodInfo m in genClosed.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name != "Load") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length != 1 || !ps[0].ParameterType.IsAssignableFrom(slotType)) continue;
                        try
                        {
                            object r = m.Invoke(typed, new[] { slotArg });
                            if (r != null) return r;
                            err = "load_null_iface";
                        }
                        catch (Exception e) { err = "load_iface_ex:" + (e.InnerException ?? e).GetType().Name; }
                        break;
                    }
                }
                if (err == null) err = "load_method_missing";
                return null;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name;
                return null;
            }
        }

        /// <summary>P1.1b: UserRoomId.Index and LocalFileSlot.SlotId of a RoomSaveDataV2 object.</summary>
        public static int SaveRoomId(object save, out int slot)
        {
            slot = -1;
            int room = -1;
            try
            {
                object urid = Prop(save, "UserRoomId");
                object idx = urid == null ? null : Prop(urid, "Index");
                if (idx != null) room = Convert.ToInt32(idx);
                object lfs = Prop(save, "LocalFileSlot");
                object sid = lfs == null ? null : Prop(lfs, "SlotId");
                if (sid != null) slot = Convert.ToInt32(sid);
            }
            catch { }
            return room;
        }

        /// <summary>P1.1b: UserRoomDataWrapper.UserRoomData.UserRoomItemPlacementDataList count.</summary>
        public static int SaveItemCount(object save)
        {
            try
            {
                object w = Prop(save, "UserRoomDataWrapper");
                object u = w == null ? null : Prop(w, "UserRoomData");
                if (u == null) u = save; // FINAL6: accept a bare UserRoomDataV2 as well
                object list = u == null ? null : Prop(u, "UserRoomItemPlacementDataList");
                if (list is IList l) return l.Count;
                object cnt = list == null ? null : Prop(list, "Count");
                if (cnt != null) return Convert.ToInt32(cnt);
            }
            catch { }
            return -1;
        }

        // ---------- P1.1e: native il2cpp access (main path; managed reflection only for logs) ----------

        private static IntPtr Il2Class(IntPtr objPtr)
        {
            try { return objPtr == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_object_get_class(objPtr); }
            catch { return IntPtr.Zero; }
        }

        private static IntPtr Il2Field(IntPtr klass, string name)
        {
            try
            {
                for (IntPtr k = klass; k != IntPtr.Zero; k = IL2CPP.il2cpp_class_get_parent(k))
                {
                    IntPtr f = IL2CPP.il2cpp_class_get_field_from_name(k, name);
                    if (f != IntPtr.Zero) return f;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static IntPtr Il2ObjField(IntPtr objPtr, string name)
        {
            IntPtr klass = Il2Class(objPtr);
            IntPtr f = klass == IntPtr.Zero ? IntPtr.Zero : Il2Field(klass, name);
            if (f == IntPtr.Zero) return IntPtr.Zero;
            try { return IL2CPP.il2cpp_field_get_value_object(f, objPtr); }
            catch { return IntPtr.Zero; }
        }

        private static unsafe int Il2IntField(IntPtr objPtr, string name, out bool found)
        {
            found = false;
            IntPtr klass = Il2Class(objPtr);
            IntPtr f = klass == IntPtr.Zero ? IntPtr.Zero : Il2Field(klass, name);
            if (f == IntPtr.Zero) return -1;
            IntPtr buf = Marshal.AllocHGlobal(8);
            try
            {
                IL2CPP.il2cpp_field_get_value(objPtr, f, (void*)buf);
                found = true;
                return Marshal.ReadInt32(buf);
            }
            catch { return -1; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public static object FindObject(Type t)
        {
            try { return t == null ? null : FindFirst(t, out _); } catch { return null; }
        }

        public static IntPtr NativeObjectField(IntPtr objPtr, string name)
        {
            try { return Il2ObjField(objPtr, name); } catch { return IntPtr.Zero; }
        }

        public static object ManagedListFor(IntPtr listPtr, Type elementType)
        {
            try { return ManagedListWrapper(listPtr, elementType, out _); } catch { return null; }
        }

        private static object RepoInstance(out string err)
        {
            err = null;
            try
            {
                Type repoIface = T("IRoomSaveDataV2LocalFileRepository");
                object repo = repoIface != null ? Resolve(repoIface) : null;
                if (repo == null)
                {
                    Type impl = T("RoomSaveDataV2LocalFileRepository");
                    if (impl != null) repo = FindFirst(impl, out _);
                }
                if (repo == null) err = "repo_null";
                return repo;
            }
            catch (Exception e) { err = e.GetType().Name; return null; }
        }

        private static IntPtr DatasNativePtr(object repo)
        {
            try { return Il2ObjField((IntPtr)PtrOf(repo), "_datas"); }
            catch { return IntPtr.Zero; }
        }

        /// <summary>P1.1g: read-only `_size`. No native method invocation here (that crashed on
        /// List&lt;RoomSaveDataV2&gt;); a missing `_size` just reports -1.</summary>
        private static int DatasNativeCount(IntPtr listPtr)
        {
            if (listPtr == IntPtr.Zero) return -1;
            bool found;
            int n = Il2IntField(listPtr, "_size", out found);
            return found ? n : -1;
        }

        /// <summary>P1.1g: wrap the native list into the managed interop type and mutate through it.
        /// Native Add/Contains via method_from_name+runtime_invoke is forbidden (process AV).</summary>
        private static object ManagedListWrapper(IntPtr listPtr, Type elementType, out string how)
        {
            how = "miss";
            if (listPtr == IntPtr.Zero || elementType == null) return null;
            try
            {
                var obj = new Il2CppSystem.Object(listPtr);
                Type open = typeof(Il2CppSystem.Collections.Generic.List<>);
                Type closed = open.MakeGenericType(elementType);
                object typed = TryCastTo(obj, closed);
                if (typed != null) { how = "list"; return typed; }
            }
            catch (Exception e) { how = "list_ex:" + e.GetType().Name; }
            return null;
        }

        private static bool ManagedListContains(object list, object item, out bool known, out string err)
        {
            known = false;
            err = null;
            if (list == null) { err = "list_null"; return false; }
            try
            {
                foreach (MethodInfo m in list.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Contains" || m.GetParameters().Length != 1) continue;
                    object r = m.Invoke(list, new[] { item });
                    if (r is bool b) { known = true; return b; }
                    break;
                }
                err = "contains_method";
            }
            catch (Exception e) { err = "contains_ex:" + (e.InnerException ?? e).GetType().Name; }
            return false;
        }

        private static bool ManagedListAdd(object list, object item, out string err)
        {
            err = null;
            if (list == null) { err = "list_null"; return false; }
            try
            {
                foreach (MethodInfo m in list.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Add" || m.GetParameters().Length != 1) continue;
                    m.Invoke(list, new[] { item });
                    return true;
                }
                err = "add_method";
            }
            catch (Exception e) { err = "add_ex:" + (e.InnerException ?? e).GetType().Name; }
            return false;
        }

        /// <summary>P1.1g: enumerate through the managed interop IEnumerable (no native method
        /// invocation); used first for LoadAll results so a typed list never reaches raw invoke.</summary>
        private static bool ManagedEnumerate(IntPtr objPtr, int max, List<IntPtr> outp, out string how)
        {
            how = "miss";
            if (objPtr == IntPtr.Zero) return false;
            try
            {
                var obj = new Il2CppSystem.Object(objPtr);
                object ien = TryCastTo(obj, typeof(Il2CppSystem.Collections.IEnumerable));
                if (ien == null) { how = "no_ienumerable"; return false; }
                MethodInfo ge = ien.GetType().GetMethod("GetEnumerator",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (ge == null) { how = "no_getenumerator"; return false; }
                object en = ge.Invoke(ien, null);
                if (en == null) { how = "enumerator_null"; return false; }
                MethodInfo mn = en.GetType().GetMethod("MoveNext",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                PropertyInfo cur = en.GetType().GetProperty("Current",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mn == null || cur == null) { how = "enum_api"; return false; }
                how = "managed";
                for (int i = 0; i < max; i++)
                {
                    object mv = mn.Invoke(en, null);
                    if (!(mv is bool b) || !b) break;
                    object c = cur.GetValue(en);
                    long p = PtrOf(c);
                    if (p != 0) outp.Add((IntPtr)p);
                }
                return true;
            }
            catch (Exception e)
            {
                Exception ie = e.InnerException ?? e;
                how = "enum_ex:" + ie.GetType().Name;
                Log("repo_loadall miss reason=enum_ex type=" + ie.GetType().Name +
                    " message=" + (ie.Message ?? "-") +
                    " class=" + RawClass(objPtr == IntPtr.Zero ? null : new Il2CppSystem.Object(objPtr)) +
                    " ptr=0x" + objPtr.ToString("x"));
            }
            return false;
        }

        /// <summary>P1.1g: managed-only enumeration entry (kept name for callers). Native method
        /// lookup/invoke on List&lt;T&gt; is the process-AV suspect and is not used here.</summary>
        private static bool NativeEnumerate(IntPtr objPtr, int max, List<IntPtr> outp, out string how)
        {
            how = "miss";
            outp.Clear();
            if (objPtr == IntPtr.Zero) return false;
            return ManagedEnumerate(objPtr, max, outp, out how);
        }

        private static object WrapSavePtr(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            try
            {
                var obj = new Il2CppSystem.Object(p);
                Type st = T("RoomSaveDataV2");
                object typed = st == null ? null : (TryCastTo(obj, st) ?? obj);
                return typed;
            }
            catch { return null; }
        }

        private static bool RepoLoadAllPointers(out List<IntPtr> items, out string how)
        {
            items = new List<IntPtr>();
            how = "miss";
            object repo = RepoInstance(out string rerr);
            if (repo == null) { how = rerr ?? "repo_null"; return false; }

            // P1.1h: LoadAll is declared on the generic base; native method_from_name can hand back an
            // open generic method and AV. Managed reflection Invoke only — no native invoke here.
            IntPtr raw = IntPtr.Zero;
            bool found = false;
            try
            {
                foreach (MethodInfo mi in repo.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (mi.Name != "LoadAll" || mi.GetParameters().Length != 0) continue;
                    found = true;
                    object r = mi.Invoke(repo, null);
                    var rob = r as Il2CppObjectBase;
                    if (rob != null) raw = rob.Pointer;
                    break;
                }
            }
            catch (Exception e)
            {
                Exception ie = e.InnerException ?? e;
                how = "loadall_ex:" + ie.GetType().Name;
                Log("loadall_managed_ex type=" + ie.GetType().Name +
                    " message=" + (ie.Message ?? "-") +
                    " repo_class=" + RawClass(repo));
                return false;
            }
            if (!found) { how = "managed_missing"; return false; }
            if (raw == IntPtr.Zero) { how = "loadall_null"; return false; }
            return NativeEnumerate(raw, 8192, items, out how);
        }

        private static bool RepoLoadAllContains(int slot, int roomId, IntPtr savePtr,
                                                out int count, out string how)
        {
            count = -1;
            if (!RepoLoadAllPointers(out List<IntPtr> items, out how)) return false;
            count = items.Count;
            if (savePtr != IntPtr.Zero)
                for (int i = 0; i < items.Count; i++)
                    if (items[i] == savePtr) return true;
            for (int i = 0; i < items.Count; i++)
            {
                object item = WrapSavePtr(items[i]);
                if (item == null) continue;
                int rid = SaveRoomId(item, out int sid);
                if (rid == roomId && sid == slot) return true;
            }
            return false;
        }

        /// <summary>P1.1/P1.1e: register a snapshot in the official repository. `_datas` is touched
        /// through native il2cpp (field chain → Count → Contains → Add); managed reflection is a log
        /// comparison only. Success means LoadAll (or the native collection) actually sees the object.</summary>
        public static bool RepoSaveObject(object save, int slot, int roomId, out string via, out int before,
                                          out int after, out bool saveInvoked, out string err)
        {
            via = null;
            before = -1;
            after = -1;
            saveInvoked = false;
            err = null;
            if (save == null) { err = "save_null"; return false; }
            try
            {
                // Never write another room's slot: the object must already point at our target.
                int dataRoom = -1, dataSlot = -1;
                try
                {
                    object urid = Prop(save, "UserRoomId");
                    object idx = urid == null ? null : Prop(urid, "Index");
                    if (idx != null) dataRoom = Convert.ToInt32(idx);
                    object lfs = Prop(save, "LocalFileSlot");
                    object sid = lfs == null ? null : Prop(lfs, "SlotId");
                    if (sid != null) dataSlot = Convert.ToInt32(sid);
                }
                catch { }
                if (dataRoom != roomId || dataSlot != slot)
                {
                    err = "repo_slot_mismatch room=" + dataRoom + "/" + roomId +
                          " slot=" + dataSlot + "/" + slot;
                    Log("repo_slot_check=fail room=" + dataRoom + "/" + roomId +
                        " slot=" + dataSlot + "/" + slot);
                    return false;
                }
                Log("repo_slot_check=ok room=" + dataRoom + " slot=" + dataSlot);

                object repo = RepoInstance(out string rerr);
                if (repo == null) { err = rerr; return false; }
                IntPtr repoPtr = (IntPtr)PtrOf(repo);
                IntPtr savePtr = (IntPtr)PtrOf(save);
                if (repoPtr == IntPtr.Zero || savePtr == IntPtr.Zero)
                {
                    err = "ptr_zero repo=" + repoPtr + " save=" + savePtr;
                    return false;
                }

                IntPtr klass = Il2Class(repoPtr);
                Log("datas_native stage=class ok=" + (klass != IntPtr.Zero ? 1 : 0) +
                    " ptr=0x" + klass.ToString("x"));
                IntPtr datasField = klass == IntPtr.Zero ? IntPtr.Zero : Il2Field(klass, "_datas");
                Log("datas_native stage=field ok=" + (datasField != IntPtr.Zero ? 1 : 0) +
                    " ptr=0x" + datasField.ToString("x"));
                IntPtr listPtr = IntPtr.Zero;
                try
                {
                    if (datasField != IntPtr.Zero)
                        listPtr = IL2CPP.il2cpp_field_get_value_object(datasField, repoPtr);
                }
                catch { }
                Log("datas_native stage=value ok=" + (listPtr != IntPtr.Zero ? 1 : 0) +
                    " ptr=0x" + listPtr.ToString("x"));
                before = DatasNativeCount(listPtr);
                Log("datas_native stage=size ok=" + (before >= 0 ? 1 : 0) + " count=" + before);

                int managedCount = -1;
                FieldInfo mf = RepoDatasField(repo);
                if (mf != null)
                {
                    try { if (mf.GetValue(repo) is IList ml) managedCount = ml.Count; } catch { }
                }
                Log("repo_datas_field=" + (listPtr != IntPtr.Zero ? "il2cpp" :
                    (mf != null ? "reflect" : "miss")) +
                    " count=" + before + " managed=" + managedCount);

                Type saveType = save.GetType();
                Type slotType = T("LocalFileSlot");
                string invErr = null;

                foreach (MethodInfo m in repo.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Save") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    try
                    {
                        if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(saveType))
                        {
                            m.Invoke(repo, new[] { save });
                            saveInvoked = true;
                            break;
                        }
                        if (ps.Length == 2 && ps[0].ParameterType.IsAssignableFrom(saveType) &&
                            slotType != null && ps[1].ParameterType.IsAssignableFrom(slotType))
                        {
                            object slotArg = null;
                            try { slotArg = Activator.CreateInstance(slotType, new object[] { slot }); } catch { }
                            if (slotArg == null) continue;
                            m.Invoke(repo, new[] { save, slotArg });
                            saveInvoked = true;
                            break;
                        }
                    }
                    catch (Exception e) { invErr = (e.InnerException ?? e).GetType().Name; }
                }

                if (!saveInvoked)
                {
                    Type genOpen = T("IGenericLocalFileRepositoryWithSlot`1");
                    Type genClosed = genOpen == null ? null : genOpen.MakeGenericType(saveType);
                    if (genClosed != null)
                    {
                        object typed = TryCastTo(repo, genClosed) ?? repo;
                        foreach (MethodInfo m in genClosed.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (m.Name != "Save") continue;
                            ParameterInfo[] ps = m.GetParameters();
                            if (ps.Length != 1 || !ps[0].ParameterType.IsAssignableFrom(saveType)) continue;
                            try
                            {
                                m.Invoke(typed, new[] { save });
                                saveInvoked = true;
                            }
                            catch (Exception e) { invErr = (e.InnerException ?? e).GetType().Name; }
                            break;
                        }
                    }
                }

                listPtr = DatasNativePtr(repo);
                after = DatasNativeCount(listPtr);
                Log("datas_native stage=size_post ok=" + (after >= 0 ? 1 : 0) + " count=" + after);

                string wHow;
                object listWrap = ManagedListWrapper(listPtr, T("RoomSaveDataV2"), out wHow);
                bool contains = false;
                bool cKnown = false;
                string cErr = null;
                if (listWrap != null)
                {
                    contains = ManagedListContains(listWrap, save, out cKnown, out cErr);
                }
                Log("datas_native stage=contains_pre ok=" + (cKnown ? 1 : 0) +
                    " value=" + (contains ? 1 : 0) + " count=" + after +
                    " wrap=" + (wHow ?? "-") + (string.IsNullOrEmpty(cErr) ? "" : " err=" + cErr));

                Log("repo_save_invoke=" + (saveInvoked ? 1 : 0) + " slot=" + slot +
                    " datas=" + before + "/" + after +
                    " in_list=" + (cKnown ? (contains ? 1 : 0) : -1) +
                    (string.IsNullOrEmpty(invErr) ? "" : " err=" + invErr));

                via = saveInvoked ? "save" : null;
                bool contains2 = contains;
                if (listWrap == null)
                {
                    Log("datas_native=skip reason=wrapper wrap=" + (wHow ?? "-"));
                }
                else if (!contains && !(after > before))
                {
                    string addErr = null;
                    bool added = ManagedListAdd(listWrap, save, out addErr);
                    Log("datas_native stage=add ok=" + (added ? 1 : 0) + " count=" + after +
                        (string.IsNullOrEmpty(addErr) ? "" : " err=" + addErr));
                    listPtr = DatasNativePtr(repo);
                    after = DatasNativeCount(listPtr);
                    listWrap = ManagedListWrapper(listPtr, T("RoomSaveDataV2"), out wHow);
                    contains2 = listWrap != null &&
                                ManagedListContains(listWrap, save, out cKnown, out cErr);
                    Log("datas_native stage=contains_post ok=" + (cKnown ? 1 : 0) +
                        " value=" + (contains2 ? 1 : 0) + " count=" + after +
                        " wrap=" + (wHow ?? "-"));
                    Log("repo_datas_add_native=" + (added ? 1 : 0) + " slot=" + slot +
                        " before=" + before + " after=" + after +
                        " in_list=" + (cKnown ? (contains2 ? 1 : 0) : -1));
                    if (contains2 || after > before) via = "datas";
                }

                bool loadAllHas = RepoLoadAllContains(slot, roomId, savePtr, out int laCount, out string laHow);
                Log("repo_loadall_check count=" + laCount + " contains=" + (loadAllHas ? 1 : 0) +
                    " target=" + slot + "/" + roomId + " via=" + (laHow ?? "-"));
                if (loadAllHas || contains2)
                {
                    if (via == null) via = "datas";
                    return true;
                }

                err = saveInvoked ? "not_registered_after_save" : "not_registered";
                return false;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name;
                return false;
            }
        }

        /// <summary>P1.2: read-only — is the loader's slot set fixed at startup? Compares datas count,
        /// LoadAll enumeration, GetSlots enumeration and the schema capacity.</summary>
        public static void ProbeRepoCounts(int targetSlot, int targetRoomId)
        {
            try
            {
                object repo = RepoInstance(out string rerr);
                if (repo == null)
                {
                    Log("repo_counts miss reason=" + (rerr ?? "repo_null"));
                    return;
                }
                int datas = DatasNativeCount(DatasNativePtr(repo));

                int loadall = -1;
                int minSlot = -1, maxSlot = -1;
                bool hasTarget = false;
                if (RepoLoadAllPointers(out List<IntPtr> items, out string laHow))
                {
                    loadall = items.Count;
                    for (int i = 0; i < items.Count; i++)
                    {
                        object it = WrapSavePtr(items[i]);
                        if (it == null) continue;
                        int sid = SaveRoomId(it, out _);
                        if (sid < 0) continue;
                        if (minSlot < 0 || sid < minSlot) minSlot = sid;
                        if (sid > maxSlot) maxSlot = sid;
                        if (sid == targetSlot) hasTarget = true;
                    }
                    Log("loadall_visible min=" + minSlot + " max=" + maxSlot +
                        " count=" + loadall + " has_target=" + (hasTarget ? 1 : 0) +
                        " via=" + (laHow ?? "-"));
                }
                else
                {
                    Log("loadall_visible min=- max=- count=-1 has_target=0 via=" + (laHow ?? "miss"));
                }

                int getslots = ReadGetSlots(repo, out string gsList, out string gsHow);
                if (getslots >= 0) Log("getslots_visible slots=" + (gsList ?? "-"));
                else Log("getslots=miss reason=" + (gsHow ?? "miss"));

                ReadSlotSchemaTotals(out int schemaTotal, out int schemaMax, out string sHow);
                Log("repo_counts datas=" + datas + " loadall=" + loadall + " getslots=" + getslots +
                    " schema_total=" + schemaTotal + " schema_max=" + schemaMax +
                    " schema_via=" + (sHow ?? "-"));
                Log("loader_slots_fixed=" + ((loadall >= 0 && datas > loadall) ? 1 : 0) +
                    " datas=" + datas + " loadall=" + loadall + " getslots=" + getslots +
                    " target=" + targetSlot + "/" + targetRoomId);
            }
            catch (Exception e)
            {
                Log("repo_counts miss reason=ex:" + (e.InnerException ?? e).GetType().Name);
            }
        }

        /// <summary>P1.2: repo.GetSlots() through managed reflection; SlotId read from the boxed
        /// LocalFileSlot value (unbox; offset 0x10 fallback).</summary>
        private static int ReadGetSlots(object repo, out string list, out string how)
        {
            list = "-";
            how = "miss";
            try
            {
                object raw = null;
                foreach (MethodInfo mi in repo.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (mi.Name != "GetSlots" || mi.GetParameters().Length != 0) continue;
                    raw = mi.Invoke(repo, null);
                    break;
                }
                if (raw == null) { how = "method"; return -1; }
                var rob = raw as Il2CppObjectBase;
                if (rob == null) { how = "not_il2cpp"; return -1; }
                var items = new List<IntPtr>();
                if (!ManagedEnumerate(rob.Pointer, 64, items, out string ehow))
                {
                    how = ehow ?? "enum";
                    return -1;
                }
                var ids = new List<string>();
                for (int i = 0; i < items.Count; i++)
                {
                    int sid = -1;
                    try
                    {
                        IntPtr data = IL2CPP.il2cpp_object_unbox(items[i]);
                        if (data != IntPtr.Zero) sid = Marshal.ReadInt32(data);
                    }
                    catch { }
                    if (sid < 0)
                    {
                        try { sid = Marshal.ReadInt32(items[i], 0x10); } catch { }
                    }
                    if (sid >= 0) ids.Add(sid.ToString());
                }
                list = ids.Count == 0 ? "-" : string.Join(",", ids.ToArray());
                how = "managed";
                return ids.Count;
            }
            catch (Exception e)
            {
                how = "ex:" + (e.InnerException ?? e).GetType().Name;
                return -1;
            }
        }

        /// <summary>P1.2: schema totals only (no log), shared with the counts probe.</summary>
        private static void ReadSlotSchemaTotals(out int total, out int max, out string how)
        {
            total = -1;
            max = -1;
            how = "miss";
            try
            {
                Type schema = T("RoomSlotsBundleSchema");
                Type open = T("IVariableCollectionReader`1");
                if (schema == null || open == null) { how = "type"; return; }
                Type iface = open.MakeGenericType(schema);
                object reader = Resolve(iface);
                if (reader == null)
                {
                    Type seqT = T("RoomsSceneSequence");
                    object seq = seqT == null ? null : FindFirst(seqT, out _);
                    if (seq != null)
                    {
                        const string fn = "<RoomSlotsBundleSchemaCollectionReader>k__BackingField";
                        reader = ReadFieldIl2CppOnly(seq, seqT, fn) ?? ReadMember(seq, fn);
                    }
                    if (reader == null) { how = "reader_null"; return; }
                }
                object typed = TryCastTo(reader, iface) ?? reader;
                MethodInfo rae = iface.GetMethod("ReadAllElements");
                object raw = rae == null ? null : rae.Invoke(typed, null);
                if (!(raw is Il2CppObjectBase rob)) { how = "raw"; return; }
                object wrap = ManagedListWrapper(rob.Pointer, schema, out string w);
                if (wrap == null) { how = "wrap:" + (w ?? "-"); return; }
                int count = -1;
                foreach (MethodInfo m in wrap.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "get_Count" || m.GetParameters().Length != 0) continue;
                    object c = m.Invoke(wrap, null);
                    if (c != null) count = Convert.ToInt32(c);
                    break;
                }
                if (count < 0) { how = "count"; return; }
                total = 0;
                max = 0;
                for (int i = 0; i < Math.Min(count, 64); i++)
                {
                    object item = null;
                    foreach (MethodInfo m in wrap.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != "get_Item" || m.GetParameters().Length != 1) continue;
                        item = m.Invoke(wrap, new object[] { i });
                        break;
                    }
                    object no = item == null ? null : Prop(item, "NumberOfSlots");
                    if (no != null)
                    {
                        int slots = Convert.ToInt32(no);
                        total += slots;
                        if (slots > max) max = slots;
                    }
                }
                how = "managed";
            }
            catch (Exception e)
            {
                how = "ex:" + (e.InnerException ?? e).GetType().Name;
            }
        }

        /// <summary>P1.1d/e: read-only probe — what LoadAll sees (native enumeration).</summary>
        public static void ProbeRepoLoadAll(int slot, int roomId)
        {
            try
            {
                object repo = RepoInstance(out string rerr);
                if (repo == null) { Log("repo_loadall miss reason=" + (rerr ?? "repo_null")); return; }

                string mode = "miss";
                int cnt = -1;
                IntPtr listPtr = DatasNativePtr(repo);
                if (listPtr != IntPtr.Zero) { cnt = DatasNativeCount(listPtr); mode = "il2cpp"; }
                if (cnt < 0)
                {
                    FieldInfo f = RepoDatasField(repo);
                    if (f != null)
                    {
                        try
                        {
                            object v = f.GetValue(repo);
                            if (v is IList l) { cnt = l.Count; mode = "reflect"; }
                        }
                        catch { }
                    }
                }
                Log("repo_datas_field=" + mode + " count=" + cnt);

                if (!RepoLoadAllPointers(out List<IntPtr> items, out string how))
                {
                    Log("repo_loadall miss reason=" + (how ?? "loadall_null"));
                    return;
                }
                int n = items.Count;
                bool contains = false;
                for (int i = 0; i < items.Count; i++)
                {
                    object item = WrapSavePtr(items[i]);
                    if (item == null) continue;
                    int rid = SaveRoomId(item, out int sid);
                    if (sid == slot && rid == roomId) { contains = true; break; }
                }
                Log("repo_loadall count=" + n + " contains=" + (contains ? 1 : 0) +
                    " target=" + slot + "/" + roomId + " via=" + (how ?? "-"));
            }
            catch (Exception e)
            {
                Log("repo_loadall miss reason=ex:" + (e.InnerException ?? e).GetType().Name);
            }
        }

        /// <summary>P1.1d/e: read-only probe — slot bundle schema. Native struct reads for
        /// List&lt;RoomSlotsBundleSchema&gt; (NumberOfSlots @+4, IsPurchased @+0x10).</summary>
        /// <summary>TEMP-SCHEMA: raise NumberOfSlots on the richest bundle so slot+1 becomes valid.</summary>
        public static bool EnsureExtraSlot(int slot, out int oldV, out int idx)
        {
            oldV = -1;
            idx = -1;
            try
            {
                Type schema = T("RoomSlotsBundleSchema");
                Type open = T("IVariableCollectionReader`1");
                if (schema == null || open == null) { Log("schema_bump miss reason=type"); return false; }
                Type iface = open.MakeGenericType(schema);
                object reader = Resolve(iface);
                if (reader == null)
                {
                    Type seqT = T("RoomsSceneSequence");
                    object seq = seqT == null ? null : FindFirst(seqT, out _);
                    if (seq != null)
                    {
                        const string fn = "<RoomSlotsBundleSchemaCollectionReader>k__BackingField";
                        reader = ReadFieldIl2CppOnly(seq, seqT, fn) ?? ReadMember(seq, fn);
                    }
                }
                if (reader == null) { Log("schema_bump miss reason=reader"); return false; }
                object typed = TryCastTo(reader, iface) ?? reader;
                object raw = null;
                try
                {
                    MethodInfo rae = iface.GetMethod("ReadAllElements");
                    if (rae != null) raw = rae.Invoke(typed, null);
                }
                catch { }
                if (!(raw is Il2CppObjectBase rob))
                {
                    Log("schema_bump miss reason=shape");
                    return false;
                }
                string show;
                object listWrap = ManagedListWrapper(rob.Pointer, schema, out show);
                if (listWrap == null) { Log("schema_bump miss reason=wrap_" + (show ?? "?")); return false; }

                MethodInfo getItem = null, setItem = null, getCount = null;
                foreach (MethodInfo m in listWrap.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "get_Item" && m.GetParameters().Length == 1 && getItem == null) getItem = m;
                    else if (m.Name == "set_Item" && m.GetParameters().Length == 2 && setItem == null) setItem = m;
                    else if (m.Name == "get_Count" && m.GetParameters().Length == 0 && getCount == null) getCount = m;
                }
                int count = getCount == null ? -1 : Convert.ToInt32(getCount.Invoke(listWrap, null));
                if (count <= 0 || getItem == null) { Log("schema_bump miss reason=empty"); return false; }

                int best = -1, bestSlots = -1;
                for (int i = 0; i < count && i < 64; i++)
                {
                    object it = null;
                    try { it = getItem.Invoke(listWrap, new object[] { i }); } catch { continue; }
                    object no = it == null ? null : Prop(it, "NumberOfSlots");
                    int v = no == null ? 0 : Convert.ToInt32(no);
                    if (v > bestSlots) { bestSlots = v; best = i; }
                }
                if (best < 0) { Log("schema_bump miss reason=item"); return false; }
                idx = best;
                oldV = bestSlots;
                if (bestSlots >= slot + 1)
                {
                    Log("schema_bump bundle=" + best + " old=" + bestSlots + " new=" + bestSlots +
                        " ok=1 already=1");
                    return true;
                }

                object target = getItem.Invoke(listWrap, new object[] { best });
                bool set = target != null && SetProp(target, "NumberOfSlots", slot + 1);
                if (set && schema.IsValueType && setItem != null)
                    setItem.Invoke(listWrap, new object[] { best, target });
                else if (!set && setItem != null && target != null)
                {
                    SetProp(target, "NumberOfSlots", slot + 1);
                    setItem.Invoke(listWrap, new object[] { best, target });
                }

                int now = -1;
                try
                {
                    object chk = getItem.Invoke(listWrap, new object[] { best });
                    object no2 = chk == null ? null : Prop(chk, "NumberOfSlots");
                    now = no2 == null ? -1 : Convert.ToInt32(no2);
                }
                catch { }
                bool ok = now >= slot + 1;
                Log("schema_bump bundle=" + best + " old=" + bestSlots + " new=" + now +
                    " ok=" + (ok ? 1 : 0));
                return ok;
            }
            catch (Exception e)
            {
                Log("schema_bump err=" + e.GetType().Name);
                return false;
            }
        }

        /// <summary>TEMP-SCHEMA: put NumberOfSlots back on exit.</summary>
        public static bool RestoreSlotSchema(int idx, int oldV)
        {
            try
            {
                if (idx < 0 || oldV < 0) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                Type schema = T("RoomSlotsBundleSchema");
                Type open = T("IVariableCollectionReader`1");
                if (schema == null || open == null) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                Type iface = open.MakeGenericType(schema);
                object reader = Resolve(iface);
                if (reader == null)
                {
                    Type seqT = T("RoomsSceneSequence");
                    object seq = seqT == null ? null : FindFirst(seqT, out _);
                    if (seq != null)
                    {
                        const string fn = "<RoomSlotsBundleSchemaCollectionReader>k__BackingField";
                        reader = ReadFieldIl2CppOnly(seq, seqT, fn) ?? ReadMember(seq, fn);
                    }
                }
                if (reader == null) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                object typed = TryCastTo(reader, iface) ?? reader;
                object raw = null;
                try
                {
                    MethodInfo rae = iface.GetMethod("ReadAllElements");
                    if (rae != null) raw = rae.Invoke(typed, null);
                }
                catch { }
                if (!(raw is Il2CppObjectBase rob)) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                string show;
                object listWrap = ManagedListWrapper(rob.Pointer, schema, out show);
                if (listWrap == null) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                MethodInfo getItem = null, setItem = null;
                foreach (MethodInfo m in listWrap.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "get_Item" && m.GetParameters().Length == 1 && getItem == null) getItem = m;
                    else if (m.Name == "set_Item" && m.GetParameters().Length == 2 && setItem == null) setItem = m;
                }
                if (getItem == null) { Log("schema_restore old=" + oldV + " new_ok=0"); return false; }
                object target = getItem.Invoke(listWrap, new object[] { idx });
                bool set = target != null && SetProp(target, "NumberOfSlots", oldV);
                if (set && schema.IsValueType && setItem != null)
                    setItem.Invoke(listWrap, new object[] { idx, target });
                int now = -1;
                try
                {
                    object chk = getItem.Invoke(listWrap, new object[] { idx });
                    object no2 = chk == null ? null : Prop(chk, "NumberOfSlots");
                    now = no2 == null ? -1 : Convert.ToInt32(no2);
                }
                catch { }
                bool ok = now == oldV;
                Log("schema_restore old=" + oldV + " new=" + now + " new_ok=" + (ok ? 1 : 0) +
                    (ok ? "" : " schema_persist=1"));
                return ok;
            }
            catch (Exception e)
            {
                Log("schema_restore old=" + oldV + " new_ok=0 schema_persist=1 err=" + e.GetType().Name);
                return false;
            }
        }

        public static void ProbeSlotSchema()
        {
            try
            {
                Type schema = T("RoomSlotsBundleSchema");
                Type open = T("IVariableCollectionReader`1");
                if (schema == null || open == null) { Log("slot_schema miss reason=type"); return; }
                Type iface = open.MakeGenericType(schema);
                object reader = Resolve(iface);
                if (reader == null)
                {
                    Type seqT = T("RoomsSceneSequence");
                    object seq = seqT == null ? null : FindFirst(seqT, out _);
                    if (seq != null)
                    {
                        const string fn = "<RoomSlotsBundleSchemaCollectionReader>k__BackingField";
                        reader = ReadFieldIl2CppOnly(seq, seqT, fn) ?? ReadMember(seq, fn);
                    }
                    if (reader == null) { Log("slot_schema miss reason=reader_null"); return; }
                }

                object typed = TryCastTo(reader, iface) ?? reader;
                object raw = null;
                try
                {
                    MethodInfo rae = iface.GetMethod("ReadAllElements");
                    if (rae != null) raw = rae.Invoke(typed, null);
                }
                catch { }

                int bundles = 0, total = 0, purchased = 0, maxSlots = 0;
                bool any = false;
                var parts = new List<string>();

                if (raw is IEnumerable managed)
                {
                    foreach (object item in managed)
                    {
                        bundles++;
                        int slots = 0; bool bought = false;
                        try
                        {
                            object no = Prop(item, "NumberOfSlots");
                            if (no != null) slots = Convert.ToInt32(no);
                            object po = Prop(item, "IsPurchased");
                            if (po != null) bought = Convert.ToBoolean(po);
                        }
                        catch { }
                        total += slots;
                        if (bought) purchased++;
                        if (slots > maxSlots) maxSlots = slots;
                        parts.Add(slots + (bought ? "p" : ""));
                        any = true;
                        if (bundles >= 64) break;
                    }
                }
                else if (raw is Il2CppObjectBase rob)
                {
                    string show;
                    object listWrap = ManagedListWrapper(rob.Pointer, schema, out show);
                    if (listWrap == null)
                    {
                        Log("slot_schema miss reason=wrap_" + (show ?? "miss") +
                            " schema_ptr=0x" + rob.Pointer.ToString("x") +
                            " class=" + RawClass(raw) + " wrap_reason=" + (show ?? "-"));
                        object ien = TryCastTo(rob, typeof(Il2CppSystem.Collections.IEnumerable));
                        Log("slot_schema ien_cast=" + (ien != null ? 1 : 0) +
                            " ien_class=" + (ien == null ? "-" : RawClass(ien)));
                        return;
                    }
                    int count = -1;
                    try
                    {
                        foreach (MethodInfo m in listWrap.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.Name == "get_Count" && m.GetParameters().Length == 0)
                            {
                                object cnt = m.Invoke(listWrap, null);
                                if (cnt != null) count = Convert.ToInt32(cnt);
                                break;
                            }
                        }
                    }
                    catch { }
                    if (count < 0) { Log("slot_schema miss reason=count"); return; }
                    bundles = Math.Min(count, 64);
                    for (int i = 0; i < bundles; i++)
                    {
                        int slots = 0; bool bought = false;
                        try
                        {
                            object item = null;
                            foreach (MethodInfo m in listWrap.GetType().GetMethods(
                                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                            {
                                if (m.Name != "get_Item" || m.GetParameters().Length != 1) continue;
                                item = m.Invoke(listWrap, new object[] { i });
                                break;
                            }
                            object no = item == null ? null : Prop(item, "NumberOfSlots");
                            if (no != null) slots = Convert.ToInt32(no);
                            object po = item == null ? null : Prop(item, "IsPurchased");
                            if (po != null) bought = Convert.ToBoolean(po);
                        }
                        catch { }
                        total += slots;
                        if (bought) purchased++;
                        if (slots > maxSlots) maxSlots = slots;
                        parts.Add(slots + (bought ? "p" : ""));
                    }
                    any = bundles > 0;
                }

                if (!any) { Log("slot_schema miss reason=not_enumerable " + RawClass(raw)); return; }
                Log("slot_schema bundles=" + bundles + " total=" + total + " purchased=" + purchased +
                    " max_slot=" + maxSlots + " slots=" +
                    (parts.Count == 0 ? "-" : string.Join(",", parts.ToArray())));
            }
            catch (Exception e)
            {
                Log("slot_schema miss reason=ex:" + (e.InnerException ?? e).GetType().Name);
            }
        }

        private static FieldInfo RepoDatasField(object repo)
        {
            for (Type t = repo.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField("_datas",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (f != null) return f;
            }
            return null;
        }

        private static object RepoDatasList(object repo)
        {
            try { return RepoDatasField(repo)?.GetValue(repo); }
            catch { return null; }
        }

        private static int RepoDatasCount(object repo)
        {
            try
            {
                object list = RepoDatasList(repo);
                return list is IList l ? l.Count : -1;
            }
            catch { return -1; }
        }

        private static bool RepoDatasContains(object repo, object save)
        {
            try
            {
                if (!(RepoDatasList(repo) is IList l)) return false;
                for (int i = 0; i < l.Count; i++)
                    if (ReferenceEquals(l[i], save)) return true;
            }
            catch { }
            return false;
        }

        private static bool RepoDatasAdd(object repo, object save)
        {
            try
            {
                if (!(RepoDatasList(repo) is IList l)) return false;
                l.Add(save);
                return true;
            }
            catch { return false; }
        }

        /// <summary>T-198 v3: decide whether the reload reads cache or RoomViewingSceneConfig.</summary>
        public static string ProbeLoaderSource()
        {
            string src = "cache";
            bool configRoom = false;
            try
            {
                Type cfg = T("RoomViewingSceneConfig");
                if (cfg != null)
                {
                    try
                    {
                        foreach (FieldInfo f in cfg.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                        {
                            if (f.Name.IndexOf("RoomData", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                f.Name.IndexOf("UserRoom", StringComparison.OrdinalIgnoreCase) >= 0)
                            { configRoom = true; break; }
                        }
                    }
                    catch { }
                }
                if (configRoom) src = "config";
            }
            catch { }
            return src + " config_room=" + (configRoom ? 1 : 0) +
                   " config_type=" + (T("RoomViewingSceneConfig") != null ? 1 : 0);
        }

        public static int ReadRoomSceneState()
        {
            try
            {
                Type t = T("RoomSceneState");
                if (t == null) { Log("state_reader_fail at=type"); return -1; }

                Type open = T("IVariableReader`1");
                if (open != null)
                {
                    Type closed = open.MakeGenericType(t);
                    object reader = Resolve(closed);
                    if (reader != null)
                    {
                        int v = ReadStateFrom(reader, t, out string rerr);
                        if (v >= 0) { Log("state_via=di"); return v; }
                        Log("state_reader_fail at=di_read err=" + rerr);
                    }
                    else Log("state_reader_fail at=di_null");
                }

                Type inst = T("RoomSceneInstaller");
                if (inst != null)
                {
                    object comp = FindFirst(inst, out _);
                    if (comp != null)
                    {
                        object reader = ReadFieldIl2CppOnly(comp, inst, "_roomSceneStateReader");
                        if (reader != null)
                        {
                            int v = ReadStateFrom(reader, t, out string rerr);
                            if (v >= 0) { Log("state_via=field"); return v; }
                            Log("state_reader_fail at=field_read err=" + rerr);
                        }
                        else Log("state_reader_fail at=field_null");
                    }
                    else Log("state_reader_fail at=installer_missing");
                }
                Log("state_via=fail");
            }
            catch (Exception e) { Log("state_reader_fail at=exception err=" + e.GetType().Name); }
            return -1;
        }

        private static int ReadStateFrom(object reader, Type stateType, out string err)
        {
            err = null;
            try
            {
                Type open = T("IVariableReader`1");
                Type closed = open == null ? null : open.MakeGenericType(stateType);
                object typed = closed == null ? reader : (TryCastTo(reader, closed) ?? reader);
                object boxed = null;
                MethodInfo read = typed.GetType().GetMethod("Read",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (read != null) boxed = read.Invoke(typed, null);
                Log("state_read resolve=" + (reader != null ? 1 : 0) + " type=" + stateType.Name +
                    " method=" + (read != null ? 1 : 0) + " boxed=" + (boxed != null ? 1 : 0));
                if (boxed == null) { err = "read_null"; return -1; }
                object v = ReadMember(boxed, "Value") ?? boxed;
                int n = ToInt(v);
                if (n < 0)
                {
                    try
                    {
                        var ob = v as Il2CppObjectBase;
                        if (ob != null) n = Convert.ToInt32(ob.ToString());
                    }
                    catch { }
                }
                if (n < 0) err = "convert";
                return n;
            }
            catch (Exception e) { err = e.GetType().Name; return -1; }
        }

        /// <summary>T-238-412-C41: CurrentPlacedRoomItemCount reader value (read-only).</summary>
        public static bool TryReadPlacedItemCount(out int count)
        {
            count = -1;
            try
            {
                Type t = T("CurrentPlacedRoomItemCount");
                Type open = T("IVariableReader`1");
                if (t == null || open == null) return false;
                object reader = Resolve(open.MakeGenericType(t));
                if (reader == null) return false;
                object typed = TryCastTo(reader, open.MakeGenericType(t)) ?? reader;
                MethodInfo read = typed.GetType().GetMethod("Read",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                object boxed = read == null ? null : read.Invoke(typed, null);
                if (boxed == null) return false;
                object v = ReadMember(boxed, "Value") ?? boxed;
                int n = ToInt(v);
                if (n < 0)
                {
                    try
                    {
                        var ob = v as Il2CppObjectBase;
                        if (ob != null) n = Convert.ToInt32(ob.ToString());
                    }
                    catch { }
                }
                if (n < 0) return false;
                count = n;
                return true;
            }
            catch { return false; }
        }

        /// <summary>T-214: RoomSceneVariables.PlacedRoomObjectList.Count (get_Count, no IList).</summary>
        public static int PlacedRoomObjectCount(out string detail)
        {
            detail = null;
            try
            {
                if (!IsActiveScene("S_RoomScene")) { detail = "not_room"; return -1; }
                int ahp = ActiveSceneHandle();
                if (_placedCacheHandle == ahp &&
                    (DateTime.UtcNow - _placedCacheAt).TotalMilliseconds < 500)
                {
                    detail = _placedCacheDetail;
                    return _placedCache;
                }
                object vars = ResolveVarsViaInstaller(out string r);
                if (vars == null) { detail = "vars:" + r; return -1; }
                Type vt = T("RoomSceneVariables");
                if (vt != null) vars = CastObject(vars, vt);
                object list = ReadMember(vars, "PlacedRoomObjectList");
                if (list == null) { detail = "list_null"; return -1; }
                int n = CountOf(list);
                detail = "count=" + n;
                _placedCache = n;
                _placedCacheAt = DateTime.UtcNow;
                _placedCacheHandle = ahp;
                _placedCacheDetail = detail;
                return n;
            }
            catch (Exception e) { detail = e.GetType().Name; return -1; }
        }

        public static bool HasRoomSceneInstaller()
        {
            try
            {
                Type it = T("RoomSceneInstaller");
                if (it == null) return false;
                return FindFirst(it, out int n) != null && n > 0;
            }
            catch { return false; }
        }

        /// <summary>TEMP-i: read-only check whether the home sequence still holds a room-scene handler.</summary>
        public static bool HasAlreadyRoomSceneHandler()
        {
            try
            {
                object seq = FindHomeSequence();
                Type st = T("HomeSceneSequence");
                if (seq == null || st == null) return false;
                Il2CppSystem.Object ilObj = ToIl2CppObject(seq);
                Il2CppSystem.Type ilType = Il2CppType.From(st);
                if (ilObj == null || ilType == null) return false;
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppSystem.Reflection.FieldInfo f = ilType.GetField("_alreadyRoomSceneHandler", bf);
                if (f == null) return false;
                return !IsFieldNull(f, ilObj);
            }
            catch { return false; }
        }

        private static bool InvokeUnloadOn(object h)
        {
            if (h == null) return false;
            try
            {
                foreach (MethodInfo m in h.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.GetParameters().Length != 0) continue;
                    if (m.Name != "Unload" && m.Name != "UnloadAsync") continue;
                    try { m.Invoke(h, null); return true; } catch { }
                }
            }
            catch { }
            return false;
        }

        private static bool _cellProbeLogged;

        private static bool SlotNameTop(string n)
        {
            string s = (n ?? "").ToLowerInvariant();
            return s == "slotid" || s == "slot" || s == "_slot" ||
                   s == "roomid" || s == "_roomid" || s == "room_id";
        }

        private static bool SelectRoomMatches(object comp, int slot, out string dump)
        {
            dump = "";
            bool hit = false;
            try
            {
                var fs = comp.GetType().GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < fs.Length; i++)
                {
                    string fn = fs[i].Name ?? "";
                    object v = null;
                    try { v = fs[i].GetValue(comp); } catch { continue; }
                    if (v == null) continue;
                    string sv = v.ToString();
                    if (dump.Length < 400) dump += fn + "=" + sv + ";";

                    int iv;
                    if (SlotNameTop(fn) && int.TryParse(sv, out iv) && iv == slot) hit = true;

                    string low = fn.ToLowerInvariant();
                    bool container = low == "localfileslot" || low == "userroomid";
                    if (!container) continue;

                    try
                    {
                        var nf = v.GetType().GetFields(
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (nf == null || nf.Length == 0 || nf.Length >= 24) continue;
                        for (int k = 0; k < nf.Length; k++)
                        {
                            string nn = (nf[k].Name ?? "").ToLowerInvariant();
                            object nv = null;
                            try { nv = nf[k].GetValue(v); } catch { continue; }
                            if (nv == null) continue;
                            if (dump.Length < 400) dump += fn + "." + nf[k].Name + "=" + nv + ";";
                            int niv;
                            bool childSlot = nn == "slotid" || nn == "_slot" ||
                                             (low == "userroomid" && (nn == "index" || nn == "id"));
                            if (childSlot && int.TryParse(nv.ToString(), out niv) && niv == slot) hit = true;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return hit;
        }

        /// <summary>TEMP-u2: click P_RoomSlotListCell whose SelectRoom component points at the slot.</summary>
        public static bool PickSlotCellX(int slot, out string via, out string name, out string path)
        {
            via = null;
            name = null;
            path = null;
            try
            {
                string act = ActiveSceneName();
                var arr = Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(typeof(UnityEngine.GameObject)));
                int cellIdx = 0;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.GameObject go = null;
                    try { go = arr[i].TryCast<UnityEngine.GameObject>(); } catch { continue; }
                    if (go == null || !go.activeInHierarchy) continue;
                    string nm = go.name ?? "";
                    if (!nm.StartsWith("P_RoomSlotListCell", StringComparison.Ordinal)) continue;
                    string scn = "-";
                    try
                    {
                        var sc = go.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn = sc.name;
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(act) && scn != act) continue;
                    cellIdx++;

                    bool hit = false;
                    string hitType = "-";
                    string dump = "";
                    try
                    {
                        var comps = GetComponentsOn(go, typeof(UnityEngine.Component));
                        if (comps != null)
                        {
                            foreach (object c in EnumerateObjects(comps))
                            {
                                if (c == null) continue;
                                string tn = "";
                                try { tn = c.GetType().Name; } catch { continue; }
                                if (tn.IndexOf("SelectRoom", StringComparison.Ordinal) < 0) continue;
                                string d0;
                                bool h0 = SelectRoomMatches(c, slot, out d0);
                                if (h0) { hit = true; hitType = tn; dump = d0; }
                                else if (dump.Length == 0) dump = d0;
                            }
                        }
                    }
                    catch { }

                    if (!_cellProbeLogged && cellIdx <= 8)
                    {
                        GameBridge.Log("slotsui_cell_probe cell=" + cellIdx + " type=" + hitType +
                            " fields=" + (dump.Length == 0 ? "-" : dump));
                    }
                    if (!hit) continue;
                    if (cellIdx == 8) _cellProbeLogged = true;

                    UnityEngine.UI.Button btn = null;
                    try
                    {
                        var tr = go.transform;
                        int cc = tr == null ? 0 : tr.childCount;
                        for (int ci = 0; ci < cc && btn == null; ci++)
                        {
                            var ch = tr.GetChild(ci);
                            if (ch == null) continue;
                            var g2 = ch.gameObject;
                            if (g2 == null) continue;
                            if ((g2.name ?? "").IndexOf("CellButton", StringComparison.Ordinal) < 0) continue;
                            btn = Retype(GetComponentOn(g2, T("Button")), typeof(UnityEngine.UI.Button))
                                as UnityEngine.UI.Button;
                        }
                        if (btn == null)
                        {
                            for (int ci = 0; ci < cc && btn == null; ci++)
                            {
                                var ch = tr.GetChild(ci);
                                if (ch == null || ch.gameObject == null) continue;
                                btn = Retype(GetComponentInChildrenOn(ch.gameObject, T("Button")),
                                    typeof(UnityEngine.UI.Button)) as UnityEngine.UI.Button;
                            }
                        }
                        if (btn == null)
                            btn = Retype(GetComponentInChildrenOn(go, T("Button")),
                                typeof(UnityEngine.UI.Button)) as UnityEngine.UI.Button;
                    }
                    catch { }
                    if (btn == null)
                    {
                        GameBridge.Log("slotsui_fail reason=button_missing slot=" + slot);
                        return false;
                    }
                    object onClick = Prop(btn, "onClick");
                    if (onClick == null)
                    {
                        GameBridge.Log("slotsui_fail reason=onclick_missing slot=" + slot);
                        return false;
                    }
                    MethodInfo inv = null;
                    foreach (MethodInfo m in onClick.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                    }
                    if (inv == null)
                    {
                        GameBridge.Log("slotsui_fail reason=invoke_missing slot=" + slot);
                        return false;
                    }
                    string pth = PathOf(btn);
                    inv.Invoke(onClick, null);
                    via = "selectroom";
                    name = nm;
                    path = pth;
                    _cellProbeLogged = true;
                    GameBridge.Log("slotsui_cell slot=" + slot + " path=" + (pth ?? "-") +
                        " via=selectroom");
                    return true;
                }

                _cellProbeLogged = true;
                GameBridge.Log("slotsui_fail reason=cell_missing slot=" + slot);
                return false;
            }
            catch (Exception e)
            {
                GameBridge.Log("slotsui_fail reason=exception err=" + e.GetType().Name);
                return false;
            }
        }

        /// <summary>TEMP-r: RoomSceneSequence is not a UnityEngine.Object; read it from RoomSceneInstaller._sceneSequence.</summary>
        public static int UnloadRoomSceneHandlers(out string via, out string err)
        {
            via = null;
            err = null;
            int n = 0;
            string firstName = null;
            var seen = new List<object>();
            try
            {
                Type it = T("RoomSceneInstaller");
                if (it != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(it));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        UnityEngine.Object uo = null;
                        try { uo = arr[i]; } catch { continue; }
                        if (uo == null) continue;
                        object inst = null;
                        try { inst = Retype(uo, it); } catch { continue; }
                        if (inst == null) continue;
                        object seq = null;
                        string[] fnames = { "_sceneSequence", "sequence", "_sequence",
                            "SceneSequence", "<SceneSequence>k__BackingField" };
                        for (int fi = 0; fi < fnames.Length && seq == null; fi++)
                        {
                            try { TryReadField(inst, it, fnames[fi], out seq, out _); } catch { }
                            if (seq == null) { try { seq = Prop(inst, fnames[fi]); } catch { } }
                        }
                        if (seq == null) continue;
                        bool dup = false;
                        for (int k = 0; k < seen.Count; k++)
                            if (ReferenceEquals(seen[k], seq)) { dup = true; break; }
                        if (dup) continue;
                        seen.Add(seq);
                        if (InvokeUnloadOn(seq))
                        {
                            n++;
                            if (firstName == null)
                            {
                                try { firstName = seq.GetType().Name; } catch { }
                            }
                        }
                    }
                }
            }
            catch (Exception e) { err = e.GetType().Name; }

            if (n == 0)
            {
                object al = GetAlreadyRoomSceneHandler();
                if (al != null && InvokeUnloadOn(al))
                {
                    n++;
                    try { firstName = al.GetType().Name; } catch { }
                    via = "already158";
                }
            }

            if (n > 0)
            {
                via = via ?? "installer_seq";
                string head = via == "installer_seq"
                    ? "room_handler_unload ok=1 via=installer_seq"
                    : ("room_handler_unload ok=1 via=" + via);
                GameBridge.Log(head + " name=" + (firstName ?? "-") + " count=" + n +
                    " types=" + (firstName ?? "-"));
            }
            else
            {
                if (err == null) err = "no_handler";
                GameBridge.Log("room_handler_unload ok=0 err=" + err);
            }
            return n;
        }

        /// <summary>TEMP-p: read HomeSceneSequence._alreadyRoomSceneHandler (0x158) if present.</summary>
        public static object GetAlreadyRoomSceneHandler()
        {
            try
            {
                object seq = FindHomeSequence();
                Type st = T("HomeSceneSequence");
                if (seq == null || st == null) return null;
                Il2CppSystem.Object ilObj = ToIl2CppObject(seq);
                Il2CppSystem.Type ilType = Il2CppType.From(st);
                if (ilObj == null || ilType == null) return null;
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppSystem.Reflection.FieldInfo f = ilType.GetField("_alreadyRoomSceneHandler", bf);
                if (f == null) return null;
                if (IsFieldNull(f, ilObj)) return null;
                Il2CppSystem.Object v = f.GetValue(ilObj);
                return v;
            }
            catch { return null; }
        }

        /// <summary>T-204: clear HomeSceneSequence._alreadyRoomSceneHandler@0x160 so MoveToRoom loads instead of Restore.</summary>
        /// <summary>P2-m3: disabled. Never clear HomeSceneSequence._alreadyRoomSceneHandler.</summary>

        private static bool IsFieldNull(Il2CppSystem.Reflection.FieldInfo f, Il2CppSystem.Object obj)
        {
            try
            {
                Il2CppSystem.Object v = f.GetValue(obj);
                return v == null || v.Pointer == IntPtr.Zero;
            }
            catch { return false; }
        }

        /// <summary>T-206: set RoomViewingSceneConfig.RoomData = host wrapper before direct load.</summary>
        public static bool SetViewingConfigRoomData(object wrapper)
        {
            try
            {
                if (wrapper == null) return false;
                Type ct = T("RoomViewingSceneConfig");
                if (ct == null) return false;
                object cfg = Resolve(ct);
                if (cfg == null) { Log("config_room=fail resolve"); return false; }

                if (SetProp(cfg, "RoomData", wrapper)) { Log("config_room=ok via=prop"); return true; }

                try
                {
                    Il2CppSystem.Object ilObj = ToIl2CppObject(cfg);
                    Il2CppSystem.Type ilType = Il2CppType.From(ct);
                    Il2CppSystem.Reflection.BindingFlags bf =
                        Il2CppSystem.Reflection.BindingFlags.Instance |
                        Il2CppSystem.Reflection.BindingFlags.Public |
                        Il2CppSystem.Reflection.BindingFlags.NonPublic;
                    Il2CppSystem.Reflection.FieldInfo f = ilType.GetField("<RoomData>k__BackingField", bf);
                    if (f == null) f = ilType.GetField("RoomData", bf);
                    if (f != null && ilObj != null)
                    {
                        f.SetValue(ilObj, ToIl2CppObject(wrapper));
                        Log("config_room=ok via=field");
                        return true;
                    }
                }
                catch (Exception e) { Log("config_room=field_fail err=" + e.GetType().Name); }

                Log("config_room=fail");
                return false;
            }
            catch { return false; }
        }

        public static object CastObject(object o, Type t)
        {
            if (o == null || t == null) return o;
            return TryCastTo(o, t) ?? o;
        }

        public static string ClassName(object o)
        {
            return RawClass(o);
        }

        public static bool ReadFieldIl2Cpp(object inst, Type declaredType, string name, out object value, out string via)
        {
            return TryReadField(inst, declaredType, name, out value, out via);
        }

        public static bool SetFieldIl2Cpp(object inst, string name, object value)
        {
            return SetFieldIl2Cpp(inst, inst == null ? null : inst.GetType(), name, value);
        }

        public static unsafe bool SetFieldIl2Cpp(object inst, Type declaredType, string name, object value)
        {
            try
            {
                if (inst == null || declaredType == null) return false;
                Il2CppSystem.Object ilObj = ToIl2CppObject(inst);
                Il2CppSystem.Object ilVal = ToIl2CppObject(value);
                if (ilObj == null || ilVal == null) return false;
                Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppSystem.Reflection.FieldInfo f = ilType.GetField("<" + name + ">k__BackingField", bf);
                if (f == null) f = ilType.GetField(name, bf);
                if (f == null) return false;

                // T-212: readonly backing fields ignore FieldInfo.SetValue; write natively.
                try
                {
                    IL2CPP.il2cpp_field_set_value(ilObj.Pointer, f.Pointer, (void*)ilVal.Pointer);
                    Il2CppSystem.Object back = f.GetValue(ilObj);
                    if (back != null && back.Pointer == ilVal.Pointer)
                    {
                        Log("setfield_native=ok name=" + name);
                        return true;
                    }
                    Log("setfield_native=verify_fail name=" + name);
                }
                catch (Exception e) { Log("setfield_native_fail name=" + name + " err=" + e.GetType().Name); }

                try
                {
                    f.SetValue(ilObj, ilVal);
                    return true;
                }
                catch { return false; }
            }
            catch { return false; }
        }

        public static int ConfigRoomDataCount(object cfg, out string detail)
        {
            detail = null;
            try
            {
                if (cfg == null) { detail = "cfg_null"; return -1; }
                object rd = ReadMember(cfg, "RoomData");
                if (rd == null)
                {
                    string v;
                    TryReadField(cfg, T("RoomSceneConfig"), "<RoomData>k__BackingField", out rd, out v);
                }
                if (rd == null) { detail = "roomdata_null"; return -1; }
                object list = ReadMember(rd, "UserRoomItemPlacementDataList");
                if (list == null)
                {
                    string v;
                    TryReadField(rd, T("UserRoomDataV2"), "<UserRoomItemPlacementDataList>k__BackingField", out list, out v);
                }
                if (list == null) { detail = "list_null"; return -1; }
                int n = CountOf(list);
                detail = "count=" + n;
                return n;
            }
            catch (Exception e) { detail = e.GetType().Name; return -1; }
        }

        public static bool IsEditSceneLoaded()
        {
            try
            {
                var s = UnityEngine.SceneManagement.SceneManager.GetSceneByName("S_RoomEditScene");
                if (s.IsValid() && s.isLoaded) return true;
                return !string.IsNullOrEmpty(FindEditSceneName());
            }
            catch { return false; }
        }

        /// <summary>P2.0g: official home return — IFlexibleSceneChangeRequester.RequestChangeScene&lt;HomeSceneConfig&gt;.</summary>
        public static bool RequestHomeScene(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type reqIface = T("IFlexibleSceneChangeRequester");
                Type cfg = T("HomeSceneConfig");
                if (reqIface == null || cfg == null) { err = "type_missing"; return false; }
                object req = Resolve(reqIface);
                string reqVia = "di";
                if (req == null)
                {
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type[] ts = null;
                        try { ts = a.GetTypes(); } catch { }
                        if (ts == null) continue;
                        foreach (Type t in ts)
                        {
                            if (t == null || !reqIface.IsAssignableFrom(t)) continue;
                            object inst = FindFirst(t, out _);
                            if (inst != null) { req = inst; reqVia = "scan:" + t.Name; break; }
                        }
                        if (req != null) break;
                    }
                }
                if (req == null)
                {
                    err = "requester_null";
                    Log("p20_requester=null");
                    return false;
                }
                try
                {
                    string rc0 = RawClass(req);
                    Log("p20_requester=" + rc0 + " ptr=0x" + ((IntPtr)PtrOf(req)).ToString("x") +
                        " via=" + reqVia);
                    if (rc0 != null && rc0.IndexOf("HomeSceneSequence", StringComparison.Ordinal) < 0)
                    {
                        Type hst = T("HomeSceneSequence");
                        object hs = hst == null ? null : FindFirst(hst, out _);
                        if (hs != null && reqIface.IsInstanceOfType(hs))
                        {
                            req = hs;
                            Log("p20_requester=prefer HomeSceneSequence");
                        }
                    }
                }
                catch { }

                object cfgObj = null;
                string cfgVia = "miss";
                try
                {
                    foreach (ConstructorInfo ci in cfg.GetConstructors(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        ParameterInfo[] cps = ci.GetParameters();
                        object[] args = new object[cps.Length];
                        for (int i = 0; i < cps.Length; i++)
                            args[i] = cps[i].ParameterType.IsValueType
                                ? Activator.CreateInstance(cps[i].ParameterType) : null;
                        try
                        {
                            cfgObj = ci.Invoke(args);
                            if (cfgObj != null) { cfgVia = "ctor" + cps.Length; break; }
                        }
                        catch { }
                    }
                }
                catch { }
                if (cfgObj == null) { err = "config_null"; Log("p20_home_config=fail requester=" + reqVia); return false; }
                Log("p20_home_config=ok requester=" + reqVia + " config=" + cfgVia);

                MethodInfo rm = null;
                foreach (MethodInfo m in req.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name.IndexOf("RequestChangeScene", StringComparison.Ordinal) < 0) continue;
                    Log("requester_method=" + m.Name + " generic=" + (m.IsGenericMethodDefinition ? 1 : 0) +
                        " params=" + m.GetParameters().Length);
                    if (m.IsGenericMethodDefinition && m.GetParameters().Length == 1) { rm = m; break; }
                }
                if (rm == null)
                {
                    foreach (MethodInfo m in reqIface.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name.IndexOf("RequestChangeScene", StringComparison.Ordinal) < 0) continue;
                        if (m.IsGenericMethodDefinition && m.GetParameters().Length == 1) { rm = m; break; }
                    }
                }
                if (rm != null)
                {
                    try
                    {
                        MethodInfo closed = rm.MakeGenericMethod(cfg);
                        closed.Invoke(req, new[] { cfgObj });
                        via = "flexible:HomeSceneConfig";
                        Log("p20_home_request=ok via=" + via + " method=" + rm.Name);
                        return true;
                    }
                    catch (Exception e)
                    {
                        err = "invoke:" + (e.InnerException ?? e).GetType().Name;
                        Log("p20_home_request=fail method=" + rm.Name + " err=" + err);
                    }
                }
                if (err == null) err = "method_missing";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static bool ReadVarInt(string typeName, out int val, out object raw)
        {
            val = -1;
            raw = null;
            try
            {
                Type t = T(typeName);
                Type open = T("IVariableReader`1");
                if (t == null || open == null) return false;
                Type closed = open.MakeGenericType(t);
                object reader = Resolve(closed);
                if (reader == null) return false;
                object typed = TryCastTo(reader, closed) ?? reader;
                MethodInfo read = null;
                foreach (MethodInfo m in closed.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "Read" && m.GetParameters().Length == 0) { read = m; break; }
                }
                if (read == null) return false;
                object v = read.Invoke(typed, null);
                raw = v;
                if (v == null) return false;
                if (v is int i) { val = i; return true; }
                try { val = Convert.ToInt32(v); return true; } catch { }
                return false;
            }
            catch { return false; }
        }

        /// <summary>P2.0w: one MoveRoomEditRequest push to RoomSceneSequence's consumer (managed then native).</summary>
        private static bool InvokePushRequest(object pusher, object request, out string err)
        {
            err = null;
            if (pusher == null) { err = "pusher_null"; return false; }
            Type reqType = T("MoveRoomEditRequest");
            Type pusherOpen = T("IRequestPusher`1");
            Type iface = (pusherOpen != null && reqType != null) ? pusherOpen.MakeGenericType(reqType) : null;
            object dispatch = pusher;
            bool viaIface = false;
            if (iface != null)
            {
                try { object cast = TryCastTo(pusher, iface); if (cast != null) { dispatch = cast; viaIface = true; } }
                catch { }
            }
            MethodInfo pm = null;
            if (iface != null)
            {
                try
                {
                    foreach (MethodInfo m in iface.GetMethods())
                    {
                        if (m.Name.IndexOf("PushRequest", StringComparison.Ordinal) < 0) continue;
                        if (m.GetParameters().Length != 1) continue;
                        pm = m; break;
                    }
                }
                catch { }
            }
            bool ok = false;
            if (pm != null)
            {
                try { pm.Invoke(dispatch, new[] { request }); ok = true; }
                catch (Exception e) { err = e.GetType().Name; }
            }
            if (!ok)
            {
                try
                {
                    foreach (MethodInfo m in pusher.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name.IndexOf("PushRequest", StringComparison.Ordinal) < 0) continue;
                        if (m.GetParameters().Length != 1) continue;
                        try { m.Invoke(pusher, new[] { request }); ok = true; viaIface = false; }
                        catch (Exception e) { if (err == null) err = e.GetType().Name; }
                        break;
                    }
                }
                catch (Exception e) { if (err == null) err = e.GetType().Name; }
            }
            Log("push_api iface=" + (viaIface ? 1 : 0) + " method=PushRequest ok=" + (ok ? 1 : 0) + " err=" + (err ?? "-"));
            if (!ok) { err = (err ?? "-") + " method_missing pusher_type=" + pusher.GetType().Name; return false; }
            return true;
        }

        public static void LogButtonScan()
        {
            try
            {
                Type vt = T("RoomEditButtonObjectView") ?? T("CommonButtonBehaviour") ?? T("Button");
                var arr = vt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(vt));
                int n = arr == null ? 0 : arr.Length;
                var names = new System.Collections.Generic.List<string>();
                for (int i = 0; i < n && names.Count < 5; i++)
                {
                    UnityEngine.Object uo = null;
                    try { uo = arr[i]; } catch { continue; }
                    if (uo == null) continue;
                    var c = uo as UnityEngine.Component;
                    var go = c == null ? null : c.gameObject;
                    if (go != null) names.Add(go.name ?? "-");
                }
                Log("btn_scan n=" + n + " names=" + string.Join(",", names.ToArray()));
            }
            catch { Log("btn_scan n=0 names=-"); }
        }

        public static bool PushMoveEditViaButtonPusher(out string via, out string err)
        {
            via = "button"; err = null;
            Type req = T("MoveRoomEditRequest");
            if (req == null) { err = "req_missing"; return false; }
            object request = null;
            try { request = Activator.CreateInstance(req); } catch { }
            object inst = null;
            Type bi = T("RoomEditButtonObjectInstaller");
            try
            {
                if (bi != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bi));
                    if (arr != null && arr.Length > 0) inst = arr[0];
                }
            }
            catch { }
            if (inst == null) { err = "installer_missing"; return false; }
            object pusher = null;
            try { TryReadField(inst, bi, "_moveRoomEditRequestPusher", out pusher, out _); } catch { }
            if (pusher == null) { err = "pusher_missing"; return false; }
            return InvokePushRequest(pusher, request, out err);
        }

        public static bool PushMoveEditViaDi(out string via, out string err)
        {
            via = "di"; err = null;
            Type req = T("MoveRoomEditRequest");
            if (req == null) { err = "req_missing"; return false; }
            object request = null;
            try { request = Activator.CreateInstance(req); } catch { }
            object pusher = null;
            try
            {
                Type iface = T("IRequestPusher`1");
                if (iface != null) pusher = Resolve(iface.MakeGenericType(req));
            }
            catch { }
            if (pusher == null) { err = "pusher_missing"; return false; }
            return InvokePushRequest(pusher, request, out err);
        }

        public static bool PushMoveEditViaConsumer(out string via)
        {
            via = null;
            try
            {
                object seq = ResolveSceneSequence(out string sqv2);
                if (seq == null)
                {
                    Log("edit_push_consumer seq=missing via=" + (sqv2 ?? "-"));
                    return false;
                }
                Type st = T("RoomSceneSequence");
                Type rt = T("MoveRoomEditRequest");
                if (seq == null || st == null || rt == null) return false;
                object consumer;
                if (!TryReadField(seq, st, "<MoveRoomEditRequestConsumer>k__BackingField", out consumer, out _) ||
                    consumer == null) return false;
                object req = Activator.CreateInstance(rt);
                if (TryInvokeConsumerPush(consumer, rt, req, out _, out _)) { via = "managed"; return true; }
                IntPtr ptr = (IntPtr)PtrOf(consumer);
                if (ptr != IntPtr.Zero && TryInvokeConsumerNative(ptr, out _, out _)) { via = "native"; return true; }
            }
            catch { }
            return false;
        }

        /// <summary>P2.0t: last resort — invoke IRoomEditSceneLoader.LoadRoomEditSceneAsync directly
        /// with our own channels/canvas. No self scene load/unload, no official sequence changes.</summary>
        public static bool TryDirectRoomEditLoader(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                object installer = FindActiveInstaller(out string instVia);
                Type it = T("RoomSceneInstaller");
                object loader = null;
                object canvas = null;
                if (installer != null && it != null)
                {
                    TryReadField(installer, it, "_roomEditSceneLoader", out loader, out _);
                    TryReadField(installer, it, "_roomSceneCanvasObject", out canvas, out _);
                }
                if (loader == null)
                {
                    Type lt = T("IRoomEditSceneLoader");
                    if (lt != null) loader = Resolve(lt);
                }
                if (loader == null) { err = "loader_null"; return false; }
                if (canvas == null) { err = "canvas_null"; return false; }

                Type tClose = T("UniTaskCompletionSource");
                object close = tClose == null ? null : Activator.CreateInstance(tClose);
                object chSave = MakeChannel(T("SaveRoomRequest"), out string c1);
                object chPlace = MakeChannel(T("PlaceRoomItemNotify"), out string c2);
                object chDel = MakeChannel(T("DeleteRoomItemNotify"), out string c3);
                Log("channel_src=" + c1 + "/" + c2 + "/" + c3);
                if (close == null || chSave == null || chPlace == null || chDel == null)
                {
                    err = "args_missing close=" + (close != null ? 1 : 0) +
                          " ch=" + c1 + "/" + c2 + "/" + c3;
                    return false;
                }

                object ct = NewInteropCt() ?? (object)System.Threading.CancellationToken.None;
                MethodInfo m = null;
                foreach (MethodInfo x in loader.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (x.Name != "LoadRoomEditSceneAsync") continue;
                    if (x.GetParameters().Length != 6) continue;
                    m = x;
                    break;
                }
                if (m == null) { err = "method_missing"; return false; }
                ParameterInfo[] ps = m.GetParameters();
                object[] raw = { close, chSave, chPlace, chDel, canvas, ct };
                object[] av = new object[6];
                for (int i = 0; i < 6; i++)
                {
                    object a = raw[i];
                    if (a != null && i < ps.Length && !ps[i].ParameterType.IsInstanceOfType(a))
                        a = TryCastTo(a, ps[i].ParameterType) ?? a;
                    av[i] = a;
                }
                m.Invoke(loader, av);
                via = "direct:" + (instVia ?? "-");
                Log("p20_direct_loader ok=1 via=" + via + " canvas=" +
                    (canvas is UnityEngine.Object co ? co.name : "-"));
                return true;
            }
            catch (Exception e)
            {
                err = (e.InnerException ?? e).GetType().Name + ":" + (e.InnerException ?? e).Message;
                Log("p20_direct_loader ok=0 err=" + err);
                return false;
            }
        }

        private static object FindActiveInstaller(out string via)
        {
            via = "none";
            try
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                Type it = T("RoomSceneInstaller");
                if (it == null) return null;
                foreach (object root in EnumerateObjects(scene.GetRootGameObjects()))
                {
                    var go = root as UnityEngine.GameObject;
                    if (go == null) continue;
                    foreach (object c in EnumerateObjects(GetComponentsOn(go, it)))
                    {
                        var uo = c as UnityEngine.Object;
                        if (uo == null) continue;
                        via = "active_scene";
                        return uo;
                    }
                }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(it));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object uo = null;
                    try { uo = arr[i]; } catch { continue; }
                    var comp = uo as UnityEngine.Component;
                    if (comp == null || comp.gameObject == null) continue;
                    if (comp.gameObject.scene == scene) { via = "all:active"; return uo; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>SP9-d22: public wrapper for the channel writer factory.</summary>
        public static object ChannelWriterFor(Type elementType, out string how)
        {
            return MakeChannel(elementType, out how);
        }

        private static object MakeChannel(Type elementType, out string how)
        {
            how = "method";
            if (elementType == null) { how = "type"; return null; }

            try
            {
                Type clr = Type.GetType("System.Threading.Channels.Channel, System.Threading.Channels");
                Type opts = Type.GetType("System.Threading.Channels.UnboundedChannelOptions, System.Threading.Channels");
                if (clr != null && opts != null)
                {
                    foreach (MethodInfo m in clr.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "CreateUnbounded" || !m.IsGenericMethodDefinition) continue;
                        if (m.GetParameters().Length != 1) continue;
                        object opt = Activator.CreateInstance(opts);
                        object ch = m.MakeGenericMethod(elementType).Invoke(null, new[] { opt });
                        object wr = ch == null ? null : ch.GetType().GetProperty("Writer")?.GetValue(ch);
                        if (wr != null) { how = "clr"; return wr; }
                    }
                }
            }
            catch (Exception e) { how = "clr_ex:" + (e.InnerException ?? e).GetType().Name; }

            try
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] ts = null;
                    try { ts = a.GetTypes(); } catch { }
                    if (ts == null) continue;
                    foreach (Type t in ts)
                    {
                        if (t == null || !t.Name.Contains("Channel")) continue;
                        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                        {
                            if (m.Name != "CreateUnbounded" || !m.IsGenericMethodDefinition) continue;
                            if (m.GetParameters().Length > 1) continue;
                            object arg = null;
                            if (m.GetParameters().Length == 1)
                            {
                                try
                                {
                                    Type op = m.GetParameters()[0].ParameterType;
                                    arg = Activator.CreateInstance(op);
                                }
                                catch { arg = null; }
                                if (arg == null) continue;
                            }
                            object ch = m.MakeGenericMethod(elementType).Invoke(null, arg == null ? null : new[] { arg });
                            object wr = ch == null ? null : Prop(ch, "Writer");
                            if (wr != null) { how = "scan:" + t.Name; return wr; }
                        }
                    }
                }
            }
            catch (Exception e) { how = "scan_ex:" + (e.InnerException ?? e).GetType().Name; }
            return null;
        }

        /// <summary>P2.0s: read state/gif/init right before a click.</summary>
        public static void RoomEditPreState(out int state, out int gifLoaded, out int gifCount, out int btnInit)
        {
            state = -1;
            gifLoaded = -1;
            gifCount = -1;
            btnInit = -1;
            try
            {
                if (!ReadVarInt("RoomSceneState", out state, out _))
                {
                    state = ReadRoomSceneState();
                    if (state < 0)
                    {
                        try
                        {
                            Type it = T("RoomSceneInstaller");
                            Type st = T("RoomSceneSequence");
                            object inst = it == null ? null : FindFirst(it, out _);
                            object seq = null;
                            if (inst != null && it != null)
                                TryReadField(inst, it, "_sceneSequence", out seq, out _);
                            if (seq == null && st != null) seq = FindSequence();
                            object v;
                            if (seq != null && st != null &&
                                TryReadField(seq, st, "<RoomSceneState>k__BackingField", out v, out _) && v != null)
                                state = Convert.ToInt32(v);
                        }
                        catch { }
                    }
                }
                object gifRaw = null;
                int dummy;
                if (ReadVarInt("CurrentLoadingGifCounts", out dummy, out gifRaw) && gifRaw != null)
                {
                    object gl = Prop(gifRaw, "IsGifAllLoaded");
                    if (gl is bool b) gifLoaded = b ? 1 : 0;
                    object tot = Prop(gifRaw, "TotalGifCount");
                    if (tot != null) gifCount = Convert.ToInt32(tot);
                }
                Type vt = T("RoomEditButtonObjectView");
                Type cb = T("CommonButtonBehaviour");
                if (vt != null && cb != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(vt));
                    for (int i = 0; arr != null && i < arr.Length && i < 8; i++)
                    {
                        UnityEngine.Object uo = null;
                        try { uo = arr[i]; } catch { continue; }
                        if (uo == null) continue;
                        object cbb;
                        if (!TryReadField(uo, vt, "_roomEditButton", out cbb, out _) || cbb == null) continue;
                        object initv;
                        if (TryReadField(cbb, cb, "_isInitialized", out initv, out _) && initv != null)
                        {
                            try { btnInit = Convert.ToInt32(initv); } catch { }
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        /// <summary>P2.0s: state==Default && gif ready && button initialized.</summary>
        public static bool RoomEditGate(out int state, out int gif, out int gifCount, out int init)
        {
            RoomEditPreState(out state, out gif, out gifCount, out init);
            return state == 0 && (gif == 1 || gifCount == 0) && init == 1;
        }

        /// <summary>P2.0q: official chain — RoomEditButtonObjectView._roomEditButton(0x20)
        /// -> CommonButtonBehaviour._button(0x20) -> Button.onClick.Invoke().</summary>
        /// <summary>FINAL6d: click the room-edit button owned by the picked sequence's scene (probe reports why not).</summary>
        /// <summary>FINAL8: read-only check that the picked scene's edit button can be clicked right now.</summary>


        private static bool IsUnder(Transform t, Transform root)
        {
            int guard = 0;
            while (t != null && guard++ < 48)
            {
                if (t == root) return true;
                try { t = t.parent; } catch { return false; }
            }
            return false;
        }

        /// <summary>FINAL10: ask the game to leave the room-edit scene (CloseRoomEditRequest).</summary>
        /// <summary>P2-g: ask the game to delete all sub-avatars (DynamicBone NRE source).</summary>
        public static bool PushDeleteAllSubAvatars(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("DeleteAllSubAvatarsRequest");
                if (rt == null) { err = "req_type_missing"; return false; }
                object req = Activator.CreateInstance(rt);
                bool ok = PushRequestMultiCore(rt, "DeleteAllSubAvatars", req, out via, out err);
                GameBridge.Log("subavatar_delete push=" + (ok ? 1 : 0) + " via=" + (via ?? "-") +
                    " err=" + (err ?? "-"));
                if (ok) GameBridge.Log("subavatar_delete ok=1");
                return ok;
            }
            catch (Exception e)
            {
                GameBridge.Log("subavatar_delete push=0 via=- err=" + e.GetType().Name);
                return false;
            }
        }

        public static bool PushCloseRoomEditRequest(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type rt = T("CloseRoomEditRequest");
                if (rt == null) { err = "type_missing"; return false; }
                object req = Activator.CreateInstance(rt);
                if (PushRequestMultiCore(rt, "CloseRoomEdit", req, out via, out err)) return true;
                if (string.IsNullOrEmpty(err)) err = "close_edit_push_failed";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>FINAL8d: locate the real RoomEditButtonLayout node in the active scene.</summary>
        public static bool FindEditByPath(out UnityEngine.GameObject go, out string path)
        {
            return FindEditByPath(false, out go, out path);
        }

        public static bool FindEditByPath(bool includeInactive,
            out UnityEngine.GameObject go, out string path)
        {
            go = null;
            path = null;
            try
            {
                string act = ActiveSceneName();
                var arr = Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(typeof(UnityEngine.GameObject)));
                if (arr == null) { Log("edit_btn_path found=0"); return false; }
                UnityEngine.GameObject exact = null;
                UnityEngine.GameObject contains = null;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.GameObject g0 = null;
                    try { g0 = arr[i].TryCast<UnityEngine.GameObject>(); } catch { continue; }
                    if (g0 == null || !g0.activeInHierarchy) continue;
                    string scn = "-";
                    try
                    {
                        var sc = g0.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn = sc.name;
                    }
                    catch { }
                    if (string.IsNullOrEmpty(act) || scn != act) continue;
                    string nm = g0.name ?? "";
                    if (nm == "RoomEditButtonLayout") { exact = g0; break; }
                    if (contains == null &&
                        nm.IndexOf("RoomEditButton", StringComparison.OrdinalIgnoreCase) >= 0)
                        contains = g0;
                }
                go = exact != null ? exact : contains;
                if (go != null)
                {
                    path = PathOf(go.transform);
                    Log("edit_btn_path found=1 inactive=0 name=" + (go.name ?? "-") +
                        " via=" + (exact != null ? "exact" : "contains") +
                        " path=" + (path ?? "-"));
                    return true;
                }

                if (!includeInactive) { Log("edit_btn_path found=0"); return false; }

                // SP9-d33: any scene; active preferred, inactive fallback.
                UnityEngine.GameObject exA = null, exI = null, ctA = null, ctI = null;
                string exScn = "-", ctScn = "-";
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.GameObject g0 = null;
                    try { g0 = arr[i].TryCast<UnityEngine.GameObject>(); } catch { continue; }
                    if (g0 == null) continue;
                    string scn = "-";
                    try
                    {
                        var sc = g0.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn = sc.name;
                    }
                    catch { }
                    bool actv2 = false;
                    try { actv2 = g0.activeInHierarchy; } catch { }
                    string nm = g0.name ?? "";
                    if (nm == "RoomEditButtonLayout")
                    {
                        if (actv2 && exA == null) { exA = g0; exScn = scn; }
                        else if (!actv2 && exI == null) { exI = g0; exScn = scn; }
                    }
                    else if (nm.IndexOf("RoomEditButton", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (actv2 && ctA == null) { ctA = g0; ctScn = scn; }
                        else if (!actv2 && ctI == null) { ctI = g0; ctScn = scn; }
                    }
                }
                bool isInactive = false;
                if (exA != null) { go = exA; }
                else if (ctA != null) { go = ctA; }
                else if (exI != null) { go = exI; isInactive = true; }
                else { go = ctI; isInactive = ctI != null; }
                if (go == null) { Log("edit_btn_path found=0"); return false; }
                path = PathOf(go.transform);
                string scnLog = go.name == "RoomEditButtonLayout" ? exScn : ctScn;
                if (isInactive)
                    Log("edit_btn_path found=1 inactive=1 name=" + (go.name ?? "-") +
                        " scene=" + scnLog + " path=" + (path ?? "-"));
                else
                    Log("edit_btn_path found=1 inactive=0 name=" + (go.name ?? "-") +
                        " scene=" + scnLog + " path=" + (path ?? "-"));
                return true;
            }
            catch
            {
                Log("edit_btn_path found=0 err=exception");
                return false;
            }
        }

        /// <summary>FINAL8d: click the Button inside the real RoomEditButtonLayout subtree.</summary>
        public static bool ClickEditByPath(out string path)
        {
            return ClickEditByPath(false, out path);
        }

        public static bool ClickEditByPath(bool includeInactive, out string path)
        {
            path = null;
            try
            {
                if (!FindEditByPath(includeInactive, out UnityEngine.GameObject layout, out string lpath))
                    return false;
                if (includeInactive && layout != null)
                {
                    try
                    {
                        Transform t = layout.transform;
                        int lv = 0;
                        while (t != null && lv < 8)
                        {
                            var tg = t.gameObject;
                            if (tg != null)
                            {
                                bool was = tg.activeSelf;
                                if (!was) tg.SetActive(true);
                                Log("edit_btn_activate lv=" + lv + " name=" + (tg.name ?? "-") +
                                    " was=" + (was ? 1 : 0));
                            }
                            t = t.parent;
                            lv++;
                        }
                        Log("edit_btn_activate done active=" +
                            (layout.activeInHierarchy ? 1 : 0) + " path=" + (lpath ?? "-"));
                    }
                    catch { }
                }
                UnityEngine.UI.Button pick = null;
                string bestPath = null;
                var arr = Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(typeof(UnityEngine.UI.Button)));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.UI.Button btn = null;
                    try { btn = arr[i].TryCast<UnityEngine.UI.Button>(); } catch { continue; }
                    if (btn == null) continue;
                    var go = btn.gameObject;
                    if (go == null) continue;
                    bool under = false;
                    try { under = IsUnder(go.transform, layout.transform); } catch { }
                    if (!under) continue;
                    string pth = null;
                    try { pth = PathOf(btn); } catch { }
                    bool actv = false;
                    try { actv = go.activeInHierarchy; } catch { }
                    bool good = pth != null && pth.IndexOf("CommonButton", StringComparison.Ordinal) >= 0;
                    bool bestGood = bestPath != null &&
                                    bestPath.IndexOf("CommonButton", StringComparison.Ordinal) >= 0;
                    bool bestAct = false;
                    try { bestAct = pick != null && pick.gameObject != null &&
                                   pick.gameObject.activeInHierarchy; } catch { }
                    bool take = pick == null
                        ? true
                        : (actv && !bestAct) ||
                          (actv == bestAct && good && !bestGood);
                    if (take)
                    {
                        pick = btn;
                        bestPath = pth;
                    }
                }
                if (pick == null)
                {
                    Log("auto_edit_click fail reason=no_button_in_layout path=" + (lpath ?? "-"));
                    return false;
                }
                object onClick = Prop(pick, "onClick");
                if (onClick == null)
                {
                    Log("auto_edit_click fail reason=no_onclick path=" + (bestPath ?? "-"));
                    return false;
                }
                MethodInfo inv = null;
                foreach (MethodInfo m in onClick.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                }
                if (inv == null)
                {
                    Log("auto_edit_click fail reason=no_invoke path=" + (bestPath ?? "-"));
                    return false;
                }
                inv.Invoke(onClick, null);
                path = bestPath;
                bool btnAct = false;
                try { btnAct = pick.gameObject != null && pick.gameObject.activeInHierarchy; } catch { }
                Log("edit_btn_click path=" + (bestPath ?? "-") + " btn_active=" +
                    (btnAct ? 1 : 0) + " ok=1");
                Log("auto_edit_click via=path name=" + (layout.name ?? "-") +
                    " path=" + (bestPath ?? "-"));
                return true;
            }
            catch (Exception e)
            {
                Log("auto_edit_click fail reason=exception err=" + e.GetType().Name);
                return false;
            }
        }

        private static string TextPropOf(object comp)
        {
            if (comp == null) return null;
            string[] names = { "text", "m_text", "m_Text" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    object v = Prop(comp, names[i]);
                    if (v == null) continue;
                    string sv = v.ToString();
                    if (!string.IsNullOrEmpty(sv)) return sv;
                }
                catch { }
            }
            return null;
        }

        private static string SceneLabelOf(UnityEngine.GameObject go)
        {
            try
            {
                string[] typeNames = { "Text", "TextMeshProUGUI", "TMP_Text" };
                for (int ti = 0; ti < typeNames.Length; ti++)
                {
                    Type ty = T(typeNames[ti]);
                    if (ty == null) continue;
                    try
                    {
                        var comps = GetComponentsOn(go, ty);
                        if (comps != null)
                        {
                            foreach (object c in EnumerateObjects(comps))
                            {
                                string sv = TextPropOf(c);
                                if (!string.IsNullOrEmpty(sv)) return sv;
                            }
                        }
                    }
                    catch { }
                    try
                    {
                        object one = GetComponentInChildrenOn(go, ty);
                        string s1 = TextPropOf(one);
                        if (!string.IsNullOrEmpty(s1)) return s1;
                    }
                    catch { }
                }
            }
            catch { }
            try { if (go != null && !string.IsNullOrEmpty(go.name)) return go.name; } catch { }
            return null;
        }

        private static bool LooksEdit(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string norm = s.Replace(" ", "").Replace("\n", "").Replace("\t", "");
            return norm.IndexOf("編集", StringComparison.Ordinal) >= 0 ||
                   norm.IndexOf("编辑", StringComparison.Ordinal) >= 0 ||
                   norm.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>FINAL8c: click the real edit Button in the active scene (label first, guarded pointer fallback).</summary>
        public static bool ClickEditByLabel(out string via, out string name, out string path)
        {
            via = null;
            name = null;
            path = null;
            try
            {
                string act = ActiveSceneName();
                var arr = Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(typeof(UnityEngine.UI.Button)));
                if (arr == null) return false;

                var cands = new List<UnityEngine.UI.Button>();
                var labels = new List<string>();
                var gnames = new List<string>();
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.UI.Button btn = null;
                    try { btn = arr[i].TryCast<UnityEngine.UI.Button>(); } catch { continue; }
                    if (btn == null) continue;
                    var go = btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    string scn = "-";
                    try
                    {
                        var sc = go.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn = sc.name;
                    }
                    catch { }
                    if (string.IsNullOrEmpty(act) || scn != act) continue;
                    cands.Add(btn);
                    labels.Add(SceneLabelOf(go));
                    gnames.Add(go.name ?? "-");
                }

                // read-only diagnostic (once per attempt)
                try
                {
                    string ls = "";
                    for (int i = 0; i < cands.Count && i < 6; i++)
                    {
                        string l0 = labels[i];
                        if (string.IsNullOrEmpty(l0)) l0 = gnames[i];
                        if (ls.Length > 0) ls += "|";
                        ls += l0;
                    }
                    Log("edit_btn_probe n=" + cands.Count + " labels=" + (ls.Length == 0 ? "-" : ls));
                }
                catch { }

                if (cands.Count == 0) return false;

                // 1) label / GameObject-name match: 編集 / 编辑 / Edit
                for (int i = 0; i < cands.Count; i++)
                {
                    string raw = labels[i];
                    bool hit = LooksEdit(raw) || LooksEdit(gnames[i]);
                    if (!hit) continue;
                    UnityEngine.UI.Button btn = cands[i];
                    var go = btn.gameObject;
                    object onClick = Prop(btn, "onClick");
                    if (onClick == null) continue;
                    MethodInfo inv = null;
                    foreach (MethodInfo m in onClick.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                    }
                    if (inv == null) continue;
                    string pth = PathOf(btn);
                    inv.Invoke(onClick, null);
                    via = "label";
                    name = raw ?? gnames[i];
                    path = pth;
                    Log("auto_edit_click via=label name=" + (name ?? "-") + " path=" + (pth ?? "-"));
                    return true;
                }

                // 2) guarded pointer fallback: only an edit-looking candidate, never an arbitrary one
                int pick = -1;
                for (int i = 0; i < cands.Count; i++)
                {
                    if (!(LooksEdit(labels[i]) || LooksEdit(gnames[i]))) continue;
                    pick = i;
                    break;
                }
                if (pick < 0)
                {
                    Log("auto_edit_click fail reason=no_edit_button n=" + cands.Count);
                    return false;
                }
                UnityEngine.UI.Button pb = cands[pick];
                var pgo = pb.gameObject;
                var rt = pgo.GetComponent<RectTransform>();
                if (rt == null) return false;
                Vector2 sp = RectTransformUtility.WorldToScreenPoint(null, rt.position);
                EventSystem es = EventSystem.current;
                if (es == null) return false;
                PointerEventData data = new PointerEventData(es);
                data.position = sp;
                ExecuteEvents.Execute(pgo, data, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(pgo, data, ExecuteEvents.pointerUpHandler);
                ExecuteEvents.Execute(pgo, data, ExecuteEvents.pointerClickHandler);
                via = "pointer";
                name = pgo.name;
                path = PathOf(pb);
                Log("auto_edit_click via=pointer px=" + (int)sp.x + " py=" + (int)sp.y +
                    " name=" + (pgo.name ?? "-"));
                return true;
            }
            catch (Exception e)
            {
                Log("auto_edit_click fail err=" + e.GetType().Name);
                return false;
            }
        }



        public static bool ProbeEditButtonReady(out string reason)
        {
            reason = "no_view";
            try
            {
                Type vt = T("RoomEditButtonObjectView");
                Type cb = T("CommonButtonBehaviour");
                if (vt == null || cb == null) { reason = "type_missing"; return false; }
                string seqScene = "-";
                try
                {
                    object seq = PickSequence(out _);
                    UnityEngine.Object so = seq as UnityEngine.Object;
                    if (so != null)
                    {
                        string s1 = SceneNameOf(so);
                        if (!string.IsNullOrEmpty(s1)) seqScene = s1;
                    }
                }
                catch { }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(vt));
                if (arr == null || arr.Length == 0) { reason = "no_view"; return false; }
                int activeN = 0, matchN = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object uo = null;
                    try { uo = arr[i]; } catch { continue; }
                    if (uo == null) continue;
                    var comp = uo as UnityEngine.Component;
                    var go = comp == null ? null : comp.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    activeN++;
                    string scn = "-";
                    try
                    {
                        var sc = go.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn = sc.name;
                    }
                    catch { }
                    if (seqScene != "-" && scn != seqScene) continue;
                    matchN++;
                    object cbb = null;
                    if (!TryReadField(uo, vt, "_roomEditButton", out cbb, out _) || cbb == null) continue;
                    object btn = null;
                    TryReadField(cbb, cb, "_button", out btn, out _);
                    if (btn == null)
                    {
                        var bcomp = cbb as UnityEngine.Component;
                        var bgo = bcomp == null ? null : bcomp.gameObject;
                        if (bgo != null)
                        {
                            btn = GetComponentOn(bgo, T("Button"));
                            if (btn == null) btn = GetComponentInChildrenOn(bgo, T("Button"));
                        }
                    }
                    if (btn == null) continue;
                    if (Prop(btn, "onClick") == null) continue;
                    reason = "none";
                    return true;
                }
                reason = activeN == 0 ? "all_inactive" : (matchN == 0 ? "wrong_scene" : "no_candidate");
                return false;
            }
            catch { reason = "exception"; return false; }
        }

        public static bool ClickEditButton(out string picked, out string err)
        {
            picked = null;
            err = null;
            string reason = "none";
            string seqScene = "-";
            int views = 0, activeN = 0, presenters = 0, sceneMatch = 0;
            try
            {
                Type vt = T("RoomEditButtonObjectView");
                Type cb = T("CommonButtonBehaviour");
                if (vt == null || cb == null) { err = "type_missing"; return false; }
                try
                {
                    object seq = PickSequence(out string sqLog);
                    if (!string.IsNullOrEmpty(sqLog)) Log(sqLog);
                    UnityEngine.Object so = seq as UnityEngine.Object;
                    if (so != null)
                    {
                        string s1 = SceneNameOf(so);
                        if (!string.IsNullOrEmpty(s1)) seqScene = s1;
                    }
                }
                catch { }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(vt));
                if (arr == null || arr.Length == 0)
                {
                    Log("edit_click_probe seq_scene=" + seqScene + " views=0 active=0 presenters=0" +
                        " scene_match=0 picked_scene=- reason=no_view");
                    err = "no_view";
                    return false;
                }
                views = arr.Length;
                try
                {
                    Type pt = T("RoomEditButtonObjectPresenter");
                    if (pt != null)
                    {
                        var pa = Resources.FindObjectsOfTypeAll(Il2CppType.From(pt));
                        presenters = pa == null ? 0 : pa.Length;
                    }
                }
                catch { }

                var order = new List<int>();
                var others = new List<int>();
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object uo0 = null;
                    try { uo0 = arr[i]; } catch { continue; }
                    if (uo0 == null) continue;
                    var comp0 = uo0 as UnityEngine.Component;
                    var go0 = comp0 == null ? null : comp0.gameObject;
                    if (go0 == null) continue;
                    bool active0 = go0.activeInHierarchy;
                    string scn0 = "-";
                    try
                    {
                        var sc = go0.scene;
                        if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.name)) scn0 = sc.name;
                    }
                    catch { }
                    if (active0) activeN++;
                    bool sm = seqScene != "-" && scn0 == seqScene;
                    if (sm) sceneMatch++;
                    if (active0 && sm) order.Add(i);
                    else if (active0) others.Add(i);
                }
                order.AddRange(others);

                int n = 0;
                foreach (int idx in order)
                {
                    if (n >= 8) break;
                    UnityEngine.Object uo = null;
                    try { uo = arr[idx]; } catch { continue; }
                    if (uo == null) continue;
                    var comp = uo as UnityEngine.Component;
                    var go = comp == null ? null : comp.gameObject;
                    string nm = go == null ? "-" : go.name;
                    bool active = go != null && go.activeInHierarchy;
                    string scn = "-";
                    try
                    {
                        if (go != null)
                        {
                            var sc = go.scene;
                            if (sc.IsValid() && sc.isLoaded) scn = sc.name;
                        }
                    }
                    catch { }
                    string path = PathOf(comp);
                    n++;

                    object cbb = null;
                    string fv = null;
                    bool okRead = TryReadField(uo, vt, "_roomEditButton", out cbb, out fv);
                    Log("edit_view name=" + nm + " path=" + path + " a=" + (active ? 1 : 0) +
                        " field=" + (okRead && cbb != null ? 1 : 0));
                    if (!okRead || cbb == null) continue;

                    object btn = null;
                    TryReadField(cbb, cb, "_button", out btn, out fv);
                    if (btn == null)
                    {
                        var bcomp = cbb as UnityEngine.Component;
                        var bgo = bcomp == null ? null : bcomp.gameObject;
                        string bsrc = "component";
                        if (bgo != null)
                        {
                            btn = GetComponentOn(bgo, T("Button"));
                            if (btn == null)
                            {
                                btn = GetComponentInChildrenOn(bgo, T("Button"));
                                bsrc = "children";
                            }
                        }
                        Log("button_source=" + bsrc + " name=" + nm + " got=" + (btn != null ? 1 : 0));
                    }
                    if (btn == null)
                    {
                        Log("edit_view name=" + nm + " reason=button_null via_field=" + (fv ?? "-"));
                        continue;
                    }

                    object initf = null;
                    TryReadField(cbb, cb, "_isInitialized", out initf, out _);
                    int init = -1;
                    try { if (initf != null) init = Convert.ToInt32(initf); } catch { }
                    if (init != 1)
                    {
                        bool iok = false;
                        foreach (MethodInfo mi in cbb.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (mi.Name != "InitBehaviour" || mi.GetParameters().Length != 0) continue;
                            try { mi.Invoke(cbb, null); iok = true; } catch { }
                            break;
                        }
                        Log("edit_init ok=" + (iok ? 1 : 0) + " name=" + nm + " was=" + init);
                    }

                    object onClick = Prop(btn, "onClick");
                    if (onClick == null) { Log("edit_view name=" + nm + " reason=onclick_null"); continue; }
                    MethodInfo inv = null;
                    foreach (MethodInfo m in onClick.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name == "Invoke" && m.GetParameters().Length == 0) { inv = m; break; }
                    }
                    if (inv == null) { Log("edit_view name=" + nm + " reason=invoke_missing"); continue; }
                    if (!active)
                    {
                        bool fa = false;
                        try
                        {
                            var tr = go.transform;
                            int guard = 0;
                            while (tr != null && guard++ < 16)
                            {
                                var tg = tr.gameObject;
                                if (tg != null && !tg.activeSelf) tg.SetActive(true);
                                tr = tr.parent;
                            }
                            fa = go.activeInHierarchy;
                        }
                        catch { }
                        Log("edit_button_force_active=1 name=" + nm + " path=" + path +
                            " ok=" + (fa ? 1 : 0));
                        active = fa;
                    }
                    if (!active) { Log("edit_view name=" + nm + " skip=inactive"); continue; }
                    inv.Invoke(onClick, null);
                    picked = nm;
                    Log("edit_view name=" + nm + " path=" + path + " a=1 button=1 ok=1 via=view");
                    Log("edit_click_probe seq_scene=" + seqScene + " views=" + views +
                        " active=" + activeN + " presenters=" + presenters +
                        " scene_match=" + sceneMatch + " picked_scene=" + scn + " reason=none");
                    return true;
                }
                reason = activeN == 0 ? "all_inactive" : (sceneMatch == 0 ? "wrong_scene" : "no_candidate");
                err = "no_active_view";
                Log("edit_click_probe seq_scene=" + seqScene + " views=" + views +
                    " active=" + activeN + " presenters=" + presenters +
                    " scene_match=" + sceneMatch + " picked_scene=- reason=" + reason);
                return false;
            }
            catch (Exception e)
            {
                err = (e.InnerException ?? e).GetType().Name;
                Log("edit_view ok=0 err=" + err);
                return false;
            }
        }

        /// <summary>P2.0p: diagnostic scan of all active+interactable buttons (overlay included).</summary>
        public static int ScanActiveButtons(int max)
        {
            int n = 0;
            try
            {
                Type bt = T("Button");
                if (bt == null) return 0;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                if (arr == null) return 0;
                for (int i = 0; i < arr.Length && n < max; i++)
                {
                    UnityEngine.Object uo = null;
                    try { uo = arr[i]; } catch { continue; }
                    if (uo == null) continue;
                    var comp = uo as UnityEngine.Component;
                    var go = comp == null ? null : comp.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool interactable = false;
                    try { object it = Prop(uo, "interactable"); if (it is bool b) interactable = b; } catch { }
                    if (!interactable) continue;
                    n++;
                    Log("edit_scan_active n=" + n + " path=" + PathOf(comp) +
                        " text=" + (ButtonText(comp) ?? "-") + " a=1 i=1");
                }
            }
            catch { }
            Log("edit_scan_active total=" + n);
            return n;
        }

        /// <summary>P2.0p: first TMP_Text/Text child label of a Button.</summary>
        private static string ButtonText(UnityEngine.Component comp)
        {
            try
            {
                if (comp == null) return null;
                var go = comp.gameObject;
                if (go == null) return null;
                Type tmp = T("TMP_Text");
                if (tmp != null)
                {
                    foreach (object c in EnumerateObjects(GetComponentsOn(go, tmp)))
                    {
                        object tx = Prop(c, "text");
                        string v = tx as string;
                        if (!string.IsNullOrEmpty(v)) return v;
                    }
                }
                Type txt = T("Text");
                if (txt != null)
                {
                    foreach (object c in EnumerateObjects(GetComponentsOn(go, txt)))
                    {
                        object tx = Prop(c, "text");
                        string v = tx as string;
                        if (!string.IsNullOrEmpty(v)) return v;
                    }
                }
            }
            catch { }
            return null;
        }

        private static object FindPresenterButton(UnityEngine.SceneManagement.Scene scene, Type buttonType,
                                                   out string name)
        {
            name = null;
            try
            {
                var mons = new List<object>();
                Type mb = T("MonoBehaviour");
                if (mb == null) return null;
                foreach (object root in EnumerateObjects(scene.GetRootGameObjects()))
                {
                    var go = root as UnityEngine.GameObject;
                    if (go == null) continue;
                    object comps = GetComponentsOn(go, mb);
                    foreach (object c in EnumerateObjects(comps))
                    {
                        if (c == null) continue;
                        string tn = c.GetType().Name;
                        if (tn.IndexOf("RoomEdit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tn.IndexOf("EditButton", StringComparison.OrdinalIgnoreCase) >= 0)
                            mons.Add(c);
                    }
                }
                foreach (object mon in mons)
                {
                    var comp = mon as UnityEngine.Component;
                    var cgo = comp == null ? null : comp.gameObject;
                    if (cgo == null) continue;
                    object btn = GetComponentInChildrenOn(cgo, buttonType);
                    if (btn == null) continue;
                    var uo = btn as UnityEngine.Object;
                    if (uo == null) continue;
                    var bgo = (uo as UnityEngine.Component)?.gameObject;
                    name = bgo == null ? cgo.name : bgo.name;
                    return btn;
                }
            }
            catch { }
            return null;
        }

        private static object GetComponentInChildrenOn(object go, Type t)
        {
            try
            {
                var g = go as UnityEngine.GameObject;
                if (g == null || t == null) return null;
                foreach (MethodInfo m in g.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "GetComponentInChildren") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.IsGenericMethodDefinition && ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                        return m.MakeGenericMethod(t).Invoke(g, new object[] { true });
                    if (ps.Length == 2 && ps[1].ParameterType == typeof(bool))
                    {
                        object targ = null;
                        try { targ = Il2CppType.From(t); } catch { }
                        if (targ != null) return m.Invoke(g, new[] { targ, (object)true });
                    }
                }
            }
            catch { }
            return null;
        }

        private static object GetComponentsOn(object go, Type t)
        {
            try
            {
                var g = go as UnityEngine.GameObject;
                if (g == null || t == null) return null;
                foreach (MethodInfo m in g.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "GetComponentsInChildren") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.IsGenericMethodDefinition && ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                        return m.MakeGenericMethod(t).Invoke(g, new object[] { true });
                    if (ps.Length == 2 && ps[1].ParameterType == typeof(bool))
                    {
                        object targ = null;
                        try { targ = Il2CppType.From(t); } catch { }
                        if (targ != null) return m.Invoke(g, new[] { targ, (object)true });
                    }
                }
            }
            catch { }
            return null;
        }

        private static object GetComponentOn(object go, Type t)
        {
            try
            {
                var g = go as UnityEngine.GameObject;
                if (g == null || t == null) return null;
                foreach (MethodInfo m in g.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "GetComponent") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.IsGenericMethodDefinition && ps.Length == 0)
                        return m.MakeGenericMethod(t).Invoke(g, null);
                    if (ps.Length == 1)
                    {
                        object targ = null;
                        try { targ = Il2CppType.From(t); } catch { }
                        if (targ != null) return m.Invoke(g, new[] { targ });
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>P2.0m watchdog helper: number of buttons under the room scene.</summary>
        public static int CountRoomButtons()
        {
            try
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName("S_RoomScene");
                if (!scene.IsValid() || !scene.isLoaded) return 0;
                Type bt = T("Button");
                if (bt == null) return 0;
                int n = 0;
                foreach (object root in EnumerateObjects(scene.GetRootGameObjects()))
                {
                    var go = root as UnityEngine.GameObject;
                    if (go == null) continue;
                    foreach (object c in EnumerateObjects(GetComponentsOn(go, bt)))
                    {
                        n++;
                        if (n >= 512) return n;
                    }
                }
                return n;
            }
            catch { return -1; }
        }

        /// <summary>P2.0o: scan buttons with gameObject name + parent path + state.</summary>
        public static string ScanRoomButtons(int max)
        {
            try
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName("S_RoomScene");
                if (!scene.IsValid() || !scene.isLoaded) return "n=0";
                Type bt = T("Button");
                if (bt == null) return "n=0";
                var parts = new List<string>();
                foreach (object root in EnumerateObjects(scene.GetRootGameObjects()))
                {
                    var go = root as UnityEngine.GameObject;
                    if (go == null) continue;
                    foreach (object c in EnumerateObjects(GetComponentsOn(go, bt)))
                    {
                        var uo = c as UnityEngine.Object;
                        if (uo == null) continue;
                        var comp = uo as UnityEngine.Component;
                        var bgo = comp == null ? null : comp.gameObject;
                        if (bgo == null) continue;
                        bool active = false;
                        bool interactable = false;
                        try { active = bgo.activeInHierarchy; } catch { }
                        try { object it = Prop(uo, "interactable"); if (it is bool b) interactable = b; } catch { }
                        string path = PathOf(comp);
                        parts.Add(bgo.name + "[" + path + "] a=" + (active ? 1 : 0) + " i=" + (interactable ? 1 : 0));
                        if (parts.Count >= max) break;
                    }
                    if (parts.Count >= max) break;
                }
                return "n=" + parts.Count + " " + (parts.Count == 0 ? "-" : string.Join(" | ", parts.ToArray()));
            }
            catch { return "n=err"; }
        }

        private static string PathOf(UnityEngine.Component comp)
        {
            try
            {
                var t = comp == null ? null : comp.transform;
                var names = new List<string>();
                int guard = 0;
                while (t != null && guard++ < 8)
                {
                    names.Add(t.gameObject == null ? "?" : t.gameObject.name);
                    var p = t.parent;
                    if (p == null) break;
                    t = p;
                }
                names.Reverse();
                return string.Join("/", names.ToArray());
            }
            catch { return "?"; }
        }

        /// <summary>P2.0l: enumerate an Il2Cpp array/list without full-scene scans.</summary>
        private static IEnumerable<object> EnumerateObjects(object arr)
        {
            var list = new List<object>();
            if (arr == null) return list;
            try
            {
                if (arr is System.Collections.IEnumerable en)
                {
                    foreach (object o in en)
                    {
                        list.Add(o);
                        if (list.Count > 4096) break;
                    }
                    return list;
                }
            }
            catch { }
            try
            {
                int len = -1;
                object lv = Prop(arr, "Length");
                if (lv != null) len = Convert.ToInt32(lv);
                if (len < 0)
                {
                    object cv = Prop(arr, "Count");
                    if (cv != null) len = Convert.ToInt32(cv);
                }
                MethodInfo gi = null;
                foreach (MethodInfo m in arr.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "get_Item" && m.GetParameters().Length == 1) { gi = m; break; }
                }
                if (len >= 0 && gi != null)
                {
                    for (int i = 0; i < len && i < 4096; i++)
                    {
                        object o = null;
                        try { o = gi.Invoke(arr, new object[] { i }); } catch { }
                        if (o != null) list.Add(o);
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>P2.0k: RoomEditButtonObjectPresenter pusher (existing resolver) as the second path.</summary>
        public static bool PushViaMoveEditPusher(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type req = T("MoveRoomEditRequest");
                object pusher = ResolveMoveEditPusher(out string pvia);
                if (pusher == null || req == null) { err = "pusher_null"; return false; }
                Type iface = PusherIface(req);
                object typed = iface == null ? null : TryCastTo(pusher, iface);
                object r = Activator.CreateInstance(req);
                if (typed != null && TryInvokeInterface(typed, iface, req, r))
                {
                    via = "presenter:" + (pvia ?? "-");
                    return true;
                }
                if (TryInvokeRequest(pusher, r, req, out _)) { via = "presenter_raw:" + (pvia ?? "-"); return true; }
                err = "invoke_fail";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.0j: list the consumer's native methods/interfaces once for diagnosis.</summary>
        public static unsafe void ProbeConsumerMethods(IntPtr consumerPtr)
        {
            try
            {
                if (consumerPtr == IntPtr.Zero) return;
                IntPtr klass = IL2CPP.il2cpp_object_get_class(consumerPtr);
                if (klass == IntPtr.Zero) { Log("edit_consumer_methods n=0 klass=0"); return; }
                IntPtr iter = IntPtr.Zero;
                IntPtr m;
                var ms = new List<string>();
                while ((m = IL2CPP.il2cpp_class_get_methods(klass, ref iter)) != IntPtr.Zero && ms.Count < 40)
                {
                    string n = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_method_get_name(m)) ?? "?";
                    uint pc = IL2CPP.il2cpp_method_get_param_count(m);
                    bool gen = IL2CPP.il2cpp_method_is_generic(m);
                    ms.Add(n + "/" + pc + "/" + (gen ? 1 : 0));
                }
                Log("edit_consumer_methods n=" + ms.Count + " " +
                    (ms.Count == 0 ? "-" : string.Join(" ", ms.Take(20).ToArray())));

                var ifs = new List<string>();
                IntPtr iter2 = IntPtr.Zero;
                IntPtr iface;
                while ((iface = IL2CPP.il2cpp_class_get_interfaces(klass, ref iter2)) != IntPtr.Zero && ifs.Count < 20)
                {
                    try { ifs.Add(Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(iface)) ?? "?"); } catch { }
                }
                Log("edit_consumer_ifaces n=" + ifs.Count + " " +
                    (ifs.Count == 0 ? "-" : string.Join(" ", ifs.ToArray())));
            }
            catch (Exception e) { Log("edit_consumer_methods fail=" + e.GetType().Name); }
        }

        /// <summary>P2.0j: native invoke on the consumer — 1-arg with a zeroed struct buffer, then 0-arg.</summary>
        public static unsafe bool TryInvokeConsumerNative(IntPtr consumerPtr, out string method, out string err)
        {
            method = null;
            err = null;
            if (consumerPtr == IntPtr.Zero) { err = "ptr_zero"; return false; }
            try
            {
                IntPtr klass = IL2CPP.il2cpp_object_get_class(consumerPtr);
                if (klass == IntPtr.Zero) { err = "klass_zero"; return false; }

                string[] order = { "PushRequest", "Push", "Request", "Consume", "TryPush", "SetRequest" };
                IntPtr* argsBuf = stackalloc IntPtr[1];
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (string want in order)
                    {
                        IntPtr iter = IntPtr.Zero;
                        IntPtr m;
                        while ((m = IL2CPP.il2cpp_class_get_methods(klass, ref iter)) != IntPtr.Zero)
                        {
                            string n = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_method_get_name(m)) ?? "";
                            if (n.IndexOf(want, StringComparison.Ordinal) < 0) continue;
                            uint pc = IL2CPP.il2cpp_method_get_param_count(m);
                            if ((pass == 0 && pc != 1) || (pass == 1 && pc != 0)) continue;
                            if (IL2CPP.il2cpp_method_is_generic(m)) continue;

                            IntPtr exc = IntPtr.Zero;
                            if (pc == 1)
                            {
                                IntPtr buf = Marshal.AllocHGlobal(1);
                                try
                                {
                                    Marshal.WriteByte(buf, 0, 0);
                                    argsBuf[0] = buf;
                                    IL2CPP.il2cpp_runtime_invoke(m, consumerPtr, (void**)argsBuf, ref exc);
                                }
                                finally { Marshal.FreeHGlobal(buf); }
                            }
                            else
                            {
                                IL2CPP.il2cpp_runtime_invoke(m, consumerPtr, null, ref exc);
                            }

                            if (exc == IntPtr.Zero)
                            {
                                method = n + "/" + pc;
                                Log("edit_consumer_invoke method=" + n + " params=" + pc + " ok=1");
                                return true;
                            }
                            string en = "?";
                            try
                            {
                                IntPtr ec = IL2CPP.il2cpp_object_get_class(exc);
                                en = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(ec)) ?? "?";
                            }
                            catch { }
                            err = n + ":" + en;
                            Log("edit_consumer_invoke method=" + n + " params=" + pc + " ok=0 err=" + en);
                        }
                    }
                }
                if (err == null) err = "no_candidate";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.0i: invoke the consumer's 1-arg PushRequest/Push by name.</summary>
        private static bool TryInvokeConsumerPush(object consumer, Type reqType, object request,
                                                  out string method, out string err)
        {
            method = null;
            err = null;
            try
            {
                foreach (MethodInfo m in consumer.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "PushRequest" && m.Name != "Push") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1) continue;
                    if (!(ps[0].ParameterType == reqType || ps[0].ParameterType.IsAssignableFrom(reqType))) continue;
                    try
                    {
                        m.Invoke(consumer, new[] { request });
                        method = m.Name + "(" + ps[0].ParameterType.Name + ")";
                        return true;
                    }
                    catch (Exception e)
                    {
                        err = (e.InnerException ?? e).GetType().Name;
                    }
                }
                if (err == null) err = "push_method_missing";
                return false;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        /// <summary>P2.0h: installer field 0x30 first, then DI pusher, then the existing multi-core path.</summary>
        public static bool PushRoomEditRequestEx(out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                // P2.0i: RoomSceneSequence consumer is the real handler; try it first.
                Type req = T("MoveRoomEditRequest");
                object seq = FindSequence();
                Type st = T("RoomSceneSequence");
                if (seq != null && st != null && req != null)
                {
                    object consumer;
                    if (TryReadField(seq, st, "<MoveRoomEditRequestConsumer>k__BackingField",
                            out consumer, out _) && consumer != null)
                    {
                        bool same = SameConsumerInstance(consumer, req, out string sdet);
                        Log("edit_pusher via=legacy consumer_same=" + (same ? 1 : 0) +
                            " " + (sdet ?? "-"));
                        IntPtr cptr = (IntPtr)PtrOf(consumer);
                        if (cptr != IntPtr.Zero) ProbeConsumerMethods(cptr);
                        if (TryInvokeConsumerNative(cptr, out string nmeth, out string nerr))
                        {
                            via = "consumer_native";
                            Log("edit_pusher method=" + nmeth + " params=1 via=native");
                            return true;
                        }
                        Log("edit_pusher consumer_native=fail " + (nerr ?? "-"));
                        object r = Activator.CreateInstance(req);
                        if (TryInvokeConsumerPush(consumer, req, r, out string mname, out string cmerr))
                        {
                            via = "consumer";
                            Log("edit_pusher method=" + mname + " params=1");
                            return true;
                        }
                        Log("edit_pusher consumer_push=fail " + (cmerr ?? "-"));
                    }
                    else Log("edit_pusher via=legacy missing field");
                }

                Type inst = T("RoomSceneInstaller");
                Type reqI = T("MoveRoomEditRequest");
                if (inst != null && reqI != null)
                {
                    object comp = FindFirst(inst, out _);
                    if (comp != null)
                    {
                        object pusher;
                        if (TryReadField(comp, inst, "_moveRoomEditRequestPusher", out pusher, out _) && pusher != null)
                        {
                            Type iface = PusherIface(reqI);
                            object typed = iface == null ? null : TryCastTo(pusher, iface);
                            if (typed != null && TryInvokeInterface(typed, iface, reqI, Activator.CreateInstance(reqI)))
                            {
                                via = "installer";
                                return true;
                            }
                            object r = Activator.CreateInstance(reqI);
                            if (TryInvokeRequest(pusher, r, reqI, out _)) { via = "installer_raw"; return true; }
                        }
                    }
                }

                if (req != null)
                {
                    Type open = T("IRequestPusher`1");
                    Type closed = open == null ? null : open.MakeGenericType(req);
                    object di = closed == null ? null : Resolve(closed);
                    if (di != null)
                    {
                        Type iface = PusherIface(req);
                        object typed = iface == null ? null : TryCastTo(di, iface);
                        object r = Activator.CreateInstance(req);
                        if (typed != null && TryInvokeInterface(typed, iface, req, r)) { via = "di"; return true; }
                        if (TryInvokeRequest(di, r, req, out _)) { via = "di_raw"; return true; }
                    }
                }
            }
            catch (Exception e) { err = e.GetType().Name; }

            string merr = null;
            try
            {
                Type req2 = T("MoveRoomEditRequest");
                if (req2 != null && PushRequestMultiCore(req2, "MoveRoomEditRequest", Activator.CreateInstance(req2),
                        out string mvia, out merr))
                {
                    via = "multi:" + (mvia ?? "-");
                    return true;
                }
            }
            catch (Exception e) { err = err ?? e.GetType().Name; }
            if (err == null) err = merr ?? "multi_fail";
            return false;
        }

        /// <summary>P2.0h fallback: ICurrentSceneUnLoader.UnloadAsync(S_RoomScene, ct), fire-and-forget.</summary>
        public static unsafe bool UnloadSceneViaUnloader(string scene, out string via, out string err)
        {
            via = null;
            err = null;
            try
            {
                Type it = T("ICurrentSceneUnLoader");
                if (it == null) { err = "type_missing"; return false; }
                object un = Resolve(it);
                if (un == null) { err = "unloader_null"; return false; }
                IntPtr up = (IntPtr)PtrOf(un);
                Log("unloader_class=" + RawClass(un) + " ptr=0x" + up.ToString("x"));

                try
                {
                    MethodInfo m = null;
                    foreach (MethodInfo x in un.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x.Name != "UnloadAsync") continue;
                        ParameterInfo[] ups = x.GetParameters();
                        if (ups.Length == 2 && ups[0].ParameterType == typeof(string)) { m = x; break; }
                    }
                    if (m != null)
                    {
                        object typed = TryCastTo(un, it) ?? un;
                        object unCt = NewInteropCt() ?? (object)System.Threading.CancellationToken.None;
                        m.Invoke(typed, new object[] { scene, unCt });
                        via = "unloader";
                        Log("unload_via=managed ok=1 unload_args=2");
                        return true;
                    }
                }
                catch (Exception e)
                {
                    err = (e.InnerException ?? e).GetType().Name;
                    Log("unload_via=managed ok=0 err=" + err);
                }

                if (up == IntPtr.Zero) { err = err ?? "ptr_zero"; return false; }
                IntPtr klass = IL2CPP.il2cpp_object_get_class(up);
                IntPtr nm = IntPtr.Zero;
                for (IntPtr k = klass; k != IntPtr.Zero && nm == IntPtr.Zero;
                     k = IL2CPP.il2cpp_class_get_parent(k))
                {
                    IntPtr iter = IntPtr.Zero;
                    IntPtr cand;
                    int logged = 0;
                    while ((cand = IL2CPP.il2cpp_class_get_methods(k, ref iter)) != IntPtr.Zero)
                    {
                        string mn = "?";
                        try { mn = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_method_get_name(cand)) ?? "?"; } catch { }
                        uint pc = IL2CPP.il2cpp_method_get_param_count(cand);
                        bool gen = IL2CPP.il2cpp_method_is_generic(cand);
                        if (logged < 20)
                        {
                            Log("unloader_methods name=" + mn + " params=" + pc +
                                " generic=" + (gen ? 1 : 0));
                            logged++;
                        }
                        if (!gen && pc == 2 &&
                            mn.IndexOf("UnloadAsync", StringComparison.Ordinal) >= 0)
                        {
                            nm = cand;
                            break;
                        }
                    }
                }
                if (nm == IntPtr.Zero)
                {
                    err = err ?? "native_method_missing";
                    Log("unload_via=native ok=0 err=" + err);
                    return false;
                }

                IntPtr strPtr = IntPtr.Zero;
                try { strPtr = IL2CPP.il2cpp_string_new(scene); }
                catch (Exception e) { err = "string:" + e.GetType().Name; }
                if (strPtr == IntPtr.Zero)
                {
                    Log("unload_via=native ok=0 err=" + (err ?? "string_null"));
                    return false;
                }

                IntPtr ctBuf = Marshal.AllocHGlobal(16);
                IntPtr exc = IntPtr.Zero;
                try
                {
                    for (int i = 0; i < 16; i++) Marshal.WriteByte(ctBuf, i, 0);
                    IntPtr* args = stackalloc IntPtr[2];
                    args[0] = (IntPtr)(&strPtr);
                    args[1] = ctBuf;
                    IL2CPP.il2cpp_runtime_invoke(nm, up, (void**)args, ref exc);
                }
                finally { Marshal.FreeHGlobal(ctBuf); }

                if (exc != IntPtr.Zero)
                {
                    string en = "?";
                    try
                    {
                        IntPtr ec = IL2CPP.il2cpp_object_get_class(exc);
                        en = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(ec)) ?? "?";
                    }
                    catch { }
                    err = "native_ex:" + en;
                    Log("unload_via=native ok=0 err=" + err);
                    return false;
                }
                via = "unloader_native";
                Log("unload_via=native ok=1");
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ":" + (e.InnerException ?? e).GetType().Name;
                Log("unload_via=native ok=0 err=" + err);
                return false;
            }
        }

        public static bool PushMoveRoomEdit(out string err)
        {
            return PushMoveRoomEdit(out _, out err);
        }
        public static bool PushMoveRoomEdit(out string via, out string err)
        {
            return PushRequestMulti(T("MoveRoomEditRequest"), "MoveRoomEditRequest", out via, out err);
        }

        /// <summary>T-157: push any empty/struct request through IRequestPusher&lt;T&gt;.</summary>
        private static bool PushRequest(Type reqType, object request, out string err)
        {
            err = null;
            try
            {
                Type open = T("IRequestPusher`1");
                if (open == null || reqType == null) { err = "pusher_type_missing"; return false; }
                Type pusher = open.MakeGenericType(reqType);
                object p = Resolve(pusher);
                if (p == null) { err = "pusher_not_resolved"; return false; }
                MethodInfo push = p.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "PushRequest" && m.GetParameters().Length == 1)
                    ?? p.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "Push" && m.GetParameters().Length == 1);
                if (push == null) { err = "push_method_missing"; return false; }
                push.Invoke(p, new[] { request });
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        public static bool PushCloseRoomEdit(out string err)
        {
            err = null;
            Type t = T("CloseRoomEditRequest");
            if (t == null) { err = "closeedit_type_missing"; return false; }
            object req;
            try { req = Activator.CreateInstance(t); }
            catch (Exception e) { err = "closeedit_ctor:" + e.GetType().Name; return false; }
            return PushRequest(t, req, out err);
        }

        /// <summary>
        /// T-179: read a private Il2Cpp field with Il2CppType reflection first (proxy classes have no
        /// managed fields besides isWrapped/pooledPtr), AccessTools only as fallback.
        /// </summary>
        private static bool TryReadField(object inst, Type declaredType, string fieldName,
                                          out object value, out string via)
        {
            value = null;
            via = null;
            if (inst == null || declaredType == null || string.IsNullOrEmpty(fieldName)) return false;

            Il2CppSystem.Object ilObj = ToIl2CppObject(inst);
            if (ilObj != null)
            {
                try
                {
                    Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                    Il2CppSystem.Reflection.BindingFlags bf =
                        Il2CppSystem.Reflection.BindingFlags.Instance |
                        Il2CppSystem.Reflection.BindingFlags.Public |
                        Il2CppSystem.Reflection.BindingFlags.NonPublic;
                    Il2CppSystem.Reflection.FieldInfo f = ilType.GetField(fieldName, bf);
                    if (f != null)
                    {
                        Il2CppSystem.Object v = f.GetValue(ilObj);
                        if (v != null && v.Pointer != IntPtr.Zero)
                        {
                            value = v;
                            via = "il2cpp";
                            return true;
                        }
                    }
                }
                catch (Exception e)
                {
                    Log("field_il2cpp_fail name=" + fieldName + " err=" + e.GetType().Name);
                }
            }

            // P1.6: never let AccessTools warn on Il2CppSystem.Object proxies; log once per 10s.
            if (declaredType == typeof(Il2CppSystem.Object) ||
                (declaredType.Namespace ?? "").StartsWith("Il2CppSystem", StringComparison.Ordinal))
            {
                if (DateTime.UtcNow >= _accessSkipAt)
                {
                    _accessSkipAt = DateTime.UtcNow.AddSeconds(10);
                    Log("access_skip type=" + declaredType.FullName + " field=" + fieldName);
                }
                return false;
            }
            try
            {
                FieldInfo af = AccessTools.Field(declaredType, fieldName);
                if (af != null)
                {
                    object v = af.GetValue(inst);
                    if (v != null) { value = v; via = "access"; return true; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>T-179: scan Il2Cpp instance fields for a pusher-typed value (name hint, then field type).</summary>
        private static object ScanPusherField(object inst, Type declaredType, Type iface, out string via)
        {
            via = null;
            Il2CppSystem.Object ilObj = ToIl2CppObject(inst);
            if (ilObj == null) return null;
            try
            {
                Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppReferenceArray<Il2CppSystem.Reflection.FieldInfo> fs = ilType.GetFields(bf);
                for (int i = 0; fs != null && i < fs.Length; i++)
                {
                    Il2CppSystem.Reflection.FieldInfo f = fs[i];
                    if (f == null) continue;
                    string fn = f.Name ?? "";
                    bool hint = fn.IndexOf("pusher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                fn.IndexOf("Pusher", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hint) continue;
                    Il2CppSystem.Object v = f.GetValue(ilObj);
                    if (v == null || v.Pointer == IntPtr.Zero) continue;
                    via = "scan:" + fn;
                    return v;
                }
            }
            catch (Exception e)
            {
                Log("field_scan_fail host=" + declaredType.Name + " err=" + e.GetType().Name);
            }
            return null;
        }

        /// <summary>T-179: dump all instance field names through Il2Cpp reflection.</summary>
        private static string DumpFieldNames(Type declaredType)
        {
            try
            {
                Il2CppSystem.Type ilType = Il2CppType.From(declaredType);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppReferenceArray<Il2CppSystem.Reflection.FieldInfo> fs = ilType.GetFields(bf);
                List<string> names = new List<string>();
                for (int i = 0; fs != null && i < fs.Length; i++)
                {
                    if (fs[i] != null && fs[i].Name != null) names.Add(fs[i].Name);
                    if (names.Count >= 40) break;
                }
                return names.Count == 0 ? "none" : string.Join(",", names);
            }
            catch (Exception e) { return "dump_fail:" + e.GetType().Name; }
        }

        /// <summary>T-179: push through HomeSceneInstaller/LookupHost field.</summary>
        private static bool TryPushViaInstallerField(Type reqType, object request, string typeName, string fieldName)
        {
            try
            {
                Type ht = T(typeName);
                if (ht == null) { Log("installer_type_missing name=" + typeName); return false; }
                Type iface = PusherIface(reqType);
                if (iface == null) return false;

                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ht));
                int n = arr == null ? 0 : arr.Length;
                Log("installer_n=" + n + " host=" + typeName);
                if (n == 0) return false;

                string fields = null;
                for (int i = 0; i < n; i++)
                {
                    object inst = null;
                    try { inst = Retype(arr[i], ht); } catch { }
                    if (inst == null) continue;

                    object pusher;
                    string fvia;
                    if (!TryReadField(inst, ht, fieldName, out pusher, out fvia))
                    {
                        pusher = ScanPusherField(inst, ht, iface, out fvia);
                        if (pusher != null) Log("field_scan via=" + fvia + " host=" + typeName);
                    }

                    if (pusher == null)
                    {
                        if (fields == null) fields = DumpFieldNames(ht);
                        continue;
                    }

                    Log("field_ok via=" + fvia + " host=" + typeName);
                    string detail;
                    if (TryPushTyped(pusher, reqType, request, iface, out detail))
                    {
                        Log("push_via=installer host=" + typeName + " cast=ok detail=" + detail + " err=-");
                        return true;
                    }
                    Log("push_via=installer host=" + typeName + " cast_fail rawclass=" +
                        RawClass(pusher) + " detail=" + detail);
                }

                Log("field_missing host=" + typeName + " installer=" + n +
                    " fields=" + (fields ?? DumpFieldNames(ht)));
                return false;
            }
            catch (Exception e)
            {
                Log("installer_fail host=" + typeName + " err=" + e.GetType().Name);
                return false;
            }
        }

        /// <summary>T-179 backup: read MoveToRoomMultiProcessProvider.&lt;MoveToRoomRequestPusher&gt;k__BackingField.</summary>
        private static bool TryPushViaProvider(Type reqType, object request)
        {
            try
            {
                Type iface = PusherIface(reqType);
                if (iface == null) return false;

                Type pt = T("MoveToRoomMultiProcessProvider");
                if (pt == null) { Log("provider_type_missing"); return false; }

                object prov = Resolve(pt);
                if (prov == null)
                {
                    Type pit = T("IMoveToRoomMultiProcessProvider");
                    if (pit != null) prov = Resolve(pit);
                }
                if (prov == null) prov = FindProviderViaSequence(pt);
                if (prov == null) { Log("provider_missing"); return false; }

                object pusher;
                string fvia;
                if (!TryReadField(prov, prov.GetType(), "<MoveToRoomRequestPusher>k__BackingField", out pusher, out fvia))
                {
                    if (!TryReadField(prov, pt, "<MoveToRoomRequestPusher>k__BackingField", out pusher, out fvia))
                    {
                        pusher = Prop(prov, "MoveToRoomRequestPusher");
                        fvia = pusher != null ? "prop" : null;
                    }
                }
                if (pusher == null)
                {
                    Log("provider_field_missing fields=" + DumpFieldNames(pt));
                    return false;
                }

                Log("field_ok via=" + fvia + " host=MoveToRoomMultiProcessProvider");
                string detail;
                if (TryPushTyped(pusher, reqType, request, iface, out detail))
                {
                    Log("push_via=provider cast=ok detail=" + detail);
                    return true;
                }
                Log("push_via=provider cast_fail rawclass=" + RawClass(pusher) + " detail=" + detail);
            }
            catch (Exception e) { Log("provider_fail err=" + e.GetType().Name); }
            return false;
        }

        private static object FindProviderViaSequence(Type providerType)
        {
            try
            {
                object seq = FindHomeSequence();
                if (seq == null) return null;
                Type st = seq.GetType();
                Il2CppSystem.Object ilObj = ToIl2CppObject(seq);
                if (ilObj == null) return null;
                Il2CppSystem.Type ilType = Il2CppType.From(st);
                Il2CppSystem.Reflection.BindingFlags bf =
                    Il2CppSystem.Reflection.BindingFlags.Instance |
                    Il2CppSystem.Reflection.BindingFlags.Public |
                    Il2CppSystem.Reflection.BindingFlags.NonPublic;
                Il2CppReferenceArray<Il2CppSystem.Reflection.FieldInfo> fs = ilType.GetFields(bf);
                for (int i = 0; fs != null && i < fs.Length; i++)
                {
                    Il2CppSystem.Reflection.FieldInfo f = fs[i];
                    if (f == null || f.Name == null) continue;
                    if (f.Name.IndexOf("MultiProcessProvider", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Il2CppSystem.Object v = f.GetValue(ilObj);
                    if (v != null && v.Pointer != IntPtr.Zero) return v;
                }
            }
            catch (Exception e) { Log("provider_seq_fail err=" + e.GetType().Name); }
            return null;
        }

        private static Type PusherIface(Type reqType)
        {
            try
            {
                Type open = T("IRequestPusher`1");
                return open == null || reqType == null ? null : open.MakeGenericType(reqType);
            }
            catch { return null; }
        }

        /// <summary>T-179: cast an Il2Cpp wrapper to the generated proxy type, then PushRequest.</summary>
        private static bool TryPushTyped(object pusher, Type reqType, object request, Type iface, out string detail)
        {
            detail = null;
            if (pusher == null || reqType == null || iface == null) { detail = "null"; return false; }

            try
            {
                var ob = pusher as Il2CppObjectBase;
                if (ob != null)
                {
                    if (ob.Pointer == IntPtr.Zero) { detail = "dead_ptr"; return false; }
                    object typed = TryCastTo(ob, iface);
                    if (typed != null)
                    {
                        MethodInfo push = iface.GetMethod("PushRequest",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                            null, new[] { reqType }, null);
                        if (push != null)
                        {
                            push.Invoke(typed, new[] { request });
                            detail = "managed";
                            return true;
                        }
                        detail = "push_method_missing";
                    }
                    else detail = "cast_null";
                }
                else detail = "not_il2cpp";
            }
            catch (Exception e)
            {
                Exception ie = e.InnerException ?? e;
                detail = "managed_" + ie.GetType().Name;
            }

            // Il2Cpp reflection invoke: interface method resolves explicit implementations.
            try
            {
                Il2CppSystem.Object ilObj = ToIl2CppObject(pusher);
                Il2CppSystem.Type ilIface = Il2CppType.From(iface);
                if (ilObj != null && ilIface != null)
                {
                    Il2CppSystem.Reflection.BindingFlags bf =
                        Il2CppSystem.Reflection.BindingFlags.Instance |
                        Il2CppSystem.Reflection.BindingFlags.Public |
                        Il2CppSystem.Reflection.BindingFlags.NonPublic;
                    Il2CppSystem.Reflection.MethodInfo ilM = ilIface.GetMethod("PushRequest", bf);
                    if (ilM != null)
                    {
                        var args = new Il2CppReferenceArray<Il2CppSystem.Object>(1);
                        args[0] = BoxValue(request, reqType);
                        ilM.Invoke(ilObj, args);
                        detail = (detail ?? "") + "|il2cpp_reflect";
                        return true;
                    }
                }
            }
            catch (Exception e)
            {
                Exception ie = e.InnerException ?? e;
                detail = (detail ?? "") + "|il2cpp_" + ie.GetType().Name;
            }
            return false;
        }

        public static object TryCastTo(object o, Type t)
        {
            if (o == null || t == null) return null;
            try { if (t.IsInstanceOfType(o)) return o; } catch { }
            var ob = o as Il2CppObjectBase;
            if (ob == null) return null;
            try
            {
                MethodInfo m = typeof(Il2CppObjectBase).GetMethod("TryCast",
                    BindingFlags.Public | BindingFlags.Instance);
                if (m != null) return m.MakeGenericMethod(t).Invoke(ob, null);
            }
            catch { }
            return null;
        }

        private static Il2CppSystem.Object ToIl2CppObject(object o)
        {
            if (o == null) return null;
            var so = o as Il2CppSystem.Object;
            if (so != null) return so;
            var ob = o as Il2CppObjectBase;
            if (ob == null) return null;
            try
            {
                var casted = ob.TryCast<Il2CppSystem.Object>();
                if (casted != null && casted.Pointer != IntPtr.Zero) return casted;
            }
            catch { }
            try { return new Il2CppSystem.Object(ob.Pointer); } catch { }
            return null;
        }

        private static Il2CppSystem.Object BoxValue(object value, Type type)
        {
            IntPtr data = IntPtr.Zero;
            try
            {
                int size = 0;
                try { size = Marshal.SizeOf(type); } catch { }
                data = Marshal.AllocHGlobal(Math.Max(size, 1));
                if (size > 0 && value != null) Marshal.StructureToPtr(value, data, false);
                IntPtr ilType = Il2CppType.From(type).Pointer;
                IntPtr klass = IL2CPP.il2cpp_class_from_type(ilType);
                IntPtr boxed = IL2CPP.il2cpp_value_box(klass, data);
                return boxed == IntPtr.Zero ? null : new Il2CppSystem.Object(boxed);
            }
            catch { return null; }
            finally { if (data != IntPtr.Zero) Marshal.FreeHGlobal(data); }
        }

        private static string RawClass(object o)
        {
            try
            {
                var ob = o as Il2CppObjectBase;
                if (ob != null && ob.Pointer != IntPtr.Zero)
                {
                    IntPtr cls = IL2CPP.il2cpp_object_get_class(ob.Pointer);
                    string name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls));
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch { }
            try { return o == null ? "null" : o.GetType().Name; } catch { return "?"; }
        }

        /// <summary>T-179: after a successful push, refresh the 27-slot list (T-115 RoomSlotListRefresher).</summary>
        public static void RefreshRoomSlotList()
        {
            try
            {
                Type t = T("IRoomSlotListRefreshRequest") ?? T("RoomSlotListRefresher");
                if (t == null) { Log("slot_refresh=skip type_missing"); return; }
                object raw = Resolve(t);
                if (raw == null) { Log("slot_refresh=skip resolve_null"); return; }
                object obj = TryCastTo(raw, t) ?? raw;
                MethodInfo m = null;
                try
                {
                    foreach (MethodInfo x in obj.GetType().GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x == null || x.IsStatic || x.IsSpecialName) continue;
                        if (x.GetParameters().Length != 0) continue;
                        if (x.Name == "Refresh" || x.Name.EndsWith("_Refresh", StringComparison.Ordinal))
                        { m = x; break; }
                    }
                }
                catch { }
                if (m == null) { Log("slot_refresh=skip method_missing"); return; }
                m.Invoke(obj, null);
                Log("slot_refresh=ok via=" + m.Name);
            }
            catch (Exception e)
            {
                Log("slot_refresh=fail err=" + e.GetType().Name);
            }
        }

        /// <summary>T-180: SelectCurrentUserRoomIdRequest via the @0x90 consumer, then memory setter, then DI.</summary>
        public static bool PushSelectUserRoomId(int id, out string via, out string err)
        {
            via = null;
            err = null;
            Type reqType = T("SelectCurrentUserRoomIdRequest");
            if (reqType == null) { err = "select_request_type_missing"; return false; }

            object request;
            try
            {
                try { request = Activator.CreateInstance(reqType, new object[] { id }); }
                catch { request = Activator.CreateInstance(reqType); }
                SetProp(request, "UserRoomId", id);
            }
            catch (Exception e) { err = "select_request_ctor:" + e.GetType().Name; return false; }

            Type iface = PusherIface(reqType);

            // 1) HomeSceneInstaller._selectCurrentRoomLocalSlotIdRequestConsumer (@0x90; RequestHandler is pusher+consumer).
            if (TrySelectViaInstallerConsumer(reqType, request, iface, out via)) return true;

            // 2) HomeSceneInstaller._currentSelectUserRoomIdSetter (@0x88).
            if (TrySelectViaInstallerSetter(id, out via)) return true;

            // 3) DI pusher / consumer (both are RequestHandler<T>).
            if (iface != null)
            {
                object p = null;
                try { p = Resolve(iface); } catch { }
                string d = null;
                if (p != null && TryPushTyped(p, reqType, request, iface, out d))
                { via = "di_pusher:" + d; return true; }
                if (p != null) Log("select_di_cast_fail rawclass=" + RawClass(p) + " detail=" + d);

                Type cons = null;
                try
                {
                    Type open = T("IRequestConsumer`1");
                    if (open != null) cons = open.MakeGenericType(reqType);
                }
                catch { }
                object c = null;
                try { if (cons != null) c = Resolve(cons); } catch { }
                if (c != null && TryPushTyped(c, reqType, request, iface, out d))
                { via = "di_consumer:" + d; return true; }
            }

            // 4) DI IVariableSetter<CurrentSelectUserRoomId>.
            if (TrySelectViaDiSetter(id, out via)) return true;

            err = "select_room_id_push_failed";
            return false;
        }

        /// <summary>T-180: direct memory setter fallback when the request is not consumed within the wait.</summary>
        public static bool SetSelectUserRoomIdDirect(int id, out string via)
        {
            via = null;
            try { if (GuestSession.Guest) { Log("select_block=guest id=" + id); return false; } } catch { }
            if (TrySelectViaInstallerSetter(id, out via)) return true;
            if (TrySelectViaDiSetter(id, out via)) return true;
            return false;
        }

        private static bool TrySelectViaInstallerConsumer(Type reqType, object request, Type iface, out string via)
        {
            via = null;
            try
            {
                Type ht = T("HomeSceneInstaller");
                if (ht == null) { Log("select_host_missing"); return false; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ht));
                int n = arr == null ? 0 : arr.Length;
                Log("select_installer_n=" + n);
                if (n == 0) return false;

                string fields = null;
                for (int i = 0; i < n; i++)
                {
                    object inst = null;
                    try { inst = Retype(arr[i], ht); } catch { }
                    if (inst == null) continue;

                    object consumer;
                    string fvia;
                    if (!TryReadField(inst, ht, "_selectCurrentRoomLocalSlotIdRequestConsumer", out consumer, out fvia))
                    {
                        if (fields == null) fields = DumpFieldNames(ht);
                        continue;
                    }

                    Log("select_field_ok via=" + fvia + " host=HomeSceneInstaller");
                    string detail;
                    if (TryPushTyped(consumer, reqType, request, iface, out detail))
                    {
                        via = "consumer:HomeSceneInstaller";
                        Log("select_push_via=legacy detail=" + detail);
                        return true;
                    }
                    Log("select_push_via=legacy cast_fail rawclass=" + RawClass(consumer) + " detail=" + detail);
                }

                Log("select_field_missing host=HomeSceneInstaller fields=" + (fields ?? DumpFieldNames(ht)));
            }
            catch (Exception e) { Log("select_consumer_fail err=" + e.GetType().Name); }
            return false;
        }

        private static bool TrySelectViaInstallerSetter(int id, out string via)
        {
            try { if (GuestSession.Guest) { via = null; Log("select_block=guest via=setter"); return false; } } catch { }
            via = null;
            try
            {
                Type ht = T("HomeSceneInstaller");
                if (ht == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ht));
                int n = arr == null ? 0 : arr.Length;
                if (n == 0) return false;

                string verr;
                object value = BuildCurrentSelectValue(id, out verr);
                if (value == null) { Log("select_value_fail err=" + verr); return false; }

                Type curType = T("CurrentSelectUserRoomId");
                Type setterIface = null;
                try
                {
                    Type openSetter = T("IVariableSetter`1");
                    if (openSetter != null && curType != null) setterIface = openSetter.MakeGenericType(curType);
                }
                catch { }

                for (int i = 0; i < n; i++)
                {
                    object inst = null;
                    try { inst = Retype(arr[i], ht); } catch { }
                    if (inst == null) continue;
                    object setter;
                    string fvia;
                    if (!TryReadField(inst, ht, "_currentSelectUserRoomIdSetter", out setter, out fvia)) continue;
                    Log("select_setter_ok via=" + fvia + " host=HomeSceneInstaller");
                    object typed = setterIface == null ? setter : (TryCastTo(setter, setterIface) ?? setter);
                    if (SetVariableValue(typed, value))
                    {
                        via = "setter:HomeSceneInstaller";
                        Log("select_set_via=setter:HomeSceneInstaller");
                        return true;
                    }
                }
            }
            catch (Exception e) { Log("select_setter_fail err=" + e.GetType().Name); }
            return false;
        }

        private static bool TrySelectViaDiSetter(int id, out string via)
        {
            try { if (GuestSession.Guest) { via = null; Log("select_block=guest via=setter"); return false; } } catch { }
            via = null;
            try
            {
                Type cur = T("CurrentSelectUserRoomId");
                Type open = T("IVariableSetter`1");
                if (cur == null || open == null) return false;
                Type closed = open.MakeGenericType(cur);
                object setter = Resolve(closed);
                if (setter == null) return false;
                setter = TryCastTo(setter, closed) ?? setter;
                string verr;
                object value = BuildCurrentSelectValue(id, out verr);
                if (value == null) { Log("select_value_fail err=" + verr); return false; }
                if (!SetVariableValue(setter, value)) return false;
                via = "setter:di";
                Log("select_set_via=setter:di");
                return true;
            }
            catch { }
            return false;
        }

        private static object BuildCurrentSelectValue(int id, out string err)
        {
            err = null;
            try
            {
                Type cur = T("CurrentSelectUserRoomId");
                Type urid = T("UserRoomId");
                if (cur == null || urid == null) { err = "select_value_type_missing"; return null; }
                object uridObj = Activator.CreateInstance(urid, new object[] { id });
                return Activator.CreateInstance(cur, new object[] { uridObj });
            }
            catch (Exception e) { err = "select_value_ctor:" + e.GetType().Name; return null; }
        }

        private static bool SetVariableValue(object setter, object value)
        {
            if (setter == null || value == null) return false;
            try
            {
                foreach (string mName in new[] { "Set", "set_Value" })
                {
                    foreach (MethodInfo m in setter.GetType().GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != mName || m.GetParameters().Length != 1) continue;
                        try { m.Invoke(setter, new[] { value }); return true; } catch { }
                    }
                }
                if (SetProp(setter, "Value", value)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>T-180: read CurrentSelectUserRoomId from the DI variable reader (memory truth).</summary>
        public static bool TryReadCurrentSelectUserRoomId(out int id)
        {
            id = -1;
            try
            {
                Type t = T("CurrentSelectUserRoomId");
                if (t == null) return false;
                object reader = null;
                Type readerIface = null;
                foreach (string openName in new[] { "IVariableReader`1", "IVariableObserver`1" })
                {
                    Type open = T(openName);
                    if (open == null) continue;
                    Type closed;
                    try { closed = open.MakeGenericType(t); } catch { continue; }
                    reader = Resolve(closed);
                    if (reader != null) { readerIface = closed; break; }
                }
                if (reader == null) return false;
                if (readerIface != null) reader = TryCastTo(reader, readerIface) ?? reader;

                object boxed = null;
                try
                {
                    MethodInfo read = reader.GetType().GetMethod("Read",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (read != null) boxed = read.Invoke(reader, null);
                }
                catch { }
                if (boxed == null) boxed = ReadMember(reader, "Value");
                if (boxed == null) return false;

                object urid = ReadMember(boxed, "UserRoomId");
                if (urid == null)
                {
                    string v;
                    TryReadField(boxed, t, "<UserRoomId>k__BackingField", out urid, out v);
                }
                if (urid == null) return false;

                object idx = ReadMember(urid, "Index");
                if (idx == null)
                {
                    string v;
                    TryReadField(urid, T("UserRoomId"), "<Index>k__BackingField", out idx, out v);
                }
                if (idx == null) return false;

                id = ToInt(idx);
                return id >= 0;
            }
            catch { return false; }
        }

        private static int ToBoolInt(object v)
        {
            if (v == null) return -1;
            if (v is bool b) return b ? 1 : 0;
            var ob = v as Il2CppObjectBase;
            if (ob != null)
            {
                try { return ob.Unbox<bool>() ? 1 : 0; } catch { }
            }
            try { return Convert.ToInt32(v); } catch { return -1; }
        }

        /// <summary>C49: deep-copy a List so RestoreAsync never enumerates a list mutated this frame.</summary>
        private static object CloneList(object src, Type listType, out int count)
        {
            count = -1;
            if (src == null || listType == null) return src;
            try
            {
                int c = CountOf(src);
                if (c < 0) return src;
                object dst = Activator.CreateInstance(listType);
                MethodInfo getItem = listType.GetMethod("get_Item");
                MethodInfo add = listType.GetMethod("Add");
                if (getItem == null || add == null) return src;
                for (int i = 0; i < c; i++)
                {
                    object it = getItem.Invoke(src, new object[] { i });
                    add.Invoke(dst, new[] { it });
                }
                count = CountOf(dst);
                return dst;
            }
            catch (Exception e)
            {
                Log("list_copy=fail err=" + e.GetType().Name);
                return src;
            }
        }

        /// <summary>T-238-412-C44: a silently failed cast leaves an Il2CppSystem.Object shell
        /// (Count=-1), so null checks are not enough. Rebuild a real List&lt;T&gt; when Count&lt;0.</summary>
        private static int NormalizeList(ref object list, Type listType, string tag)
        {
            int n = CountOf(list);
            if (n >= 0) return n;
            string was = list == null ? "null" : ClassName(list);
            if (listType == null)
            {
                Log("list_fix " + tag + "=skip reason=type_null was=" + was + " n=" + n);
                return n;
            }
            string asm = "-";
            try { asm = listType.Assembly.GetName().Name ?? "-"; } catch { }
            try
            {
                object fresh = Activator.CreateInstance(listType);
                int fn = CountOf(fresh);
                if (fn < 0)
                {
                    Log("list_fix " + tag + "=fail reason=fresh_bad was=" + was + " n=" + n +
                        " how=" + asm + " type=" + listType.Name);
                    return -1;
                }
                list = fresh;
                Log("list_fix " + tag + "=empty was=" + was + " n=" + n + "->" + fn +
                    " how=" + asm + " type=" + listType.Name);
                return fn;
            }
            catch (Exception e)
            {
                Log("list_fix " + tag + "=fail err=" + e.GetType().Name + " was=" + was + " n=" + n +
                    " how=" + asm + " type=" + listType.Name);
                return -1;
            }
        }

        /// <summary>T-238-412-C44: il2cpp_class_get_method_from_name only looks at one class;
        /// check the class, its parents and its interfaces before invoking a managed writer method.</summary>
        private static unsafe bool NativeMethodExists(IntPtr cls, string name, int argc)
        {
            if (cls == IntPtr.Zero) return false;
            if (IL2CPP.il2cpp_class_get_method_from_name(cls, name, argc) != IntPtr.Zero) return true;

            IntPtr cur = cls;
            for (int d = 0; d < 32; d++)
            {
                cur = IL2CPP.il2cpp_class_get_parent(cur);
                if (cur == IntPtr.Zero) break;
                if (IL2CPP.il2cpp_class_get_method_from_name(cur, name, argc) != IntPtr.Zero) return true;
            }

            IntPtr iter = IntPtr.Zero;
            IntPtr iface;
            while ((iface = IL2CPP.il2cpp_class_get_interfaces(cls, ref iter)) != IntPtr.Zero)
            {
                if (IL2CPP.il2cpp_class_get_method_from_name(iface, name, argc) != IntPtr.Zero) return true;
            }
            return false;
        }

        /// <summary>T-238-412-C44: managed wrappers can expose a method the native class no longer has
        /// (4.1.2 TryWrite drift). Returns true when reflection should still be tried.</summary>
        private static bool WriterMethodExists(object writer, string name, int argc, out string how)
        {
            how = "managed";
            try
            {
                var ob = writer as Il2CppObjectBase;
                if (ob == null || ob.Pointer == IntPtr.Zero) { how = "not_il2cpp"; return true; }
                IntPtr cls = IL2CPP.il2cpp_object_get_class(ob.Pointer);
                if (cls == IntPtr.Zero) { how = "class_zero"; return true; }
                bool ok = NativeMethodExists(cls, name, argc);
                how = ok ? "native_ok" : "native_missing";
                return ok;
            }
            catch (Exception e) { how = "check_err:" + e.GetType().Name; return true; }
        }

        /// <summary>T-238-412-C44: UniTaskStatus { Pending=0, Succeeded=1, Faulted=2, Canceled=3 }.
        /// Non-blocking: reads the Status property only.</summary>
        public static bool TryReadUniTaskStatus(object task, out int status, out string detail)
        {
            status = -1;
            detail = null;
            if (task == null) { detail = "null"; return false; }
            try
            {
                object v = Prop(task, "Status");
                if (v == null) { detail = "status_null"; return false; }
                int n = ToInt(v);
                if (n < 0) { try { n = Convert.ToInt32(v.ToString()); } catch { } }
                if (n < 0) { detail = "status_parse:" + (v == null ? "-" : v.ToString()); return false; }
                status = n;
                return true;
            }
            catch (Exception e) { detail = "status_err:" + e.GetType().Name; return false; }
        }

        /// <summary>C44: only call after Status==Faulted(2); GetResult then throws immediately, no wait.</summary>
        public static string UniTaskException(object task)
        {
            if (task == null) return null;
            try
            {
                object awaiter = null;
                try
                {
                    MethodInfo ga = task.GetType().GetMethod("GetAwaiter",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (ga != null) awaiter = ga.Invoke(task, null);
                }
                catch { }
                if (awaiter == null) return null;
                try
                {
                    MethodInfo gr = awaiter.GetType().GetMethod("GetResult",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (gr != null) gr.Invoke(awaiter, null);
                }
                catch (Exception e)
                {
                    Exception ie = e.InnerException ?? e;
                    return ie.GetType().Name + ":" + ie.Message;
                }
            }
            catch (Exception e) { return e.GetType().Name; }
            return null;
        }

        public static int CountOfPublic(object list) { return CountOf(list); }

        private static int CountOf(object list)
        {
            if (list == null) return -1;
            try
            {
                object c = ReadMember(list, "Count");
                if (c != null) return ToInt(c);
                MethodInfo m = list.GetType().GetMethod("get_Count",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (m != null) return ToInt(m.Invoke(list, null));
            }
            catch { }
            return -1;
        }

        private static int ToInt(object v)
        {
            if (v == null) return -1;
            try { if (v is int i) return i; } catch { }
            try { return Convert.ToInt32(v); } catch { }
            var ob = v as Il2CppObjectBase;
            if (ob != null)
            {
                try { return ob.Unbox<int>(); } catch { }
            }
            return -1;
        }

        private static object ReadMember(object o, string name)
        {
            if (o == null || string.IsNullOrEmpty(name)) return null;
            object v = Prop(o, name);
            if (v != null) return v;
            try
            {
                MethodInfo g = o.GetType().GetMethod("get_" + name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (g != null) { v = g.Invoke(o, null); if (v != null) return v; }
            }
            catch { }
            return Field(o, "<" + name + ">k__BackingField") ?? Field(o, name);
        }

        /// <summary>T-174: multi-strategy request dispatch.
        /// a) resolved IRequestPusher instance by name/signature; b) HomeSceneSequence consumer;
        /// c) any parameterless implementation of IRequestPusher&lt;T&gt;.
        /// </summary>
        private static bool PushRequestMulti(Type reqType, string label, out string via, out string err)
        {
            via = null;
            err = null;
            if (reqType == null) { err = label + "_type_missing"; return false; }

            object request;
            try { request = Activator.CreateInstance(reqType); }
            catch (Exception e) { err = label + "_ctor:" + e.GetType().Name; return false; }

            return PushRequestMultiCore(reqType, label, request, out via, out err);
        }

        private static bool PushRequestMultiCore(Type reqType, string label, object request, out string via, out string err)
        {
            via = null;
            err = null;

            Type iface = null;
            try
            {
                Type open = T("IRequestPusher`1");
                if (open != null) iface = open.MakeGenericType(reqType);
            }
            catch { }

            object pusher = null;
            try { if (iface != null) pusher = Resolve(iface); }
            catch { }

            if (pusher != null && iface != null)
            {
                object typed = TryCastTo(pusher, iface);
                if (typed != null) pusher = typed;
                else Log("resolve_cast=fail iface=" + iface.Name + " rawclass=" + RawClass(pusher));
            }

            // d: exact interface method IRequestPusher<T>.PushRequest(T)
            if (pusher != null && iface != null && TryInvokeInterface(pusher, iface, reqType, request))
            {
                via = "d";
                return true;
            }

            if (pusher != null && TryInvokeRequest(pusher, request, reqType, out _))
            {
                via = "a";
                return true;
            }

            object seq = FindHomeSequence();
            if (seq != null)
            {
                object consumer = GetConsumerMember(seq, label + "Consumer");
                if (consumer != null && iface != null && TryInvokeInterface(consumer, iface, reqType, request))
                {
                    via = "d";
                    return true;
                }
                if (consumer != null && TryInvokeRequest(consumer, request, reqType, out _))
                {
                    via = "b";
                    Log("push_via=b instance=" + consumer.GetType().Name);
                    return true;
                }
                if (TryInvokeRequest(seq, request, reqType, out _))
                {
                    via = "b";
                    Log("push_via=b instance=" + seq.GetType().Name);
                    return true;
                }

                // T-175 B2: any HomeSceneSequence member that actually implements the interface.
                object holder = FindInterfaceHolder(seq, iface, reqType);
                if (holder != null)
                {
                    if (iface != null && TryInvokeInterface(holder, iface, reqType, request))
                    {
                        via = "field";
                        Log("push_via=field instance=" + holder.GetType().Name);
                        return true;
                    }
                    if (TryInvokeRequest(holder, request, reqType, out _))
                    {
                        via = "field";
                        Log("push_via=field instance=" + holder.GetType().Name);
                        return true;
                    }
                }
            }

            // T-175 B3: static/singleton fields whose type implements IRequestPusher<T>.
            object staticPusher = FindStaticPusher(iface);
            if (staticPusher != null)
            {
                if (iface != null && TryInvokeInterface(staticPusher, iface, reqType, request))
                {
                    via = "static";
                    Log("push_via=static instance=" + staticPusher.GetType().Name);
                    return true;
                }
                if (TryInvokeRequest(staticPusher, request, reqType, out _))
                {
                    via = "static";
                    Log("push_via=static instance=" + staticPusher.GetType().Name);
                    return true;
                }
            }

            try
            {
                Type open = T("IRequestPusher`1");
                if (open != null)
                {
                    Type ifaceC = open.MakeGenericType(reqType);
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        foreach (Type t in TypesOf(a))
                        {
                            if (t == null || t.IsInterface || t.IsAbstract) continue;
                            if (typeof(UnityEngine.Object).IsAssignableFrom(t)) continue;
                            try
                            {
                                if (!ifaceC.IsAssignableFrom(t)) continue;
                                if (t.GetConstructor(Type.EmptyTypes) == null) continue;
                                object inst = Activator.CreateInstance(t);
                                if (inst != null && TryInvokeInterface(inst, ifaceC, reqType, request))
                                {
                                    via = "d";
                                    return true;
                                }
                                if (inst != null && TryInvokeRequest(inst, request, reqType, out _))
                                {
                                    via = "c";
                                    return true;
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            string cand = Candidates(pusher, reqType);
            Log("push_method_missing candidates=" + cand + " label=" + label);
            err = "push_method_missing";
            return false;
        }

        /// <summary>T-174 follow-up: exact IRequestPusher&lt;T&gt;.PushRequest(T), then interface map.</summary>
        private static bool TryInvokeInterface(object target, Type iface, Type reqType, object request)
        {
            return TryInvokeInterfaceCore(target, iface, reqType, request, true);
        }

        private static bool TryInvokeInterfaceCore(object target, Type iface, Type reqType, object request, bool log)
        {
            if (target == null || iface == null) return false;

            object tgt = TryCastTo(target, iface) ?? target;

            MethodInfo m = null;
            try { m = iface.GetMethod("PushRequest", new[] { reqType }); } catch { }
            if (m == null)
            {
                try
                {
                    foreach (MethodInfo x in iface.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (x.Name != "PushRequest") continue;
                        ParameterInfo[] ps = x.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType == reqType) { m = x; break; }
                    }
                }
                catch { }
            }
            if (m == null) return false;

            try
            {
                m.Invoke(tgt, new[] { request });
                if (log) Log("push_via=iface instance=" + tgt.GetType().Name + " method=" + m.Name);
                return true;
            }
            catch (Exception e)
            {
                if (log) Log("push_via=iface_fail instance=" + tgt.GetType().Name +
                    " rawclass=" + RawClass(target) +
                    " err=" + (e.InnerException == null ? e.GetType().Name : e.InnerException.GetType().Name));
            }

            try
            {
                InterfaceMapping map = tgt.GetType().GetInterfaceMap(iface);
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    MethodInfo im = map.InterfaceMethods[i];
                    if (im.Name != "PushRequest") continue;
                    ParameterInfo[] ps = im.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != reqType) continue;
                    try
                    {
                        map.TargetMethods[i].Invoke(tgt, new[] { request });
                        if (log) Log("push_via=map instance=" + target.GetType().Name +
                            " method=" + map.TargetMethods[i].Name);
                        return true;
                    }
                    catch (Exception e)
                    {
                        if (log) Log("push_via=map_fail err=" + (e.InnerException == null ? e.GetType().Name : e.InnerException.GetType().Name));
                    }
                }
            }
            catch { }

            return false;
        }

        private static bool TryInvokeRequest(object target, object request, Type reqType, out string detail)
        {
            detail = null;
            if (target == null) return false;

            MethodInfo[] ms;
            try { ms = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
            catch (Exception e) { detail = "methods_" + e.GetType().Name; return false; }

            MethodInfo fallback = null;
            foreach (MethodInfo m in ms)
            {
                if (m == null || m.IsStatic || m.IsGenericMethodDefinition || m.IsSpecialName) continue;
                if (m.DeclaringType == typeof(object)) continue;

                ParameterInfo[] ps;
                try { ps = m.GetParameters(); } catch { continue; }
                if (ps.Length != 1) continue;

                Type pt = ps[0].ParameterType;
                if (pt == typeof(object) || pt == typeof(string) || pt == typeof(Type) || pt.IsPrimitive) continue;
                if (!(pt == reqType || pt.IsAssignableFrom(reqType))) continue;

                if (StartsWithHint(m.Name))
                {
                    if (InvokeSafe(m, target, request, out detail)) return true;
                }
                else if (fallback == null)
                {
                    fallback = m;
                }
            }

            if (fallback != null && InvokeSafe(fallback, target, request, out detail)) return true;
            return false;
        }

        private static bool InvokeSafe(MethodInfo m, object target, object request, out string detail)
        {
            detail = null;
            try
            {
                m.Invoke(target, new[] { request });
                return true;
            }
            catch (Exception e)
            {
                detail = m.Name + ":" + (e.InnerException == null ? e.GetType().Name : e.InnerException.GetType().Name);
                return false;
            }
        }

        private static bool StartsWithHint(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string[] hints = { "Push", "Send", "Invoke", "Publish", "Dispatch", "Enqueue", "Post",
                               "Consume", "OnNext", "Handle", "Accept", "Receive", "Process" };
            foreach (string h in hints)
                if (name.StartsWith(h, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static object FindHomeSequence()
        {
            try
            {
                Type t = T("HomeSceneSequence");
                if (t == null) return null;

                object seq = Resolve(t);
                if (seq != null)
                {
                    object typed = TryCastTo(seq, t) ?? seq;
                    if (typed != null && typed.GetType() == t) return typed;
                    if (seq != null) return seq;
                }

                Type inst = T("HomeSceneInstaller");
                if (inst != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(inst));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        object installer = null;
                        try { installer = Retype(arr[i], inst); } catch { }
                        if (installer == null) continue;
                        object s;
                        string v;
                        if (TryReadField(installer, inst, "_sequence", out s, out v) && s != null)
                        {
                            object typed = TryCastTo(s, t) ?? s;
                            Log("home_seq via=installer field=" + v);
                            return typed;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static object GetConsumerMember(object owner, string token)
        {
            if (owner == null || string.IsNullOrEmpty(token)) return null;
            Type t = owner.GetType();
            try
            {
                foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (p == null || !p.CanRead || p.GetIndexParameters().Length > 0) continue;
                    if (p.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try { object v = p.GetValue(owner); if (v != null) return v; } catch { }
                }
            }
            catch { }
            try
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (f == null || f.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try { object v = f.GetValue(owner); if (v != null) return v; } catch { }
                }
            }
            catch { }
            return null;
        }

        private static object FindInterfaceHolder(object owner, Type iface, Type reqType)
        {
            if (owner == null || iface == null) return null;
            Type t = owner.GetType();

            try
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    try
                    {
                        object v = f.GetValue(owner);
                        if (IsPusherValue(v, iface, reqType)) return v;
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (p == null || !p.CanRead || p.GetIndexParameters().Length > 0) continue;
                    try
                    {
                        object v = p.GetValue(owner);
                        if (IsPusherValue(v, iface, reqType)) return v;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static bool IsPusherValue(object v, Type iface, Type reqType)
        {
            if (v == null) return false;
            Type vt = v.GetType();
            if (vt == reqType) return false;
            try { return iface.IsAssignableFrom(vt); } catch { return false; }
        }

        private static object FindStaticPusher(Type iface)
        {
            if (iface == null) return null;
            try
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    foreach (Type t in TypesOf(a))
                    {
                        if (t == null) continue;
                        FieldInfo[] fs;
                        try { fs = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static); }
                        catch { continue; }
                        if (fs == null) continue;

                        foreach (FieldInfo f in fs)
                        {
                            try
                            {
                                if (!iface.IsAssignableFrom(f.FieldType)) continue;
                                object v = f.GetValue(null);
                                if (v != null && iface.IsAssignableFrom(v.GetType())) return v;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string Candidates(object target, Type reqType)
        {
            if (target == null) return "none";
            List<string> list = new List<string>();
            try
            {
                foreach (MethodInfo m in target.GetType().GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m == null || m.IsStatic || m.IsGenericMethodDefinition || m.IsSpecialName) continue;
                    ParameterInfo[] ps;
                    try { ps = m.GetParameters(); } catch { continue; }
                    if (ps.Length != 1) continue;
                    string s = m.Name + "(" + ps[0].ParameterType.Name + ")";
                    if (!list.Contains(s)) list.Add(s);
                    if (list.Count >= 12) break;
                }
            }
            catch { }
            return list.Count == 0 ? "none" : string.Join(",", list);
        }

        /// <summary>T-157: IsRoomEditSceneActive is a struct {bool Value}; read through IVariableReader/Observer, null when unknown.</summary>
        public static bool? ReadIsRoomEditSceneActive()
        {
            try
            {
                Type t = T("IsRoomEditSceneActive");
                if (t == null) return null;
                object reader = null;
                foreach (string openName in new[] { "IVariableReader`1", "IVariableSetter`1", "IVariableObserver`1" })
                {
                    Type open = T(openName);
                    if (open == null) continue;
                    Type closed;
                    try { closed = open.MakeGenericType(t); } catch { continue; }
                    reader = Resolve(closed);
                    if (reader != null) break;
                }
                if (reader == null) return null;

                object boxed = null;
                MethodInfo read = reader.GetType().GetMethod("Read",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (read != null) { try { boxed = read.Invoke(reader, null); } catch { } }
                if (boxed == null) { try { boxed = Prop(reader, "Value"); } catch { } }
                if (boxed == null) return null;

                string via = "field";
                object v = Prop(boxed, "Value") ?? Field(boxed, "<Value>k__BackingField");
                if (v != null) { bool b = Convert.ToBoolean(v); Log("active_read via=" + via + " value=" + (b ? 1 : 0) + " type=" + t.Name); return b; }
                via = "none";
                byte bv = 0; bool have = false;
                try
                {
                    IntPtr bp = IntPtr.Zero;
                    var ob = boxed as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
                    if (ob != null) bp = ob.Pointer;
                    if (bp != IntPtr.Zero)
                    {
                        try { bv = System.Runtime.InteropServices.Marshal.ReadByte(bp, 0x10); have = true; via = "ptr16"; }
                        catch { try { bv = System.Runtime.InteropServices.Marshal.ReadByte(bp, 0x8); have = true; via = "ptr8"; } catch { } }
                    }
                }
                catch { }
                if (have) { bool bb = bv != 0; Log("active_read via=" + via + " value=" + (bb ? 1 : 0) + " type=" + t.Name); return bb; }
                Log("active_read via=none value=0 type=" + (t == null ? "-" : t.Name));
                return null;
            }
            catch { return null; }
        }

        public static string BtnLabel(object go)
        {
            try
            {
                var g = go as UnityEngine.GameObject;
                if (g == null) return "<?>";
                string[] tn = { "TMP_Text", "Text" };
                for (int i = 0; i < tn.Length; i++)
                {
                    Type t = T(tn[i]);
                    if (t == null) continue;
                    var arr = g.GetComponentsInChildren(Il2CppType.From(t), true);
                    for (int k = 0; arr != null && k < arr.Length; k++)
                    {
                        var c = arr[k];
                        if (c == null) continue;
                        string s2 = null;
                        try { s2 = Prop(c, "text") as string; } catch { }
                        if (!string.IsNullOrEmpty(s2)) return s2;
                    }
                }
                if (!string.IsNullOrEmpty(g.name)) return g.name;
            }
            catch { }
            return "<?>";
        }

        public static int ActiveButtonCount()
        {
            try
            {
                Type bt = T("Button");
                if (bt == null) return 0;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                int n = 0;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true;
                    try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (aae) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        public static void HomeButtonScan()
        {
            try
            {
                Type bt = T("Button");
                if (bt == null) { Log("home_btn_scan n=0"); return; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                int total = arr == null ? 0 : arr.Length;
                int active = 0, named = 0, shown = 0;
                for (int i = 0; i < total && shown < 40; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null) continue;
                    string label = BtnLabel(go);
                    bool act = go.activeInHierarchy;
                    bool inter = true;
                    try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (act) active++;
                    if (label != "<?>") named++;
                    Log("home_btn i=" + shown + " text=\"" + label + "\" active=" + (act ? 1 : 0) +
                        " interactable=" + (inter ? 1 : 0) + " go=" + (go.name ?? "-"));
                    shown++;
                }
                Log("home_btn_summary total=" + total + " active=" + active + " named=" + named);
            }
            catch { Log("home_btn_scan n=0"); }
        }

        private static string RootGoName(UnityEngine.GameObject go)
        {
            try
            {
                var tr = go.transform;
                for (int i = 0; i < 16 && tr != null; i++)
                {
                    var p = tr.parent;
                    if (p == null) return tr.gameObject.name ?? "";
                    tr = p;
                }
            }
            catch { }
            return go.name ?? "";
        }

        public static bool SimulateHomeClickEx(out string goName, out int layer, out int n)
        {
            goName = "-"; layer = -1; n = 0;
            try
            {
                Type bt = T("Button");
                var arr = bt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                object pick = null; string pn = "-"; int pl = -1;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    string rn = RootGoName(go);
                    if (rn.Contains("RoomPreview") || rn.Contains("EnterOverlay")) continue;
                    string nm = go.name ?? "";
                    if (nm == "JoinBtn" || nm == "HostBtn" || nm == "SimDelBtn" || nm == "SimAddBtn" ||
                        nm == "SoloBtn" || nm == "TestToggleBtn" || nm == "GoRoomBtn" || nm == "ForceCustomBtn" ||
                        nm == "P2PSelfBtn" || nm == "P2PTxBtn") continue;
                    bool inter = true; try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    if (Prop(btn, "onClick") == null) continue;
                    n++;
                    if (pick == null) { pick = btn; pn = nm; pl = go.layer; }
                }
                Log("click_scan n=" + n + " go=" + pn + " layer=" + pl);
                if (pick == null) return false;
                Log("click_target go=" + pn + " mod=0");
                ClickButton(pick);
                goName = pn; layer = pl;
                Log("click_dispatch=pointer ok=1");
                return true;
            }
            catch { return false; }
        }

        public static bool LoadingSeen()
        {
            try
            {
                string[] fn = { "RoomScreenFader", "RoomScreenFaderView", "MiniLoading" };
                for (int fi = 0; fi < fn.Length; fi++)
                {
                    Type ft = T(fn[fi]);
                    if (ft == null) continue;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(ft));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        var c = arr[i] as UnityEngine.Component;
                        var go = c == null ? null : c.gameObject;
                        if (go != null && go.activeInHierarchy) return true;
                    }
                }
                string[] tn = { "TMP_Text", "Text" };
                for (int ti = 0; ti < tn.Length; ti++)
                {
                    Type tt = T(tn[ti]);
                    if (tt == null) continue;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(tt));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        string tx = null; try { tx = Prop(arr[i], "text") as string; } catch { }
                        if (string.IsNullOrEmpty(tx)) continue;
                        if (tx.IndexOf("Loading", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tx.IndexOf("読み込み", StringComparison.Ordinal) >= 0) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool UiTopProbe(out string go, out int mod)
        {
            go = "-"; mod = 0;
            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null) return false;
                var pd = new UnityEngine.EventSystems.PointerEventData(es);
                pd.position = new UnityEngine.Vector2(Screen.width / 2f, Screen.height / 2f);
                var res = new Il2CppSystem.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                es.RaycastAll(pd, res);
                if (res.Count == 0) return false;
                var g2 = res[0].gameObject;
                if (g2 == null) return false;
                go = g2.name ?? "-";
                string rn = RootGoName(g2);
                bool m = go.IndexOf("RoomPreview") >= 0 || rn.IndexOf("RoomPreview") >= 0 ||
                         go.IndexOf("EnterOverlay") >= 0 || rn.IndexOf("EnterOverlay") >= 0 ||
                         rn.IndexOf("Badge") >= 0;
                mod = m ? 1 : 0;
                return true;
            }
            catch { return false; }
        }

        public static void EditButtonScan()
        {
            try
            {
                Type bt = T("Button");
                var arr = bt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                int total = arr == null ? 0 : arr.Length, active = 0;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go != null && go.activeInHierarchy) active++;
                }
                Log("edit_btn_scan total=" + total + " active=" + active);
            }
            catch { }
        }

        public static bool ClickEditUiButton(out string text, out string goName, out int scan)
        {
            text = "-"; goName = "-"; scan = 0;
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true; try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    bool inter = true; try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    scan++;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    string gn = (go.name ?? "").ToLowerInvariant();
                    bool byLabel = lb.Contains("編集") || lb.Contains("编辑") || low.Contains("edit") || low.Contains("roomedit");
                    bool byName = gn.Contains("edit");
                    if (byLabel || byName)
                    {
                        text = lb; goName = go.name ?? "-";
                        ClickButton(btn);
                        return true;
                    }
                }
                return false;
            }
            catch { }
            return false;
        }

        public static void RoomButtonScan()
        {
            try
            {
                Type bt = T("Button");
                var arr = bt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                int n = 0, act = 0, shown = 0;
                for (int i = 0; arr != null && i < arr.Length && shown < 40; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null) continue;
                    n++;
                    bool a = go.activeInHierarchy;
                    if (a) act++;
                    bool inter = true; try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    string lb = BtnLabel(go);
                    Log("room_btn i=" + shown + " text=\"" + lb + "\" go=" + (go.name ?? "-") + " active=" + (a ? 1 : 0) + " interactable=" + (inter ? 1 : 0));
                    shown++;
                }
                Log("room_btn_sum n=" + n + " active=" + act);
            }
            catch { }
        }


        public static bool HomeClickByPrompt(out string goName, out int level, out string comp)
        {
            goName = "-"; level = -1; comp = "-";
            try
            {
                UnityEngine.GameObject hit = null; string htext = null;
                string[] tn = { "TMP_Text", "Text" };
                for (int ti = 0; ti < tn.Length && hit == null; ti++)
                {
                    Type tt = T(tn[ti]);
                    if (tt == null) continue;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(tt));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        var c = arr[i];
                        if (c == null) continue;
                        string tx = null; try { tx = Prop(c, "text") as string; } catch { }
                        if (string.IsNullOrEmpty(tx)) continue;
                        if (tx.IndexOf("点击进入", StringComparison.Ordinal) >= 0 || tx.IndexOf("可以点击进入", StringComparison.Ordinal) >= 0 ||
                            tx.IndexOf("タップ", StringComparison.Ordinal) >= 0 || tx.IndexOf("Click", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var cc = c as UnityEngine.Component;
                            if (cc != null) { hit = cc.gameObject; htext = tx; }
                        }
                    }
                }
                if (hit == null) { Log("prompt_click ok=0 reason=no_prompt"); return false; }
                Log("prompt_found go=" + (hit.name ?? "-") + " text=\"" + htext + "\"");
                Type btnT = T("Button");
                Type etT = T("EventTrigger");
                Type ipT = T("IPointerClickHandler");
                Type ee = T("ExecuteEvents");
                var tr = hit.transform;
                for (int lv = 0; lv < 6 && tr != null; lv++)
                {
                    var go = tr.gameObject;
                    string comps = "-";
                    try
                    {
                        var all = go.GetComponents(Il2CppType.From(T("Component")));
                        var names = new System.Collections.Generic.List<string>();
                        for (int k = 0; all != null && k < all.Length && names.Count < 6; k++)
                        { var oc = all[k]; if (oc != null) names.Add(oc.GetType().Name); }
                        comps = string.Join(",", names.ToArray());
                    }
                    catch { }
                    Log("chain lv=" + lv + " go=" + (go.name ?? "-") + " comps=" + comps);
                    if (btnT != null)
                    {
                        var btn = go.GetComponent(Il2CppType.From(btnT));
                        if (btn != null) { ClickButton(btn); goName = go.name; level = lv; comp = "Button"; Log("prompt_click level=" + lv + " comp=Button ok=1"); return true; }
                    }
                    if (etT != null)
                    {
                        var et = go.GetComponent(Il2CppType.From(etT));
                        if (et != null)
                        {
                            object oc = Prop(et, "triggers");
                            if (oc is System.Collections.IList il && il.Count > 0)
                            {
                                object item = il[0];
                                object cb = item == null ? null : Prop(item, "callback");
                                if (cb != null)
                                {
                                    var inv = cb.GetType().GetMethod("Invoke", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                                    if (inv != null) inv.Invoke(cb, null);
                                }
                            }
                            goName = go.name; level = lv; comp = "EventTrigger"; Log("prompt_click level=" + lv + " comp=EventTrigger ok=1"); return true;
                        }
                    }
                    if (ee != null && ipT != null)
                    {
                        object handler = null;
                        try
                        {
                            MethodInfo ge = null;
                            foreach (MethodInfo m in ee.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                            { if (m.Name == "GetEventHandler" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1) { ge = m; break; } }
                            if (ge != null) handler = ge.MakeGenericMethod(ipT).Invoke(null, new object[] { go });
                        }
                        catch { }
                        if (handler != null)
                        {
                            var es = UnityEngine.EventSystems.EventSystem.current;
                            if (es != null)
                            {
                                var pd = new UnityEngine.EventSystems.PointerEventData(es);
                                UnityEngine.EventSystems.ExecuteEvents.Execute(go, pd, UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
                                goName = go.name; level = lv; comp = "ExecuteEvents"; Log("prompt_click level=" + lv + " comp=ExecuteEvents ok=1"); return true;
                            }
                        }
                    }
                    tr = tr.parent;
                }
                Log("prompt_click ok=0 reason=no_handler go=" + (hit.name ?? "-"));
            }
            catch { }
            return false;
        }

        public static bool SimulateHomeClickGraphic(out string goName, out string compName, out int n)
        {
            goName = "-"; compName = "-"; n = 0;
            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null) return false;
                var pd = new UnityEngine.EventSystems.PointerEventData(es);
                pd.position = new UnityEngine.Vector2(Screen.width / 2f, Screen.height / 2f);
                var results = new Il2CppSystem.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                es.RaycastAll(pd, results);
                n = results.Count;
                UnityEngine.GameObject pick = null;
                for (int i = 0; i < results.Count && i < 5; i++)
                {
                    var rr = results[i];
                    var go = rr.gameObject;
                    string gn = go == null ? "-" : go.name;
                    string cn = go == null ? "-" : "Graphic";
                    Log("click_hit i=" + i + " go=" + gn + " comp=" + cn);
                    if (pick == null && go != null && gn.IndexOf("RoomPreview") < 0 && gn.IndexOf("EnterOverlay") < 0) pick = go;
                }
                if (pick == null) return false;
                goName = pick.name; compName = "Graphic";
                UnityEngine.EventSystems.ExecuteEvents.Execute(pick, pd, UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
                Log("click_dispatch=pointer go=" + goName + " ok=1");
                return true;
            }
            catch { return false; }
        }

        public static bool HasHomePrompt(out string text)
        {
            text = "-";
            try
            {
                string[] tn = { "TMP_Text", "Text" };
                for (int ti = 0; ti < tn.Length; ti++)
                {
                    Type t = T(tn[ti]);
                    if (t == null) continue;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        var c = arr[i];
                        if (c == null) continue;
                        string tx = null;
                        try { tx = Prop(c, "text") as string; } catch { }
                        if (string.IsNullOrEmpty(tx)) continue;
                        if (tx.IndexOf("Click to Start", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tx.IndexOf("クリック", StringComparison.Ordinal) >= 0 ||
                            tx.IndexOf("点击", StringComparison.Ordinal) >= 0)
                        { text = tx; return true; }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool SimulateHomeClick(out string text)
        {
            text = "-";
            try
            {
                Type bt = T("Button");
                var arr = bt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool inter = true; try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    text = go.name ?? "-";
                    ClickButton(btn);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool HomeClickNavRooms(out string text)
        {
            text = "-";
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true; try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    bool inter = true; try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    if (lb.Contains("入室") || lb.Contains("入る") || low.Contains("enter")) continue;
                    bool hit = lb.Contains("房间") || lb.Contains("ルーム") || low.Contains("room") || low.Contains("rooms");
                    if (!hit) continue;
                    text = lb;
                    ClickButton(btn);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsNavLabel(string lb, string low)
        {
            return lb.Contains("房间") || lb.Contains("ルーム") || lb.Contains("検索") ||
                   lb.Contains("戻る") || lb.Contains("キャンセル") || lb.Contains("入室") ||
                   lb.Contains("入る") || lb.Contains("決定") || low.Contains("enter") ||
                   low.Contains("search") || low.Contains("back") || low.Contains("cancel");
        }

        public static void ListScanDump()
        {
            try
            {
                Type bt = T("Button");
                var arr = bt == null ? null : Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                int shown = 0;
                for (int i = 0; arr != null && i < arr.Length && shown < 10; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null) continue;
                    string lb = BtnLabel(go);
                    bool act = go.activeInHierarchy;
                    Log("list_card i=" + i + " label=\"" + lb + "\" go=" + (go.name ?? "-") + " active=" + (act ? 1 : 0));
                    shown++;
                }
            }
            catch { }
        }

        public static bool ListClickCard(int targetIndex, out int idx, out string label, out string by)
        {
            idx = -1; label = "-"; by = "-";
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                var cards = new System.Collections.Generic.List<object>();
                var labels = new System.Collections.Generic.List<string>();
                int shown = 0;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true; try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    object oc = Prop(btn, "onClick");
                    if (oc == null) continue;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    if (IsNavLabel(lb, low)) { if (shown < 10) { Log("list_skip text=\"" + lb + "\" reason=nav"); shown++; } continue; }
                    if (shown < 10) { Log("list_card i=" + cards.Count + " label=\"" + lb + "\" go=" + (go.name ?? "-") + " active=1"); shown++; }
                    cards.Add(btn); labels.Add(lb);
                }
                if (cards.Count == 0) return false;
                int pick = targetIndex >= 0 && targetIndex < cards.Count ? targetIndex : 0;
                idx = pick; label = labels[pick]; by = "index";
                ClickButton(cards[pick]);
                return true;
            }
            catch { return false; }
        }

        public static bool ListConfirm(out string text)
        {
            text = "-";
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true; try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    bool hit = lb.Contains("入室") || lb.Contains("入る") || lb.Contains("この部屋に入る") ||
                               lb.Contains("決定") || low.Contains("enter");
                    if (!hit) continue;
                    text = lb;
                    ClickButton(btn);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool HomeClickFirstRoomButton(out string text, out string goName, out int idx)
        {
            text = "-"; goName = "-"; idx = -1;
            try
            {
                Type bt = T("Button");
                if (bt == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true;
                    try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    bool inter = true;
                    try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    object oc = Prop(btn, "onClick");
                    if (oc == null) continue;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    string gn = (go.name ?? "").ToLowerInvariant();
                    bool hit = low.Contains("room") || low.Contains("enter") || low.Contains("play") ||
                               lb.Contains("入室") || lb.Contains("部屋") || lb.Contains("ルーム") ||
                               gn.Contains("room") || gn.Contains("enter") || gn.Contains("play");
                    if (!hit) continue;
                    text = lb; goName = go.name ?? "-"; idx = i;
                    ClickButton(btn);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool HomeClickRoom(out string text, out string err)
        {
            text = "-"; err = null;
            try
            {
                Type bt = T("Button");
                if (bt == null) { err = "no_type"; Log("home_click ok=0 reason=no_type"); return false; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(bt));
                object fallback = null; string fallbackText = "-";
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    var btn = arr[i] as UnityEngine.Component;
                    var go = btn == null ? null : btn.gameObject;
                    if (go == null || !go.activeInHierarchy) continue;
                    bool aae = true;
                    try { object v = Prop(btn, "isActiveAndEnabled"); if (v is bool b) aae = b; } catch { }
                    if (!aae) continue;
                    bool inter = true;
                    try { object iv = Prop(btn, "interactable"); if (iv is bool bb) inter = bb; } catch { }
                    if (!inter) continue;
                    string lb = BtnLabel(go);
                    string low = (lb ?? "").ToLowerInvariant();
                    string gn = (go.name ?? "").ToLowerInvariant();
                    bool byLabel = low.Contains("room") || low.Contains("enter") || low.Contains("play") ||
                                   lb.Contains("入室") || lb.Contains("部屋") || lb.Contains("ルーム");
                    bool byName = gn.Contains("room") || gn.Contains("enter") || gn.Contains("play");
                    if (byLabel || byName)
                    {
                        text = lb;
                        ClickButton(btn);
                        Log("home_click text=\"" + lb + "\" by=" + (byLabel ? "label" : "name") + " ok=1");
                        return true;
                    }
                    if (fallback == null) { fallback = btn; fallbackText = lb; }
                }
                if (fallback != null)
                {
                    text = fallbackText;
                    ClickButton(fallback);
                    Log("home_click text=\"" + fallbackText + "\" by=fallback ok=1");
                    return true;
                }
                err = "no_btn";
                Log("home_click ok=0 reason=no_btn");
            }
            catch (Exception e) { err = e.GetType().Name; Log("home_click ok=0 reason=" + err); }
            return false;
        }

        private static void ClickButton(object btn)
        {
            try
            {
                object oc = Prop(btn, "onClick");
                if (oc == null) return;
                var inv = oc.GetType().GetMethod("Invoke", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (inv != null) inv.Invoke(oc, null);
            }
            catch { }
        }

        public static void LogHomeConsumer()
        {
            try
            {
                Type t = T("HomeSceneSequence");
                object seq = null;
                if (t != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                    if (arr != null && arr.Length > 0) seq = arr[0];
                }
                bool has = false;
                try
                {
                    if (seq != null)
                    {
                        IntPtr p = IntPtr.Zero;
                        var ob = seq as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
                        if (ob != null) p = ob.Pointer;
                        if (p != IntPtr.Zero)
                        {
                            IntPtr cp = System.Runtime.InteropServices.Marshal.ReadIntPtr(p, 0x50);
                            has = cp != IntPtr.Zero;
                        }
                    }
                }
                catch { }
                Log("home_consumer=" + (has ? 1 : 0));
            }
            catch { Log("home_consumer=0"); }
        }

        public static bool HasHomeSequence()
        {
            try
            {
                Type t = T("HomeSceneSequence");
                if (t == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                return arr != null && arr.Length > 0;
            }
            catch { return false; }
        }

        public static bool HasEditSequence()
        {
            try
            {
                Type t = T("RoomEditSceneSequence");
                if (t == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                return arr != null && arr.Length > 0;
            }
            catch { return false; }
        }

        public static bool PushSelectSlot(int slot, out string err)
        {
            err = null;
            try
            {
                Type open = T("IRequestPusher`1");
                Type req = T("SelectCurrentUserRoomIdRequest");
                if (open == null || req == null) { err = "select_type_missing"; return false; }

                object request = Activator.CreateInstance(req);
                bool set = SetProp(request, "UserRoomId", slot);
                if (!set)
                {
                    FieldInfo f = req.GetField("UserRoomId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null) { try { f.SetValue(request, Convert.ChangeType(slot, f.FieldType)); set = true; } catch { } }
                }
                if (!set) { err = "select_field_missing"; return false; }

                Type pusher = open.MakeGenericType(req);
                object p = Resolve(pusher);
                if (p == null) { err = "select_pusher_not_resolved"; return false; }

                MethodInfo push = p.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "PushRequest" && m.GetParameters().Length == 1)
                    ?? p.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "Push" && m.GetParameters().Length == 1);
                if (push == null) { err = "select_push_method_missing"; return false; }

                push.Invoke(p, new[] { request });
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        public static (int count, string first5, int baseId) Snapshot(object urd)
        {
            int count = 0;
            string first5 = "";
            int baseId = -1;
            try
            {
                object list = Prop(urd, "UserRoomItemPlacementDataList");
                if (list is IList il)
                {
                    count = il.Count;
                    List<string> ids = new List<string>();
                    for (int i = 0; i < il.Count && ids.Count < 5; i++)
                    {
                        object pl = il[i];
                        object pid = Prop(pl, "RoomItemPlacementId");
                        object id = Prop(pid, "Id");
                        ids.Add(id == null ? "?" : id.ToString());
                    }
                    first5 = string.Join(",", ids);
                }
                object rb = Prop(urd, "RoomBaseId");
                object bid = Prop(rb, "Id");
                if (bid != null) baseId = Convert.ToInt32(bid);
            }
            catch { }
            return (count, first5, baseId);
        }

        public static (int count, string first5, int baseId) ExpectedFromJson(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement.GetProperty("UserRoomDataWrapper").GetProperty("UserRoomData");
            JsonElement arr = root.GetProperty("UserRoomItemPlacementDataList");
            int count = arr.GetArrayLength();
            List<string> ids = new List<string>();
            for (int i = 0; i < count && i < 5; i++)
            {
                JsonElement pid = arr[i].GetProperty("RoomItemPlacementId").GetProperty("Id");
                ids.Add(pid.GetString());
            }
            int baseId = root.GetProperty("RoomBaseId").GetProperty("Id").GetInt32();
            return (count, string.Join(",", ids), baseId);
        }
    }
}
