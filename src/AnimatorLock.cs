using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

// Reads the keypad lock that ships with paid avatars: the code never appears as a string, it is
// encoded as "Passcode != digit" branches between animator states. Walking the state graph from
// the entry state reproduces the digits.
internal static class AnimatorLock
{
    private static bool Verbose;
    private const int ModeIf = 1;
    private const int ModeIfNot = 2;
    private const int ModeGreater = 3;
    private const int ModeLess = 4;
    private const int ModeEquals = 6;
    private const int ModeNotEqual = 7;

    private sealed class Condition
    {
        public int Mode;
        public long ParamId;
        public string ParamName;
        public double Threshold;
    }

    private sealed class Transition
    {
        public int Destination = -1;
        public bool HasExitTime;
        public double ExitTime;
        public List<Condition> Conditions = new List<Condition>();
    }

    private sealed class State
    {
        public int Index;
        public string Name;
        public List<Transition> Transitions = new List<Transition>();
    }

    private sealed class StateMachine
    {
        public int Index;
        public string ControllerName;
        public string LayerName;
        public int DefaultState;
        public List<State> States = new List<State>();
        public List<Transition> AnyStateTransitions = new List<Transition>();
        // 这台状态机里真正被引用到的参数。分析时只跑这些，否则就是
        // 112 台 × 639 个参数的笛卡尔积，几万次图遍历白跑。
        public HashSet<long> ParamIds = new HashSet<long>();
    }

    private sealed class Match
    {
        public string Controller;
        public string Layer;
        public string Param;
        public List<int> Digits = new List<int>();
        public List<string> Chain = new List<string>();
        public int Traps;
        public int Releases;
        public bool Keypad;
        public bool Terminal;
        public bool DefaultUnlocked;
        public int Score;
    }

    private sealed class Context
    {
        public Dictionary<long, string> Tos = new Dictionary<long, string>();
        public Dictionary<long, string> ParamNames = new Dictionary<long, string>();
        public Dictionary<long, int> ParamTypes = new Dictionary<long, int>();
        public Dictionary<string, Dictionary<int, string>> DigitMaps =
            new Dictionary<string, Dictionary<int, string>>();
        public HashSet<string> KeypadParams = new HashSet<string>();
    }

    private static readonly HashSet<string> BuiltinParams = new HashSet<string>(StringComparer.Ordinal)
    {
        "Viseme", "Voice", "GestureLeft", "GestureRight", "GestureLeftWeight", "GestureRightWeight",
        "AngularY", "VelocityX", "VelocityY", "VelocityZ", "VelocityMagnitude", "Upright", "Grounded",
        "Seated", "AFK", "TrackingType", "VRMode", "MuteSelf", "InStation", "Earmuffs",
        "IsOnFriendsList", "AvatarVersion", "ScaleModified", "ScaleFactor", "ScaleFactorInverse",
        "EyeHeightAsMeters", "EyeHeightAsPercent", "IsLocal", "LocomotionMode", "VRCEmote"
    };

    private static readonly string[] PasswordKeywords =
    {
        "passcode", "password", "pass", "pwd", "pin", "sysaction", "unlock",
        "密码", "解锁", "验证", "编译"
    };

    // ─────────────────────────── tree helpers ───────────────────────────

    private static AssetTypeValueField Child(AssetTypeValueField field, string name)
    {
        if (field == null || field.Children == null) return null;
        for (int i = 0; i < field.Children.Count; i++)
        {
            var child = field.Children[i];
            if (child != null && string.Equals(child.FieldName, name, StringComparison.Ordinal))
                return child;
        }
        return null;
    }

    // AssetsTools wraps vectors as {"Array":[{"data":[...]}]}; unwrap one or two levels.
    // AssetsTools puts every vector/map element under one "Array" node; each element is either the
    // struct itself or an OffsetPtr<struct> wrapper.
    private static List<AssetTypeValueField> Items(AssetTypeValueField vector)
    {
        var result = new List<AssetTypeValueField>();
        if (vector == null) return result;

        var array = Child(Deref(vector), "Array");
        if (array == null || array.Children == null) return result;

        for (int i = 0; i < array.Children.Count; i++)
        {
            var element = array.Children[i];
            if (element == null) continue;
            result.Add(Deref(element));
        }
        return result;
    }
    // OffsetPtr<X> is serialised as {data: X}; peel those wrappers so callers can address X's fields.
    private static AssetTypeValueField Deref(AssetTypeValueField field)
    {
        var current = field;
        int guard = 0;
        while (current != null && guard++ < 8)
        {
            if (current.Children == null || current.Children.Count != 1) break;
            var only = current.Children[0];
            if (only == null) break;
            if (string.Equals(current.TypeName, "OffsetPtr", StringComparison.Ordinal)
                || string.Equals(only.FieldName, "data", StringComparison.Ordinal))
            {
                current = only;
                continue;
            }
            break;
        }
        return current;
    }

    private static AssetTypeValueField Field(AssetTypeValueField field, string name)
    {
        return Child(Deref(field), name);
    }

    private static string Text(AssetTypeValueField field)
    {
        if (field == null) return null;
        try { return field.AsString; } catch { return null; }
    }

    private static int Int(AssetTypeValueField field, int fallback)
    {
        if (field == null) return fallback;
        try { return (int)field.AsLong; }
        catch
        {
            try { return field.AsInt; } catch { return fallback; }
        }
    }

    private static long Long(AssetTypeValueField field, long fallback)
    {
        if (field == null) return fallback;
        try { return field.AsLong; } catch { return fallback; }
    }

    private static double Float(AssetTypeValueField field, double fallback)
    {
        if (field == null) return fallback;
        try { return field.AsFloat; }
        catch
        {
            try { return field.AsDouble; } catch { return fallback; }
        }
    }

    private static bool Bool(AssetTypeValueField field)
    {
        if (field == null) return false;
        try { return field.AsBool; } catch { return false; }
    }

    // ─────────────────────────── debug helper ───────────────────────────

    public static int DebugTree(string inputPath, string tpk, int typeId, int maxDepth, int maxChildren)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        // 走 xz 快速解包：托管 LZMA 解码在这类包上要 100 秒以上。
        var read = Program.OpenForReading(am, inputPath);
        var bun = read.Bundle;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo.DirectoryInfos.Count;
            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (dirName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                    || dirName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != typeId) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    Console.WriteLine("ASSET|" + info.TypeId + ":" + info.PathId);
                    Walk(root, root.FieldName, 0, maxDepth, maxChildren);
                    return 0;
                }
            }
        }
        finally
        {
            read.Dispose();
            try { am.UnloadAll(); } catch { }
        }
        return 1;
    }

    private static void Walk(AssetTypeValueField field, string path, int depth, int maxDepth, int maxChildren)
    {
        if (field == null || depth > maxDepth) return;
        string value = "";
        if (field.Children == null || field.Children.Count == 0)
        {
            try
            {
                if (field.TypeName == "string") value = " = " + Text(field);
                else if (field.TypeName == "float") value = " = " + Float(field, 0).ToString("R", CultureInfo.InvariantCulture);
                else if (field.TypeName == "bool") value = " = " + Bool(field);
                else value = " = " + Long(field, 0).ToString(CultureInfo.InvariantCulture);
            }
            catch { }
        }
        Console.WriteLine(new string(' ', depth * 2) + path + " : " + field.TypeName + value);

        if (field.Children == null) return;
        int limit = Math.Min(field.Children.Count, maxChildren);
        for (int i = 0; i < limit; i++)
        {
            var child = field.Children[i];
            if (child == null) continue;
            Walk(child, child.FieldName + "[" + i + "]", depth + 1, maxDepth, maxChildren);
        }
    }

    public static int DebugShape(string inputPath, string tpk, string fieldName, int depth)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        // 走 xz 快速解包：托管 LZMA 解码在这类包上要 100 秒以上。
        var read = Program.OpenForReading(am, inputPath);
        var bun = read.Bundle;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo.DirectoryInfos.Count;
            for (int index = 0; index < dirCount; index++)
            {
                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;
                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != 91) continue;
                    var root = am.GetBaseField(afi, info);
                    if (root == null) continue;
                    var target = Child(Child(root, "m_Controller"), fieldName);
                    Shape(target, fieldName, 0, depth);
                    return 0;
                }
            }
        }
        finally
        {
            read.Dispose();
            try { am.UnloadAll(); } catch { }
        }
        return 1;
    }

    private static void Shape(AssetTypeValueField field, string path, int depth, int maxDepth)
    {
        if (field == null) { Console.WriteLine("null " + path); return; }
        int children = field.Children == null ? 0 : field.Children.Count;
        Console.WriteLine(new string(' ', depth * 2) + path + " : " + field.TypeName + " children=" + children);
        if (depth >= maxDepth || children == 0) return;
        for (int i = 0; i < Math.Min(children, 3); i++)
        {
            var child = field.Children[i];
            if (child == null) continue;
            Shape(child, "[" + i + "]" + child.FieldName, depth + 1, maxDepth);
        }
    }

    public static int DebugCondition(string inputPath, string tpk)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        // 走 xz 快速解包：托管 LZMA 解码在这类包上要 100 秒以上。
        var read = Program.OpenForReading(am, inputPath);
        var bun = read.Bundle;
        int total = 0, withConditions = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo.DirectoryInfos.Count;
            for (int index = 0; index < dirCount; index++)
            {
                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != 91) continue;
                    var root = am.GetBaseField(afi, info);
                    if (root == null) continue;

                    var machines = Items(Child(Child(root, "m_Controller"), "m_StateMachineArray"));
                    foreach (var rawMachine in machines)
                    {
                        var machine = Deref(rawMachine);
                        var states = Items(Child(machine, "m_StateConstantArray"));
                        foreach (var rawState in states)
                        {
                            var state = Deref(rawState);
                            var transitions = Items(Child(state, "m_TransitionConstantArray"));
                            foreach (var rawTransition in transitions)
                            {
                                total++;
                                var transition = Deref(rawTransition);
                                var conditions = Items(Child(transition, "m_ConditionConstantArray"));
                                if (conditions.Count == 0) continue;
                                withConditions++;
                                if (withConditions <= 4)
                                {
                                    Console.WriteLine("TRANS " + Describe(transition));
                                    Console.WriteLine("COND0 " + Describe(Deref(conditions[0])));
                                    if (conditions.Count > 1) Console.WriteLine("COND1 " + Describe(Deref(conditions[1])));
                                }
                            }
                        }
                    }
                    Console.WriteLine("SUMMARY|transitions=" + total + "|with-conditions=" + withConditions);
                    return 0;
                }
            }
        }
        finally
        {
            read.Dispose();
            try { am.UnloadAll(); } catch { }
        }
        return 1;
    }
    private static string Describe(AssetTypeValueField field)
    {
        if (field == null) return "<null>";
        var sb = new StringBuilder();
        if (field.Children == null) return "<leaf>";
        for (int i = 0; i < field.Children.Count; i++)
        {
            var child = field.Children[i];
            if (child == null) continue;
            string value = "";
            if (child.Children == null || child.Children.Count == 0)
            {
                try
                {
                    if (child.TypeName == "string") value = "=" + Text(child);
                    else if (child.TypeName == "bool") value = "=" + Bool(child);
                    else if (child.TypeName == "float") value = "=" + Float(child, 0).ToString("R", CultureInfo.InvariantCulture);
                    else value = "=" + Long(child, 0).ToString(CultureInfo.InvariantCulture);
                }
                catch { value = "=?"; }
            }
            sb.Append(child.FieldName).Append(':').Append(child.TypeName).Append(value).Append("; ");
        }
        return sb.ToString();
    }

    // ─────────────────────────── menu parsing ───────────────────────────

    private static void ReadMenus(AssetsManager am, AssetsFileInstance afi, Context ctx)
    {
        foreach (var info in afi.file.AssetInfos)
        {
            if (info.TypeId != 114) continue;
            AssetTypeValueField root;
            try { root = am.GetBaseField(afi, info); }
            catch { continue; }
            if (root == null) continue;

            var controls = Child(root, "controls");
            if (controls == null) continue;

            foreach (var control in Items(controls))
            {
                if (control == null) continue;
                var typeField = Child(control, "type");
                int type = Int(typeField, 0);
                var parameter = Child(control, "parameter");
                string paramName = parameter == null ? null : Text(Child(parameter, "name"));
                if (string.IsNullOrEmpty(paramName)) continue;

                double value = Float(Child(control, "value"), 0);
                string controlName = Text(Child(control, "name"));

                Dictionary<int, string> map;
                if (!ctx.DigitMaps.TryGetValue(paramName, out map))
                {
                    map = new Dictionary<int, string>();
                    ctx.DigitMaps[paramName] = map;
                }

                if (Math.Abs(value - Math.Round(value)) < 1e-4)
                {
                    int key = (int)Math.Round(value);
                    string digit = DigitLabel(controlName);
                    if (digit != null && !map.ContainsKey(key)) map[key] = digit;
                    if (type == 101 && key != 0) ctx.KeypadParams.Add(paramName + "|" + key);
                }
            }
        }
    }

    private static string DigitLabel(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        string text = Strip(name);
        if (text.Length == 1 && text[0] >= '0' && text[0] <= '9') return text;
        // Circled / full-width digits are common on these menus.
        char c = text[0];
        if (c >= '\u2460' && c <= '\u2469') return ((int)(c - '\u2460') + 1).ToString(CultureInfo.InvariantCulture);
        if (c == '\u2469') return "0";
        if (c == '\u24EA') return "0";
        if (c >= '\uFF10' && c <= '\uFF19') return ((int)(c - '\uFF10')).ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder();
        bool inTag = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '<') { inTag = true; continue; }
            if (c == '>') { inTag = false; continue; }
            if (inTag) continue;
            if (c >= '\u200B' && c <= '\u200F') continue;
            if (c >= '\u202A' && c <= '\u202E') continue;
            if (c >= '\u2066' && c <= '\u2069') continue;
            if (c >= '\uE000' && c <= '\uF8FF') continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    // ─────────────────────────── controller parsing ───────────────────────────

    private static void ReadController(AssetsManager am, AssetsFileInstance afi, AssetTypeValueField root,
                                       string controllerName, Context ctx, List<StateMachine> output)
    {

        foreach (var entry in Items(Child(root, "m_TOS")))
        {
            if (entry == null) continue;
            long id = Long(Child(entry, "first"), 0);
            string name = Text(Child(entry, "second"));
            if (!string.IsNullOrEmpty(name) && !ctx.Tos.ContainsKey(id)) ctx.Tos[id] = name;
        }

        var controller = Child(root, "m_Controller");
        if (controller == null) return;

        var values = Deref(Child(controller, "m_Values"));
        if (values != null)
        {
            foreach (var value in Items(Child(values, "m_ValueArray")))
            {
                if (value == null) continue;
                long id = Long(Child(value, "m_ID"), 0);
                int type = Int(Child(value, "m_Type"), 0);
                ctx.ParamTypes[id] = type;
                string name;
                ctx.ParamNames[id] = ctx.Tos.TryGetValue(id, out name) ? name : ("<hash " + id + ">");
            }
        }

        var machineArray = Items(Child(controller, "m_StateMachineArray"));
        var layerArray = Items(Child(controller, "m_LayerArray"));

        for (int layerIndex = 0; layerIndex < layerArray.Count; layerIndex++)
        {
            var layer = layerArray[layerIndex];
            if (layer == null) continue;
            long binding = Long(Child(layer, "m_Binding"), 0);
            int machineIndex = Int(Child(layer, "m_StateMachineIndex"), -1);
            if (machineIndex < 0 || machineIndex >= machineArray.Count) continue;

            string layerName;
            if (!ctx.Tos.TryGetValue(binding, out layerName)) layerName = "<Layer " + layerIndex + ">";

            var machine = ParseMachine(Deref(machineArray[machineIndex]), machineIndex, controllerName, layerName, ctx);
            if (machine != null && machine.States.Count >= 3) output.Add(machine);
        }
    }

    private static StateMachine ParseMachine(AssetTypeValueField raw, int index, string controllerName,
                                             string layerName, Context ctx)
    {
        if (raw == null) return null;
        var machine = new StateMachine
        {
            Index = index,
            ControllerName = controllerName,
            LayerName = layerName,
            DefaultState = Int(Child(raw, "m_DefaultState"), 0)
        };

        int stateIndex = 0;
        foreach (var rawState in Items(Child(raw, "m_StateConstantArray")))
        {
            if (rawState == null) { stateIndex++; continue; }
            var state = new State { Index = stateIndex };

            long fullPathId = Long(Child(rawState, "m_FullPathID"), 0);
            long pathId = Long(Child(rawState, "m_PathID"), 0);
            long nameId = Long(Child(rawState, "m_NameID"), 0);
            string name;
            if (ctx.Tos.TryGetValue(fullPathId, out name)) state.Name = name;
            else if (ctx.Tos.TryGetValue(pathId, out name)) state.Name = name;
            else if (ctx.Tos.TryGetValue(nameId, out name)) state.Name = name;
            else state.Name = "<State " + stateIndex + ">";

            state.Transitions = ParseTransitions(Child(rawState, "m_TransitionConstantArray"), ctx);
            machine.States.Add(state);
            stateIndex++;
        }

        machine.AnyStateTransitions = ParseTransitions(Child(raw, "m_AnyStateTransitionConstantArray"), ctx);

        foreach (var state in machine.States)
            foreach (var transition in state.Transitions)
                foreach (var condition in transition.Conditions)
                    machine.ParamIds.Add(condition.ParamId);
        foreach (var transition in machine.AnyStateTransitions)
            foreach (var condition in transition.Conditions)
                machine.ParamIds.Add(condition.ParamId);

        return machine;
    }

    private static List<Transition> ParseTransitions(AssetTypeValueField array, Context ctx)
    {
        var result = new List<Transition>();
        foreach (var raw in Items(array))
        {
            if (raw == null) continue;
            var transition = new Transition
            {
                Destination = Int(Child(raw, "m_DestinationState"), -1),
                HasExitTime = Bool(Child(raw, "m_HasExitTime")),
                ExitTime = Float(Child(raw, "m_ExitTime"), 0)
            };

            foreach (var rawCondition in Items(Child(raw, "m_ConditionConstantArray")))
            {
                if (rawCondition == null) continue;
                long paramId = Long(Child(rawCondition, "m_EventID"), 0);
                string paramName;
                if (!ctx.ParamNames.TryGetValue(paramId, out paramName))
                    paramName = ctx.Tos.ContainsKey(paramId) ? ctx.Tos[paramId] : ("<" + paramId + ">");

                transition.Conditions.Add(new Condition
                {
                    Mode = Int(Child(rawCondition, "m_ConditionMode"), 0),
                    ParamId = paramId,
                    ParamName = paramName,
                    Threshold = Float(Child(rawCondition, "m_EventThreshold"), 0)
                });
            }
            result.Add(transition);
        }
        return result;
    }

    // ─────────────────────────── graph analysis ───────────────────────────

    private static bool IsWhole(double value)
    {
        return Math.Abs(value - Math.Round(value)) < 1e-4;
    }

    private static int? DigitFromConditions(List<Condition> conditions, int paramType)
    {
        if (conditions.Count == 0) return null;
        foreach (var condition in conditions)
            if (condition.Mode == ModeNotEqual) return null;

        var equals = new List<double>();
        foreach (var condition in conditions)
            if (condition.Mode == ModeEquals) equals.Add(condition.Threshold);

        if (equals.Count == 1 && conditions.Count == 1)
        {
            double value = equals[0];
            if (IsWhole(value) && Math.Abs(value) >= 1e-4) return (int)Math.Round(value);
            return null;
        }

        if (paramType == 1 && conditions.Count == 2)
        {
            double low = double.NaN, high = double.NaN;
            foreach (var condition in conditions)
            {
                if (condition.Mode == ModeGreater) low = condition.Threshold;
                else if (condition.Mode == ModeLess) high = condition.Threshold;
            }
            if (!double.IsNaN(low) && !double.IsNaN(high) && high - low > 0 && high - low <= 1.5)
            {
                int? only = null;
                int count = 0;
                for (int d = Math.Max(1, (int)low); d <= (int)high + 1; d++)
                {
                    if (d > low && d < high) { only = d; count++; }
                }
                if (count == 1) return only;
            }
        }
        return null;
    }

    private static void AnalyzeMachine(StateMachine machine, long paramId, string paramName, int paramType,
                                       Context ctx, List<Match> results)
    {
        int count = machine.States.Count;
        var digitEdges = new List<List<KeyValuePair<int, int>>>();
        var traps = new List<HashSet<int>>();
        var releases = new List<List<KeyValuePair<int, int>>>();
        var freeEdges = new List<List<int>>();
        var hasExit = new List<bool>();
        for (int i = 0; i < count; i++)
        {
            digitEdges.Add(new List<KeyValuePair<int, int>>());
            traps.Add(new HashSet<int>());
            releases.Add(new List<KeyValuePair<int, int>>());
            freeEdges.Add(new List<int>());
            hasExit.Add(false);
        }

        foreach (var state in machine.States)
        {
            if (state.Index < 0 || state.Index >= count) continue;
            foreach (var transition in state.Transitions)
            {
                int dest = transition.Destination;
                if (dest >= 30000) hasExit[state.Index] = true;
                if (dest < 0 || dest >= count) continue;

                int ownCount = 0;
                bool localCheck = false;
                foreach (var condition in transition.Conditions)
                {
                    if (condition.ParamId == paramId) ownCount++;
                    else if (condition.ParamName == "IsLocal") localCheck = true;
                }

                if (ownCount == 0)
                {
                    freeEdges[state.Index].Add(dest);
                    continue;
                }

                if (localCheck) continue;

                var own = new List<Condition>(ownCount);
                foreach (var condition in transition.Conditions)
                    if (condition.ParamId == paramId) own.Add(condition);

                var notEqual = new List<double>();
                foreach (var condition in own)
                    if (condition.Mode == ModeNotEqual) notEqual.Add(condition.Threshold);

                bool hasZeroNotEqual = false;
                foreach (var value in notEqual)
                    if (Math.Abs(value) < 1e-4) hasZeroNotEqual = true;

                if (notEqual.Count >= 2 && hasZeroNotEqual)
                {
                    foreach (var value in notEqual)
                        if (Math.Abs(value) >= 1e-4 && IsWhole(value))
                            traps[state.Index].Add((int)Math.Round(value));
                    continue;
                }

                if (own.Count == 1 && own[0].Mode == ModeEquals && Math.Abs(own[0].Threshold) < 1e-4)
                {
                    releases[state.Index].Add(new KeyValuePair<int, int>(-1, dest));
                    continue;
                }

                if (own.Count == 1 && own[0].Mode == ModeNotEqual && Math.Abs(own[0].Threshold) >= 1e-4
                    && IsWhole(own[0].Threshold))
                {
                    releases[state.Index].Add(new KeyValuePair<int, int>((int)Math.Round(own[0].Threshold), dest));
                    continue;
                }

                int? digit = DigitFromConditions(own, paramType);
                if (digit.HasValue) digitEdges[state.Index].Add(new KeyValuePair<int, int>(digit.Value, dest));
            }
        }

        var waitStates = new List<int>();
        for (int i = 0; i < count; i++)
            if (digitEdges[i].Count >= 1 && digitEdges[i].Count <= 2) waitStates.Add(i);
        if (waitStates.Count < 2) return;
        if (Verbose)
        {
            int digitTotal = 0, trapTotal = 0, releaseTotal = 0;
            for (int i = 0; i < count; i++)
            {
                digitTotal += digitEdges[i].Count;
                trapTotal += traps[i].Count;
                releaseTotal += releases[i].Count;
            }
            if (digitTotal > 0)
                Console.WriteLine("STAT|layer=" + machine.LayerName + "|param=" + paramName + "|type=" + paramType
                                  + "|states=" + count + "|digits=" + digitTotal + "|traps=" + trapTotal
                                  + "|releases=" + releaseTotal + "|waits=" + waitStates.Count);
        }

        int trapCount = 0;
        foreach (int state in waitStates) trapCount += traps[state].Count;
        bool keypad = ctx.KeypadParams.Contains(paramName) || HasKeypadButtons(ctx, paramName);

        if (BuiltinParams.Contains(paramName) && trapCount == 0 && !keypad) return;

        bool defaultUnlocked;
        var entryWaits = FindEntryWaits(machine, count, digitEdges, traps, freeEdges, waitStates, out defaultUnlocked);
        if (entryWaits.Count == 0) return;

        var chains = new List<List<Step>>();
        foreach (int start in entryWaits)
        {
            var visited = new HashSet<int>();
            visited.Add(start);
            Dfs(start, visited, new List<Step>(), 0, digitEdges, traps, releases, freeEdges, hasExit, chains, 0);
        }
        if (chains.Count == 0) return;

        string layerName = string.IsNullOrEmpty(machine.LayerName) ? "SM[" + machine.Index + "]" : machine.LayerName;
        bool keyword = HasKeyword(machine.LayerName + " " + paramName);

        foreach (var chain in chains)
        {
            var digits = new List<int>();
            int stepTraps = 0;
            foreach (var step in chain)
            {
                digits.Add(step.Digit);
                if (step.Trap) stepTraps++;
            }
            if (digits.Count < 2) continue;
            if (stepTraps < 2)
            {
                if (digits.Count < 3) continue;
                bool strong = (chain[0].Releases >= 2 && (keypad || keyword))
                              || (keypad && chain[0].Terminal)
                              || (keyword && chain[0].Terminal);
                if (!strong) continue;
            }

            var match = new Match
            {
                Controller = machine.ControllerName,
                Layer = layerName,
                Param = paramName,
                Digits = digits,
                Traps = stepTraps,
                Releases = chain[0].Releases,
                Keypad = keypad,
                Terminal = chain[0].Terminal,
                DefaultUnlocked = defaultUnlocked
            };
            match.Score = stepTraps * 100 + chain[0].Releases * 40 + (keypad ? 80 : 0)
                          + (chain[0].Terminal ? 50 : 0) + (keyword ? 30 : 0) + digits.Count * 5
                          - (defaultUnlocked ? 80 : 0);

            foreach (var step in chain)
                match.Chain.Add("[" + step.State + "]" + StateName(machine, step.State) + "(" + step.Digit + ")");
            match.Chain.Add("[" + chain[0].EndState + "]" + StateName(machine, chain[0].EndState));
            results.Add(match);
        }
    }

    private sealed class Step
    {
        public int State;
        public int Digit;
        public bool Trap;
        public int Releases;
        public bool Terminal;
        public int EndState;
    }

    private static string StateName(StateMachine machine, int index)
    {
        if (index < 0 || index >= machine.States.Count) return "S" + index;
        return machine.States[index].Name;
    }

    private static bool HasKeyword(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string lower = text.ToLowerInvariant();
        foreach (var keyword in PasswordKeywords)
            if (lower.IndexOf(keyword, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    private static bool HasKeypadButtons(Context ctx, string paramName)
    {
        foreach (var key in ctx.KeypadParams)
            if (key.StartsWith(paramName + "|", StringComparison.Ordinal)) return true;
        return false;
    }

    private static List<int> FindEntryWaits(StateMachine machine, int count,
                                            List<List<KeyValuePair<int, int>>> digitEdges,
                                            List<HashSet<int>> traps,
                                            List<List<int>> freeEdges,
                                            List<int> waitStates,
                                            out bool defaultUnlocked)
    {
        defaultUnlocked = false;
        var trapDests = new HashSet<int>();
        // A trap destination is any state that only traps point at; approximated by "every trap
        // edge target", which is what the reference implementation collects as well.
        foreach (var state in machine.States)
        {
            if (state.Index < 0 || state.Index >= count) continue;
            if (traps[state.Index].Count == 0) continue;
            foreach (var transition in state.Transitions)
            {
                int dest = transition.Destination;
                if (dest >= 0 && dest < count) trapDests.Add(dest);
            }
        }

        var fromDefault = Walk(machine.DefaultState, count, digitEdges, freeEdges, trapDests);
        if (fromDefault.Count > 0) return fromDefault;
        if (machine.DefaultState != 0)
        {
            var fromZero = Walk(0, count, digitEdges, freeEdges, trapDests);
            if (fromZero.Count > 0)
            {
                defaultUnlocked = true;
                return fromZero;
            }
        }

        var reachable = new HashSet<int>();
        foreach (int wait in waitStates)
        {
            foreach (var edge in digitEdges[wait]) reachable.Add(edge.Value);
        }
        var entries = new List<int>();
        foreach (int wait in waitStates)
            if (!reachable.Contains(wait)) entries.Add(wait);
        return entries;
    }

    private static List<int> Walk(int start, int count, List<List<KeyValuePair<int, int>>> digitEdges,
                                  List<List<int>> freeEdges, HashSet<int> trapDests)
    {
        var found = new List<int>();
        if (start < 0 || start >= count) return found;

        var seen = new HashSet<int>();
        var queue = new Queue<int>();
        seen.Add(start);
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (trapDests.Contains(current)) continue;
            if (digitEdges[current].Count >= 1 && digitEdges[current].Count <= 2)
            {
                found.Add(current);
                continue;
            }
            if (digitEdges[current].Count != 0) continue;
            foreach (int next in freeEdges[current])
            {
                if (seen.Contains(next) || trapDests.Contains(next)) continue;
                seen.Add(next);
                queue.Enqueue(next);
            }
        }
        return found;
    }

    private static void Dfs(int state, HashSet<int> visitedWaits, List<Step> steps, int releases,
                            List<List<KeyValuePair<int, int>>> digitEdges,
                            List<HashSet<int>> traps,
                            List<List<KeyValuePair<int, int>>> releasesAt,
                            List<List<int>> freeEdges,
                            List<bool> hasExit,
                            List<List<Step>> chains,
                            int depth)
    {
        if (steps.Count >= 32 || depth > 64) return;

        foreach (var edge in digitEdges[state])
        {
            int digit = edge.Key;
            int dest = edge.Value;

            var next = new List<Step>(steps);
            next.Add(new Step { State = state, Digit = digit, Trap = traps[state].Contains(digit) });

            var targets = new List<int>();
            foreach (var release in releasesAt[dest])
                if (release.Key == -1 || release.Key == digit) targets.Add(release.Value);

            if (targets.Count > 0)
            {
                foreach (int target in targets)
                {
                    if (digitEdges[target].Count >= 1 && digitEdges[target].Count <= 2
                        && !visitedWaits.Contains(target))
                    {
                        var copy = new HashSet<int>(visitedWaits);
                        copy.Add(target);
                        Dfs(target, copy, next, releases + 1, digitEdges, traps, releasesAt, freeEdges, hasExit, chains, depth + 1);
                    }
                    else if (digitEdges[target].Count == 0)
                    {
                        var done = Clone(next);
                        done[0].Terminal = true;
                        done[0].EndState = target;
                        done[0].Releases = releases + 1;
                        chains.Add(done);
                    }
                }
                continue;
            }

            if (digitEdges[dest].Count >= 1 && digitEdges[dest].Count <= 2 && !visitedWaits.Contains(dest))
            {
                var copy = new HashSet<int>(visitedWaits);
                copy.Add(dest);
                Dfs(dest, copy, next, releases, digitEdges, traps, releasesAt, freeEdges, hasExit, chains, depth + 1);
                continue;
            }

            if (digitEdges[dest].Count == 0)
            {
                var terminals = new List<int>();
                foreach (int free in freeEdges[dest])
                    if (digitEdges[free].Count == 0) terminals.Add(free);

                if (terminals.Count > 0)
                {
                    var done = Clone(next);
                    done[0].Terminal = true;
                    done[0].EndState = terminals[0];
                    done[0].Releases = releases;
                    chains.Add(done);
                }
                else if (hasExit[dest] || freeEdges[dest].Count == 0)
                {
                    var done = Clone(next);
                    done[0].Terminal = true;
                    done[0].EndState = dest;
                    done[0].Releases = releases;
                    chains.Add(done);
                }
                else
                {
                    bool continued = false;
                    foreach (int free in freeEdges[dest])
                    {
                        if (digitEdges[free].Count >= 1 && digitEdges[free].Count <= 2 && !visitedWaits.Contains(free))
                        {
                            var copy = new HashSet<int>(visitedWaits);
                            copy.Add(free);
                            Dfs(free, copy, next, releases, digitEdges, traps, releasesAt, freeEdges, hasExit, chains, depth + 1);
                            continued = true;
                        }
                    }
                    if (!continued)
                    {
                        var done = Clone(next);
                        done[0].Terminal = false;
                        done[0].EndState = dest;
                        done[0].Releases = releases;
                        chains.Add(done);
                    }
                }
            }
        }
    }

    // The first step carries the chain-wide flags so scoring can read them from chains[0].
    private static List<Step> Clone(List<Step> steps)
    {
        var copy = new List<Step>(steps.Count);
        foreach (var step in steps)
            copy.Add(new Step { State = step.State, Digit = step.Digit, Trap = step.Trap, Releases = step.Releases, Terminal = step.Terminal, EndState = step.EndState });
        return copy;
    }

    // ─────────────────────────── entry point ───────────────────────────

    public static int Run(string inputPath, string tpk, int limit, bool verbose)
    {
        Verbose = verbose;
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        // 走 xz 快速解包：托管 LZMA 解码在这类包上要 100 秒以上。
        var read = Program.OpenForReading(am, inputPath);
        var bun = read.Bundle;
        var ctx = new Context();
        var machines = new List<StateMachine>();
        var results = new List<Match>();

        try
        {
            int dirCount = bun.file.BlockAndDirInfo.DirectoryInfos.Count;
            var files = new List<AssetsFileInstance>();
            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (dirName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                    || dirName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) continue;
                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi != null && afi.file != null) files.Add(afi);
            }

            if (Verbose) Console.WriteLine("TIME|load=" + clock.ElapsedMilliseconds + "ms|files=" + files.Count);
            foreach (var afi in files) ReadMenus(am, afi, ctx);
            if (Verbose) Console.WriteLine("TIME|menus=" + clock.ElapsedMilliseconds + "ms");

            foreach (var afi in files)
            {
                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != 91) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;
                    string name = Text(Child(root, "m_Name")) ?? ("Controller " + info.PathId);
                    ReadController(am, afi, root, name, ctx, machines);
                }
            }

            if (Verbose) Console.WriteLine("TIME|controllers=" + clock.ElapsedMilliseconds + "ms");
            Console.WriteLine("INFO|controllers=" + CountControllers(files.Count) + "|machines=" + machines.Count + "|params=" + ctx.ParamTypes.Count + "|keypad-params=" + ctx.KeypadParams.Count);
            if (Verbose)
            {
                int shownParams = 0;
                foreach (var kv in ctx.ParamTypes)
                {
                    if (shownParams++ >= 12) break;
                    string nm;
                    ctx.ParamNames.TryGetValue(kv.Key, out nm);
                    Console.WriteLine("PARAM|id=" + kv.Key + "|type=" + kv.Value + "|name=" + (nm ?? "?"));
                }
            }

            foreach (var machine in machines)
            {
                // 只分析这台状态机真正引用到的参数。以前是「每台 × 全部 639 个参数」，
                // 一台机器白跑几百次图遍历，整体就是几分钟。
                var candidates = new List<long>();
                var seen = new HashSet<long>();
                foreach (long pid in machine.ParamIds)
                {
                    int paramType;
                    if (!ctx.ParamTypes.TryGetValue(pid, out paramType)) continue;
                    if (paramType != 1 && paramType != 3) continue;
                    if (seen.Add(pid)) candidates.Add(pid);
                }

                foreach (var pair in ctx.ParamTypes)
                {
                    string name;
                    if (!ctx.ParamNames.TryGetValue(pair.Key, out name)) continue;
                    if (!ctx.KeypadParams.Contains(name)) continue;
                    if (pair.Value != 1 && pair.Value != 3) continue;
                    if (seen.Add(pair.Key)) candidates.Add(pair.Key);
                }

                foreach (long pid in candidates)
                {
                    int type;
                    if (!ctx.ParamTypes.TryGetValue(pid, out type)) continue;
                    string paramName;
                    if (!ctx.ParamNames.TryGetValue(pid, out paramName)) continue;
                    AnalyzeMachine(machine, pid, paramName, type, ctx, results);
                }
            }
            if (Verbose) Console.WriteLine("TIME|analyze=" + clock.ElapsedMilliseconds + "ms|matches=" + results.Count);
        }
        finally
        {
            read.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        var best = new Dictionary<string, Match>();
        foreach (var match in results)
        {
            var key = match.Controller + "|" + match.Layer + "|" + match.Param + "|" + Join(match.Digits);
            Match existing;
            if (!best.TryGetValue(key, out existing) || match.Score > existing.Score) best[key] = match;
        }

        var ordered = new List<Match>(best.Values);
        ordered.Sort(delegate (Match a, Match b) { return b.Score.CompareTo(a.Score); });

        int printed = 0;
        foreach (var match in ordered)
        {
            if (printed >= limit) break;
            printed++;
            var code = new StringBuilder();
            foreach (int digit in match.Digits)
            {
                string mapped;
                Dictionary<int, string> map;
                if (ctx.DigitMaps.TryGetValue(match.Param, out map) && map.TryGetValue(digit, out mapped)) code.Append(mapped);
                else code.Append(digit.ToString(CultureInfo.InvariantCulture));
            }

            var flags = new StringBuilder();
            if (match.Traps > 0) flags.Append("traps=" + match.Traps + " ");
            if (match.Releases > 0) flags.Append("releases=" + match.Releases + " ");
            if (match.Keypad) flags.Append("keypad ");
            if (match.Terminal) flags.Append("terminal ");
            if (match.DefaultUnlocked) flags.Append("default-unlocked ");

            Console.WriteLine("LOCK|controller=" + match.Controller + "|layer=" + match.Layer
                              + "|param=" + match.Param + "|code=" + code
                              + "|score=" + match.Score + "|" + flags.ToString().Trim());
            Console.WriteLine("CHAIN|" + string.Join(" -> ", match.Chain.ToArray()));
        }

        Console.WriteLine("SUMMARY|found=" + ordered.Count);
        return ordered.Count > 0 ? 0 : 1;
    }

    private static int CountControllers(int files)
    {
        return files;
    }

    private static string Join(List<int> values)
    {
        var sb = new StringBuilder();
        foreach (int value in values) sb.Append(value).Append(',');
        return sb.ToString();
    }
}
